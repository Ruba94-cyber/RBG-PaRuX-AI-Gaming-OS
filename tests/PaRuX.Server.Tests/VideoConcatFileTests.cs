using System.Buffers.Binary;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoConcatFileTests
{
    [Fact]
    public async Task Writes_ordered_unicode_paths_and_escapes_literal_apostrophes()
    {
        string manifest = Path.GetTempFileName();
        try
        {
            await VideoConcatFile.WriteAsync(manifest,
                [@"C:\Vidéos d'Été\prima 🎬.mp4", "/tmp/é/second.mp4"], default);

            byte[] expected = Encoding.UTF8.GetBytes(
                @"file 'C:\Vidéos d'\''Été\prima 🎬.mp4'" + Environment.NewLine
                + "file '/tmp/é/second.mp4'" + Environment.NewLine);
            Assert.Equal(expected, await File.ReadAllBytesAsync(manifest));
        }
        finally { File.Delete(manifest); }
    }

    [Theory]
    [InlineData("/tmp/one\rsecond.mp4")]
    [InlineData("/tmp/one\nsecond.mp4")]
    [InlineData("/tmp/one\0second.mp4")]
    public async Task Unrepresentable_path_does_not_leave_a_partial_manifest(string path)
    {
        string manifest = Path.GetTempFileName();
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await VideoConcatFile.WriteAsync(manifest, ["/tmp/valid.mp4", path], default));
            Assert.Empty(await File.ReadAllBytesAsync(manifest));
        }
        finally { File.Delete(manifest); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publishes_only_the_exact_bytes_after_complete_mp4_framing_and_trimmed_sample_check(bool extendedMediaSize)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("video-assembly-fixture");
        string staged = Path.Combine(temp.FullName, "private.mp4"), final = Path.Combine(temp.FullName, "final.mp4");
        try
        {
            // The 49 + 25 clip plan first drops one overlap and then trims to 72.
            byte[] data = Joined(72, 72, extendedMediaSize);
            await File.WriteAllBytesAsync(staged, data);
            await VideoConcatFile.PublishCompletedMp4Async(staged, final, 72, default);
            Assert.False(File.Exists(staged));
            Assert.Equal(data, await File.ReadAllBytesAsync(final));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("image")]
    [InlineData("ftyp-only")]
    [InlineData("no-media")]
    [InlineData("no-movie")]
    [InlineData("partial-header")]
    [InlineData("partial-movie")]
    [InlineData("partial-media")]
    [InlineData("unknown-end")]
    [InlineData("empty-mdat")]
    [InlineData("ambiguous-movie")]
    [InlineData("second-type")]
    [InlineData("too-many-boxes")]
    public async Task Invalid_assembler_output_is_not_moved_or_reported_as_final(string scenario)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("video-assembly-refused");
        string staged = Path.Combine(temp.FullName, "private.mp4"), final = Path.Combine(temp.FullName, "final.mp4");
        try
        {
            byte[] fileType = Box("ftyp", 8), media = Box("mdat", 16), movie = Box("moov", 8);
            byte[] data = scenario switch
            {
                "empty" => [],
                "image" => [137, 80, 78, 71, 13, 10, 26, 10],
                "ftyp-only" => fileType,
                "no-media" => [.. fileType, .. movie],
                "no-movie" => [.. fileType, .. media],
                "partial-header" => [.. fileType, .. media, .. movie.AsSpan(0, 7)],
                "partial-movie" => [.. fileType, .. media, .. movie.AsSpan(0, movie.Length - 1)],
                "partial-media" => [.. fileType, .. movie, .. media.AsSpan(0, media.Length - 1)],
                "unknown-end" => [.. fileType, .. movie, 0, 0, 0, 0, .. media.AsSpan(4)],
                "empty-mdat" => [.. fileType, .. movie, .. Box("mdat", 0)],
                "ambiguous-movie" => [.. fileType, .. movie, .. media, .. movie],
                "second-type" => [.. fileType, .. media, .. movie, .. fileType],
                "too-many-boxes" => [.. fileType, .. Enumerable.Range(0, 1024).SelectMany(_ => Box("free", 0)), .. media, .. movie],
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };
            await File.WriteAllBytesAsync(staged, data);
            InvalidDataException refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
                VideoConcatFile.PublishCompletedMp4Async(staged, final, 72, default));
            Assert.Contains("No final video was published", refused.Message);
            Assert.Equal(data, await File.ReadAllBytesAsync(staged));
            Assert.False(File.Exists(final));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task Publication_does_not_replace_a_prior_file_and_honors_cancel_before_move()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("video-assembly-owned");
        string staged = Path.Combine(temp.FullName, "private.mp4"), final = Path.Combine(temp.FullName, "final.mp4");
        try
        {
            byte[] data = Joined(72, 72);
            await File.WriteAllBytesAsync(staged, data);
            await File.WriteAllBytesAsync(final, [1, 2, 3]);
            await Assert.ThrowsAsync<IOException>(() => VideoConcatFile.PublishCompletedMp4Async(staged, final, 72, default));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                VideoConcatFile.PublishCompletedMp4Async(staged, final, 72, cancel.Token));
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(final));
            Assert.Equal(data, await File.ReadAllBytesAsync(staged));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("short")]
    [InlineData("untrimmed")]
    [InlineData("contradictory-clock")]
    [InlineData("large-clock-count")]
    [InlineData("large-clock-rows")]
    [InlineData("zero-clock-delta")]
    [InlineData("zero-sample-size")]
    [InlineData("overdeclared-media")]
    [InlineData("duplicate-size")]
    [InlineData("extra-size-values")]
    [InlineData("missing-timing")]
    [InlineData("compact-size")]
    [InlineData("nested-truncated")]
    [InlineData("nested-large")]
    [InlineData("encrypted-entry")]
    [InlineData("protection-info")]
    [InlineData("ambiguous-track")]
    [InlineData("fragmented-movie")]
    [InlineData("fragmented-file")]
    public async Task Complete_top_level_does_not_authorize_short_ambiguous_or_unsupported_joined_output(string scenario)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("video-join-sample-fixture");
        string staged = Path.Combine(temp.FullName, "private.mp4"), final = Path.Combine(temp.FullName, "final.mp4");
        try
        {
            byte[] data = Joined(scenario == "short" ? 71u : scenario == "untrimmed" ? 73u : 72u,
                scenario is "short" or "contradictory-clock" ? 71u : scenario == "untrimmed" ? 73u : 72u, scenario: scenario);
            await File.WriteAllBytesAsync(staged, data);
            using (var ordinary = new MemoryStream(data))
                await VideoConcatFile.RequireCompleteMp4EnvelopeAsync(ordinary, default); // pre-existing other routes are not tightened
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                VideoConcatFile.PublishCompletedMp4Async(staged, final, 72, default));
            Assert.False(File.Exists(final));
            Assert.Equal(data, await File.ReadAllBytesAsync(staged));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("missing-mapping", false)]
    [InlineData("missing-offsets", false)]
    [InlineData("duplicate-mapping", false)]
    [InlineData("competing-offsets", false)]
    [InlineData("short-map", false)]
    [InlineData("zero-first-chunk", false)]
    [InlineData("duplicate-first-chunk", false)]
    [InlineData("outside-first-chunk", false)]
    [InlineData("zero-run", false)]
    [InlineData("oversized-run", false)]
    [InlineData("offset-in-header", false)]
    [InlineData("offset-across-gap", false)]
    [InlineData("offset-in-free", false)]
    [InlineData("overlap-chunks", false)]
    [InlineData("backward-chunks", false)]
    [InlineData("overflow-co64", false)]
    [InlineData("other-description", false)]
    [InlineData("other-data-reference", false)]
    [InlineData("external-data-reference", false)]
    [InlineData("co64", true)]
    [InlineData("disjoint-media", true)]
    [InlineData("uniform-size", true)]
    public async Task Publishes_only_when_every_planned_sample_maps_to_local_media(string scenario, bool accepted)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("video-chunk-map-fixture");
        string staged = Path.Combine(temp.FullName, "private.mp4"), final = Path.Combine(temp.FullName, "final.mp4");
        try
        {
            byte[] data = Joined(72, 72, scenario: scenario);
            await File.WriteAllBytesAsync(staged, data);
            using (var ordinary = new MemoryStream(data))
                await VideoConcatFile.RequireCompleteMp4EnvelopeAsync(ordinary, default);
            if (accepted)
            {
                await VideoConcatFile.PublishCompletedMp4Async(staged, final, 72, default);
                Assert.False(File.Exists(staged));
                Assert.Equal(data, await File.ReadAllBytesAsync(final));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    VideoConcatFile.PublishCompletedMp4Async(staged, final, 72, default));
                Assert.False(File.Exists(final));
                Assert.Equal(data, await File.ReadAllBytesAsync(staged));
            }
        }
        finally { temp.Delete(true); }
    }

    internal static byte[] Joined(uint sizeCount, uint timingCount, bool extended = false, string? scenario = null,
        (ushort Width, ushort Height)? declaredStoryCanvas = null)
    {
        uint[] values = Enumerable.Repeat(1u, (int)sizeCount).ToArray();
        if (scenario == "zero-sample-size") values[0] = 0;
        if (scenario == "overdeclared-media") values[0] = uint.MaxValue;
        bool uniform = scenario == "uniform-size";
        byte[] sizes = Atom("stsz", [.. Words(0, uniform ? 1u : 0u, sizeCount), .. Words(uniform ? [] : values),
            .. (scenario == "extra-size-values" ? Words(1) : [])]);
        byte[] timing = Atom("stts", Words(0, scenario == "large-clock-rows" ? uint.MaxValue : 2,
            1, 1000, scenario == "large-clock-count" ? uint.MaxValue : timingCount - 1,
            scenario == "zero-clock-delta" ? 0u : 1000u));
        bool split = scenario is "duplicate-first-chunk" or "outside-first-chunk" or "offset-in-free"
            or "overlap-chunks" or "backward-chunks" or "disjoint-media" or "offset-across-gap";
        bool two = split && scenario != "offset-across-gap";
        uint firstOffset = extended ? 44u : 36u;
        uint half = sizeCount / 2;
        uint secondOffset = firstOffset + half + 20u; // second mdat header + complete free box.
        byte[] dataRef = Atom("dinf", Atom("dref", [.. Words(0, 1),
            .. Atom("url ", scenario == "external-data-reference" ? [.. Words(0), (byte)'x', 0] : Words(1))]));
        byte[] avcFields = new byte[78];
        avcFields[7] = scenario == "other-data-reference" ? (byte)2 : (byte)1;
        byte[] trackHeader = [];
        if (declaredStoryCanvas is { } canvas)
        {
            BinaryPrimitives.WriteUInt16BigEndian(avcFields.AsSpan(24), canvas.Width);
            BinaryPrimitives.WriteUInt16BigEndian(avcFields.AsSpan(26), canvas.Height);
            byte[] header = new byte[84];
            uint[] matrix = scenario == "rotated-story-canvas"
                ? [0, 0x10000, 0, 0xffff0000, 0, 0, 0, 0, 0x40000000]
                : [0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000];
            Words(matrix).CopyTo(header, 40);
            uint width = scenario == "conflicting-story-canvas" ? (uint)canvas.Width + 16 : canvas.Width;
            Words(width << 16, (uint)canvas.Height << 16).CopyTo(header, 76);
            trackHeader = Atom("tkhd", header);
        }
        byte[] avc = Atom(scenario == "encrypted-entry" ? "encv" : "avc1",
            [.. avcFields, .. Atom("avcC", [1]), .. (scenario == "protection-info" ? Atom("sinf", [1]) : []),
            .. (scenario == "anamorphic-story-canvas" ? Atom("pasp", Words(2, 1)) : []),
            .. (scenario == "cropped-story-canvas" ? Atom("clap", Words(64, 1, 64, 1, 0, 1, 0, 1)) : [])]);
        byte[] mapping = Atom("stsc", two
            ? Words(0, 2, 1, half, 1, scenario == "duplicate-first-chunk" ? 1u : scenario == "outside-first-chunk" ? 3u : 2u,
                sizeCount - half, 1)
            : Words(0, 1, scenario == "zero-first-chunk" ? 0u : 1,
                scenario == "zero-run" ? 0u : scenario == "short-map" ? sizeCount - 1
                : scenario == "oversized-run" ? uint.MaxValue : sizeCount,
                scenario == "other-description" ? 2u : 1));
        byte[] offsets = scenario is "co64" or "overflow-co64"
            ? Atom("co64", Words(0, 1, scenario == "overflow-co64" ? uint.MaxValue : 0u, firstOffset))
            : Atom("stco", two
                ? Words(0, 2, scenario == "backward-chunks" ? secondOffset : firstOffset,
                    scenario == "backward-chunks" ? firstOffset : scenario == "overlap-chunks" ? firstOffset
                    : scenario == "offset-in-free" ? firstOffset + half + 8 : secondOffset)
                : Words(0, 1, scenario == "offset-in-header" ? firstOffset - 1 : firstOffset));
        byte[] media = split ? [.. Box("mdat", (int)half, extended), .. Box("free", 4), .. Box("mdat", (int)(sizeCount - half))]
            : Box("mdat", (int)sizeCount, extended);
        byte[] table = Atom("stbl", [.. Atom("stsd", [.. Words(0, 1), .. avc]), .. sizes,
            .. (scenario == "missing-mapping" ? [] : mapping), .. (scenario == "duplicate-mapping" ? mapping : []),
            .. (scenario == "missing-offsets" ? [] : offsets),
            .. (scenario == "competing-offsets" ? Atom("co64", Words(0, 1, 0, firstOffset)) : []),
            .. (scenario == "duplicate-size" ? sizes : []), .. (scenario == "missing-timing" ? [] : timing),
            .. (scenario == "compact-size" ? Atom("stz2", [1]) : []),
            .. (scenario == "nested-truncated" ? new byte[3] : []),
            .. (scenario == "nested-large" ? Words(1, 0x66726565, uint.MaxValue, uint.MaxValue) : [])]);
        byte[] track = Atom("trak", [.. trackHeader,
            .. Atom("mdia", [.. Atom("hdlr", [.. Words(0, 0), .. "vide"u8, .. new byte[12]]),
                .. Atom("minf", [.. dataRef, .. table])])]);
        return [.. Box("ftyp", 12), .. Box("free", 0), .. media,
            .. (scenario == "fragmented-file" ? Box("moof", 8) : []),
            .. Atom("moov", [.. track, .. (scenario == "ambiguous-track" ? track : []),
                .. (scenario == "fragmented-movie" ? Box("mvex", 0) : [])])];
    }

    private static byte[] Words(params uint[] words)
    {
        byte[] bytes = new byte[4 * words.Length];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4 * i, 4), words[i]);
        return bytes;
    }

    private static byte[] Atom(string type, byte[] payload)
    {
        byte[] result = Box(type, payload.Length);
        payload.CopyTo(result, 8);
        return result;
    }

    private static byte[] Box(string type, int payloadBytes, bool extended = false)
    {
        int header = extended ? 16 : 8;
        var result = new byte[header + payloadBytes];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(result, extended ? 1u : (uint)result.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(result, 4);
        if (extended) System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(8, 8), (ulong)result.Length);
        if (type == "ftyp") "isom"u8.CopyTo(result.AsSpan(header));
        return result;
    }

    [Fact]
    public void Live_and_recovered_jobs_use_the_same_manifest_writer()
    {
        const string relative = "src/PaRuX.Server/ComfyWorkflowRunner.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("await VideoConcatFile.WriteAsync(listFile, clipPaths, ct)", source);
        Assert.Contains("await ConcatenateWithFfmpegAsync(paths, clipFrameCounts, requestedFrames, fps, ct)", source);
        Assert.Contains("return await FinalizeVideoAsync(paths, intent.VideoClips.Select", source);
        int completed = source.IndexOf("await RunMediaCommandAsync(args, resultPath, ct)", StringComparison.Ordinal);
        int publish = source.IndexOf("await VideoConcatFile.PublishCompletedMp4Async(resultPath, finalPath, requestedFrames, ct)", StringComparison.Ordinal);
        Assert.True(completed >= 0 && publish > completed);
        Assert.Contains("VideoConcatFile.RequiresAssembly(clipFrameCounts, requestedFrames)", source);
        Assert.Contains(": paths.Single();", source);
    }
}
