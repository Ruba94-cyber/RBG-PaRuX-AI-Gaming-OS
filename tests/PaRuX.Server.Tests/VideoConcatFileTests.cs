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
    }
}
