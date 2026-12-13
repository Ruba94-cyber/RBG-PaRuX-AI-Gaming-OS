using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoContinuityFrameTests : IDisposable
{
    private readonly string _scratch = Directory.CreateTempSubdirectory("parux-continuation-").FullName;
    private string Frame => Path.Combine(_scratch, "continuation.png");

    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l2cAAAAASUVORK5CYII=");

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
        int live = source.IndexOf("clipPath, frameTempDir, clipFrameCounts[i], RunMediaCommandAsync, ct)", StringComparison.Ordinal);
        int recovered = source.IndexOf("paths[^1], tempDir, intent.VideoClips[i - 1].FrameCount, RunMediaCommandAsync, ct)", StringComparison.Ordinal);
        Assert.True(live >= 0);
        Assert.True(recovered > live);
        Assert.Contains("RequireQueuedStartImageRoute();", source[live..source.IndexOf("previousImageName = await UploadImageAsync", live, StringComparison.Ordinal)]);
        Assert.Contains("RequireRecoveredRoute();", source[recovered..source.IndexOf("string conditioningImage = await UploadImageAsync", recovered, StringComparison.Ordinal)]);
    }

    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
