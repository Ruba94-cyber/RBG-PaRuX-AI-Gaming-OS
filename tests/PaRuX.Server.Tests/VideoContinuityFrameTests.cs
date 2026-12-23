using System.Buffers.Binary;
using System.IO.Compression;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoContinuityFrameTests : IDisposable
{
    private readonly string _scratch = Directory.CreateTempSubdirectory("parux-continuation-").FullName;
    private string Frame => Path.Combine(_scratch, "continuation.png");

    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR4nGOo/w8AAgABf//RyUkAAAAASUVORK5CYII=");

    [Fact]
    public async Task Bounded_exact_png_is_returned_without_resizing()
    {
        byte[] png = Png();
        await File.WriteAllBytesAsync(Frame, png);
        byte[] result = await VideoContinuityFrame.ReadAsync(Frame, default);
        Assert.Equal(png, result);
    }

    [Theory]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAoAAAAFoAQAAAADvSXf8AAAAMklEQVR42u3BAQ0AAADCoPdP7ewBFAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA3cegAATDOVLsAAAAASUVORK5CYII=")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAoAAAAFgAQAAAAADGvWRAAAAMklEQVR42u3BMQEAAADCoPVPbQwfoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOBvb2AAAdIANWAAAAAASUVORK5CYII=")]
    public async Task Continuation_can_use_a_native_png_when_decoder_dimensions_are_not_attested(string encoded)
    {
        // Genuine 1-bit grayscale images at 640x360 and 640x352, with valid PNG chunks and pixel data.
        // Wan admits 640x360 in the graph; this gate must not presume the decoder's returned size.
        byte[] png = Convert.FromBase64String(encoded);
        await File.WriteAllBytesAsync(Frame, png);
        Assert.Equal(png, await VideoContinuityFrame.ReadAsync(Frame, default));
    }

    [Theory]
    [InlineData("header-only")]
    [InlineData("missing-iend")]
    [InlineData("trailing-bytes")]
    [InlineData("invalid-format")]
    [InlineData("empty-file")]
    [InlineData("file-missing")]
    [InlineData("directory")]
    [InlineData("oversized-container")]
    public async Task Missing_or_mismatched_derived_frame_cannot_be_returned(string kind)
    {
        string path = Frame;
        byte[] png = Png();
        switch (kind)
        {
            case "header-only": await File.WriteAllBytesAsync(path, png[..33]); break;
            case "missing-iend": await File.WriteAllBytesAsync(path, png[..^12]); break;
            case "trailing-bytes": await File.WriteAllBytesAsync(path, [.. png, 1]); break;
            case "invalid-format": await File.WriteAllBytesAsync(path, [0xFF, 0xD8, 0xFF, 0xD9]); break;
            case "empty-file": await File.WriteAllBytesAsync(path, []); break;
            case "file-missing": break;
            case "directory": Directory.CreateDirectory(path); break;
            case "oversized-container":
                // Set length without reading or materializing the oversized body.
                using (FileStream oversized = File.Create(path))
                    oversized.SetLength(VideoStartImageUpload.MaximumBytes + 1);
                break;
            default: await File.WriteAllBytesAsync(path, png); break;
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            VideoContinuityFrame.ReadAsync(path, default));
        Assert.Contains("No next clip was submitted", error.Message);
    }

    [Theory]
    [InlineData("header-crc")]
    [InlineData("data-crc")]
    [InlineData("terminal-crc")]
    [InlineData("invalid-method")]
    [InlineData("invalid-depth")]
    [InlineData("oversized-pixels")]
    [InlineData("disconnected-idat")]
    [InlineData("animated")]
    public async Task Extraction_rejects_bad_png_before_returning_any_upload_bytes(string reason)
    {
        byte[] png = BuildEnvelopeFixture(reason);
        Assert.True(LocalPngEnvelope.IsComplete(png, VideoStartImageUpload.MaximumBytes));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            VideoContinuityFrame.ExtractAsync("previous.mp4", _scratch, 49,
                (_, output, ct) => File.WriteAllBytesAsync(output, png, ct), default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_scratch));
    }

    [Fact]
    public async Task A_genuine_split_idat_and_ancillary_chunk_preserve_the_exact_png_bytes()
    {
        byte[] png = BuildEnvelopeFixture("split-idat");
        await File.WriteAllBytesAsync(Frame, png);
        Assert.Equal(png, await VideoContinuityFrame.ReadAsync(Frame, default));
    }

    [Theory]
    [InlineData("invalid-zlib")]
    [InlineData("truncated-zlib")]
    [InlineData("wrong-adler")]
    [InlineData("junk-repeated-adler")]
    [InlineData("concatenated-zlib")]
    [InlineData("short-rows")]
    [InlineData("extra-rows")]
    [InlineData("bad-filter")]
    [InlineData("short-interlace")]
    [InlineData("extra-interlace")]
    [InlineData("bad-interlace-filter")]
    public async Task Valid_container_crc_does_not_certify_malformed_filtered_rows(string reason)
    {
        bool interlaced = reason.EndsWith("interlace", StringComparison.Ordinal)
            || reason == "bad-interlace-filter";
        byte[] rows = interlaced
            ? [0, 7, 1, 8, 2, 9, 10, 3, 11, 4, 12, 0, 13, 14, 15, 1, 16, 17, 18]
            : [0, 7, 8, 1, 9, 10];
        if (reason is "short-rows" or "short-interlace") rows = rows[..^1];
        else if (reason is "extra-rows" or "extra-interlace") rows = [.. rows, 0];
        else if (reason == "bad-filter") rows[3] = 5;
        else if (reason == "bad-interlace-filter") rows[15] = 255;
        byte[] compressed = Compress(rows);
        if (reason == "invalid-zlib") compressed[0] = 0;
        else if (reason == "truncated-zlib") compressed = compressed[..^1];
        else if (reason == "wrong-adler") compressed[^1] ^= 1;
        else if (reason == "junk-repeated-adler")
            compressed = [.. compressed, 0xDE, 0xAD, 0xBE, 0xEF, .. compressed[^4..]];
        else if (reason == "concatenated-zlib")
            compressed = [.. compressed, .. compressed];

        byte[] png = FilteredFixture(interlaced ? 3 : 2, interlaced ? 4 : 2, 8, 0, interlaced,
            compressed, split: true);
        Assert.True(LocalPngEnvelope.IsComplete(png, VideoStartImageUpload.MaximumBytes));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            VideoContinuityFrame.ExtractAsync("synthetic-preceding.mp4", _scratch, 49,
                (_, output, ct) => File.WriteAllBytesAsync(output, png, ct), default));
        Assert.Contains("No next clip was submitted", error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_scratch));
    }

    [Theory]
    [InlineData("adam7")]
    [InlineData("packed-palette")]
    [InlineData("rgba16")]
    [InlineData("two-gray-rows")]
    public async Task Exact_valid_filtered_rows_keep_the_original_split_container(string kind)
    {
        byte[] png = kind switch
        {
            // Nonempty Adam7 passes contribute 2+2+3+4+8 filtered bytes.
            "adam7" => FilteredFixture(3, 4, 8, 0, true,
                Compress([0, 7, 1, 8, 2, 9, 10, 3, 11, 4, 12, 0, 13, 14, 15, 1, 16, 17, 18]), split: true),
            // Three packed 4-bit pixels use two bytes after their filter byte.
            "packed-palette" => FilteredFixture(3, 1, 4, 3, false, Compress([0, 0, 0]), split: true),
            "rgba16" => FilteredFixture(2, 1, 16, 6, false, Compress(new byte[17]), split: true),
            _ => FilteredFixture(2, 2, 8, 0, false, Compress([0, 2, 3, 4, 5, 6]), split: true),
        };
        await File.WriteAllBytesAsync(Frame, png);
        Assert.Equal(png, await VideoContinuityFrame.ReadAsync(Frame, default));
    }

    private static byte[] Compress(ReadOnlySpan<byte> rows)
    {
        using var output = new MemoryStream();
        using (var writer = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
            writer.Write(rows);
        return output.ToArray();
    }

    private static byte[] FilteredFixture(int width, int height, byte depth, byte color, bool interlaced,
        byte[] compressed, bool split)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = depth;
        header[9] = color;
        header[12] = interlaced ? (byte)1 : (byte)0;
        byte[] palette = color == 3 ? Chunk("PLTE"u8, [0, 0, 0]) : [];
        // Split both the zlib header and its checksum; an empty contiguous
        // IDAT does not create an extra image or mark the stream as ended.
        if (split)
            return [.. Png()[..8], .. Chunk("IHDR"u8, header), .. palette,
                .. Chunk("IDAT"u8, compressed.AsSpan(0, 1)), .. Chunk("IDAT"u8, []),
                .. Chunk("IDAT"u8, compressed.AsSpan(1, compressed.Length - 2)),
                .. Chunk("IDAT"u8, compressed.AsSpan(compressed.Length - 1)), .. Chunk("IEND"u8, [])];
        return [.. Png()[..8], .. Chunk("IHDR"u8, header), .. palette,
            .. Chunk("IDAT"u8, compressed), .. Chunk("IEND"u8, [])];
    }

    private static byte[] BuildEnvelopeFixture(string reason)
    {
        byte[] original = Png();
        byte[] header = original[16..29];
        int dataLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(original.AsSpan(33));
        byte[] data = original[41..(41 + dataLength)];
        byte[] text = Chunk("tEXt"u8, "fixture\0split"u8);
        if (reason == "invalid-depth") header[8] = 4; // Grayscale + alpha requires 8/16.
        if (reason == "invalid-method") header[9] = 1;
        if (reason == "oversized-pixels")
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, 16_777_217);
        byte[] first = Chunk("IHDR"u8, header);
        byte[] body = Chunk("IDAT"u8, data);
        byte[] last = Chunk("IEND"u8, []);
        if (reason == "header-crc") first[^1] ^= 1;
        if (reason == "data-crc") body[^1] ^= 1;
        if (reason == "terminal-crc") last[^1] ^= 1;
        return reason switch
        {
            "split-idat" => [.. original[..8], .. first, .. text,
                .. Chunk("IDAT"u8, data.AsSpan(0, 3)), .. Chunk("IDAT"u8, data.AsSpan(3)), .. last],
            "disconnected-idat" => [.. original[..8], .. first,
                .. Chunk("IDAT"u8, data.AsSpan(0, 3)), .. text, .. Chunk("IDAT"u8, data.AsSpan(3)), .. last],
            "animated" => [.. original[..8], .. first, .. Chunk("acTL"u8, [0, 0, 0, 1, 0, 0, 0, 0]),
                .. body, .. last],
            _ => [.. original[..8], .. first, .. body, .. last],
        };
    }

    private static byte[] Chunk(ReadOnlySpan<byte> name, ReadOnlySpan<byte> body)
    {
        var chunk = new byte[12 + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(chunk, body.Length);
        name.CopyTo(chunk.AsSpan(4));
        body.CopyTo(chunk.AsSpan(8));
        uint crc = uint.MaxValue;
        foreach (byte value in chunk.AsSpan(4, body.Length + 4))
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
        }
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), ~crc);
        return chunk;
    }

    [Fact]
    public async Task Cancelled_continuation_stays_cancelled_even_when_no_frame_exists()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            VideoContinuityFrame.ReadAsync(Frame, cancelled.Token));
        Assert.Equal(cancelled.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(5, 4)]
    [InlineData(49, 48)]
    [InlineData(97, 96)]
    public async Task Extraction_uses_the_planned_decoded_frame_and_a_bounded_overrun_probe(int planned, int zeroBased)
    {
        string percentPath = Path.Combine(_scratch, "Vidéos 100%");
        byte[] png = Png();
        byte[] found = await VideoContinuityFrame.ExtractAsync("previous.mp4", percentPath, planned,
            async (arguments, output, ct) =>
            {
                Assert.Contains("select=gte(n\\," + zeroBased.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")", arguments);
                Assert.Contains("0:V:0", arguments);
                Assert.Contains("passthrough", arguments);
                Assert.DoesNotContain("reverse", arguments);
                Assert.Contains("file", arguments);
                Assert.Contains("-max_pixels", arguments);
                Assert.Equal("2", arguments[Array.IndexOf(arguments.ToArray(), "-frames:v") + 1]);
                Assert.Contains("100%%", arguments[^1]);
                Assert.EndsWith("frame-%d.png", arguments[^1]);
                await File.WriteAllBytesAsync(output, png, ct);
            }, default);
        Assert.Equal(png, found);
        Assert.Empty(Directory.EnumerateFileSystemEntries(percentPath));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("overlong")]
    [InlineData("malformed-image")]
    public async Task Extraction_never_returns_a_reference_when_the_clip_does_not_match(string condition)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            VideoContinuityFrame.ExtractAsync("previous.mp4", _scratch, 49, async (_, output, ct) =>
            {
                if (condition == "short") return;
                await File.WriteAllBytesAsync(output, condition == "malformed-image" ? [1] : Png(), ct);
                if (condition == "overlong")
                    await File.WriteAllBytesAsync(Path.Combine(Path.GetDirectoryName(output)!, "frame-2.png"), Png(), ct);
            }, default));
        Assert.Contains("No next clip was submitted", error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_scratch));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(98)]
    [InlineData(int.MaxValue)]
    public async Task Invalid_frame_count_does_not_allocate_or_launch(int planned)
    {
        bool launched = false;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            VideoContinuityFrame.ExtractAsync("previous.mp4", _scratch, planned, (_, _, _) =>
            {
                launched = true;
                return Task.CompletedTask;
            }, default));
        Assert.False(launched);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_scratch));
    }

    [Fact]
    public async Task Cancellation_discards_a_decoded_reference_before_it_can_be_uploaded()
    {
        using var cts = new CancellationTokenSource();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            VideoContinuityFrame.ExtractAsync("previous.mp4", _scratch, 49, async (_, output, ct) =>
            {
                await File.WriteAllBytesAsync(output, Png(), ct);
                cts.Cancel();
            }, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_scratch));
    }

    [Fact]
    public void Both_live_and_restarted_paths_require_their_preceding_frame_count_before_upload()
    {
        const string relative = "src/PaRuX.Server/ComfyWorkflowRunner.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("int clipIndex = i;", source);
        Assert.Contains("ExtractAsync(path, frameTempDir, clipFrameCounts[clipIndex],", source);
        int live = source.IndexOf("VideoContinuityFrame.ExtractAsync(clipPath, frameTempDir, clipFrameCounts[clipIndex],", StringComparison.Ordinal);
        Assert.Contains("int predecessorIndex = i - 1;", source);
        Assert.Contains("MediaVideoClipRecord predecessor = intent.VideoClips[predecessorIndex];", source);
        Assert.Contains("ExtractAsync(path, tempDir, predecessor.FrameCount,", source);
        int recovered = source.IndexOf("VideoContinuityFrame.ExtractAsync(predecessorPath, tempDir, predecessor.FrameCount,", StringComparison.Ordinal);
        Assert.True(live >= 0);
        Assert.True(recovered > live);
        Assert.Contains("RequireQueuedStartImageRoute();", source[live..source.IndexOf("previousImageName = await UploadImageAsync", live, StringComparison.Ordinal)]);
        Assert.Contains("RequireRecoveredRoute();", source[recovered..source.IndexOf("string conditioningImage = await UploadImageAsync", recovered, StringComparison.Ordinal)]);
    }

    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
