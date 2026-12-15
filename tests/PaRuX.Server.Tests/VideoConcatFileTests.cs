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
    public async Task Publishes_only_the_exact_bytes_after_complete_mp4_framing(bool extendedMediaSize)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("video-assembly-fixture");
        string staged = Path.Combine(temp.FullName, "private.mp4"), final = Path.Combine(temp.FullName, "final.mp4");
        try
        {
            byte[] data = [.. Box("ftyp", 12), .. Box("free", 0), .. Box("mdat", 7, extendedMediaSize), .. Box("moov", 8)];
            await File.WriteAllBytesAsync(staged, data);
            await VideoConcatFile.PublishCompletedMp4Async(staged, final, default);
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
                VideoConcatFile.PublishCompletedMp4Async(staged, final, default));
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
            byte[] data = [.. Box("ftyp", 8), .. Box("moov", 8), .. Box("mdat", 5)];
            await File.WriteAllBytesAsync(staged, data);
            await File.WriteAllBytesAsync(final, [1, 2, 3]);
            await Assert.ThrowsAsync<IOException>(() => VideoConcatFile.PublishCompletedMp4Async(staged, final, default));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                VideoConcatFile.PublishCompletedMp4Async(staged, final, cancel.Token));
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(final));
            Assert.Equal(data, await File.ReadAllBytesAsync(staged));
        }
        finally { temp.Delete(true); }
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
        int publish = source.IndexOf("await VideoConcatFile.PublishCompletedMp4Async(resultPath, finalPath, ct)", StringComparison.Ordinal);
        Assert.True(completed >= 0 && publish > completed);
    }
}
