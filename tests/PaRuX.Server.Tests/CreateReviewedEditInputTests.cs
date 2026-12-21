using System.Buffers.Binary;
using System.IO.Compression;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateReviewedEditInputTests
{
    [Theory]
    [InlineData("edit")]
    [InlineData("img2img")]
    public async Task The_decoded_same_source_owns_one_bounded_read_and_exact_payload(string mode)
    {
        byte[] source = Png(0);
        string temporary = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(temporary, source);
            var snapshot = Assert.IsType<InpaintSourceSnapshot>(InpaintSourceSnapshot.Capture(temporary, 2, source));
            var selected = Assert.IsType<CreateReviewedEditInput>(
                CreateReviewedEditInput.Capture(1, 3, mode, snapshot, 2, temporary, "Reviewed instruction", 0.6));
            int opens = 0;
            byte[] bytes = await selected.ReadReviewedAsync(() => true, path =>
            {
                opens++;
                Assert.Equal(temporary, path);
                return File.OpenRead(path);
            }, default);
            var request = new MediaJobRequest { Type = mode };
            selected.Apply(request, bytes);
            Assert.Equal(1, opens);
            Assert.Equal(source, Convert.FromBase64String(request.SourceImageBase64));
            Assert.Equal("Reviewed instruction", request.Prompt);
            Assert.Equal(mode == "img2img" ? 0.6 : (double?)null, request.Strength);
            Assert.False(selected.Owns(1, 4, mode, snapshot, 2, temporary)); // Input A→B→A
            Assert.False(selected.Owns(1, 3, mode, snapshot with { }, 2, temporary)); // Same content, re-decoded selection
            Assert.False(selected.Owns(2, 3, mode, snapshot, 2, temporary));
            Assert.True(selected.Owns(1, 3, mode, snapshot, 2, temporary));
        }
        finally { File.Delete(temporary); }
    }

    [Theory]
    [InlineData("changed-same-size")]
    [InlineData("wrong-length")]
    [InlineData("retired")]
    [InlineData("retired-during-read")]
    [InlineData("cancelled")]
    public async Task Replacement_or_retirement_cannot_be_a_substitute_for_the_reviewed_file(string scenario)
    {
        string path = "fixture.png";
        byte[] source = Png(0), different = Png(17);
        Assert.Equal(source.Length, different.Length);
        Assert.NotEqual(source, different);
        var snapshot = Assert.IsType<InpaintSourceSnapshot>(InpaintSourceSnapshot.Capture(path, 2, source));
        var selected = Assert.IsType<CreateReviewedEditInput>(
            CreateReviewedEditInput.Capture(1, 3, "img2img", snapshot, 2, path, "Checked", 0.7));
        using var cts = new CancellationTokenSource();
        if (scenario == "cancelled") cts.Cancel();
        bool current = scenario != "retired";
        int opens = 0;
        Task<byte[]> Run() => selected.ReadReviewedAsync(() => current, _ =>
        {
            opens++;
            return new FixtureRead(scenario switch
            {
                "changed-same-size" => different,
                "wrong-length" => [1, 2, 3],
                _ => source
            }, () => { if (scenario == "retired-during-read") current = false; });
        }, cts.Token);
        if (scenario is "retired" or "retired-during-read" or "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else
            Assert.Equal(CreateReviewedEditInput.SourceChanged, (await Assert.ThrowsAsync<InvalidDataException>(Run)).Message);
        Assert.Equal(scenario is "retired" or "cancelled" ? 0 : 1, opens);
    }

    private sealed class FixtureRead(byte[] content, Action read) : MemoryStream(content, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            read();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    // Real CRC-framed, independently variable grayscale scanlines. No image models or real user files.
    private static byte[] Png(byte value)
    {
        using var output = new MemoryStream();
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, 64);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), 64);
        header[8] = 8; // gray, no interlace
        WriteChunk("IHDR"u8, header);
        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.NoCompression, leaveOpen: true))
        {
            var scan = new byte[65 * 64];
            for (int row = 0; row < 64; row++) scan[row * 65 + 1] = value;
            zlib.Write(scan);
        }
        WriteChunk("IDAT"u8, data.ToArray());
        WriteChunk("IEND"u8, []);
        return output.ToArray();

        void WriteChunk(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> bytes)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
            output.Write(length);
            output.Write(tag);
            output.Write(bytes);
            uint crc = 0xffffffff;
            foreach (byte value in tag) Step(value);
            foreach (byte value in bytes) Step(value);
            BinaryPrimitives.WriteUInt32BigEndian(length, ~crc);
            output.Write(length);
            void Step(byte x)
            {
                crc ^= x;
                for (int i = 0; i < 8; ++i) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
            }
        }
    }
}
