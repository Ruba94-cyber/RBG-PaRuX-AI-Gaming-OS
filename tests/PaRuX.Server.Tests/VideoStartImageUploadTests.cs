using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoStartImageUploadTests
{
    [Fact]
    public void Shared_desktop_limit_and_core_limit_cannot_diverge()
    {
        Assert.Equal(MediaStartImageValidator.MaximumBytes, VideoStartImageUpload.MaximumBytes);
        Assert.True(VideoStartImageUpload.IsAllowedSize(VideoStartImageUpload.MaximumBytes));
        Assert.False(VideoStartImageUpload.IsAllowedSize(VideoStartImageUpload.MaximumBytes + 1));
    }

    [Theory]
    [InlineData(1280, 720, true)]
    [InlineData(640, 360, true)]
    [InlineData(1270, 720, true)]
    [InlineData(1240, 720, false)]
    [InlineData(480, 832, false)]
    [InlineData(0, 720, false)]
    public void Advisory_ratio_uses_the_same_rule_as_core_for_the_supplied_size(int width, int height, bool matches)
    {
        byte[] image = StartImageFixtures.Png(1280, 720);
        Assert.Equal(matches, VideoStartImageUpload.MatchesAspectRatio(1280, 720, width, height));
        if (matches)
            Assert.Equal(1280, MediaStartImageValidator.ValidateForVideo(image, width, height).Width);
        else
            Assert.Throws<InvalidDataException>(() => MediaStartImageValidator.ValidateForVideo(image, width, height));
    }

    [Theory]
    [InlineData(1567, false)]
    [InlineData(1568, true)]
    [InlineData(1569, true)]
    [InlineData(1631, true)]
    [InlineData(1632, true)]
    [InlineData(1633, false)]
    public void Both_exact_two_percent_boundaries_are_inclusive_in_advisory_and_core(int referenceWidth, bool matches)
    {
        const int height = 960, outputWidth = 1600;
        byte[] image = StartImageFixtures.Png(referenceWidth, height);
        Assert.Equal(matches, VideoStartImageUpload.MatchesAspectRatio(referenceWidth, height, outputWidth, height));
        if (matches)
            Assert.Equal(referenceWidth, MediaStartImageValidator.ValidateForVideo(image, outputWidth, height).Width);
        else
            Assert.Throws<InvalidDataException>(() => MediaStartImageValidator.ValidateForVideo(image, outputWidth, height));
    }

    [Theory]
    [InlineData(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, true)]
    [InlineData(int.MaxValue, int.MaxValue, int.MaxValue - 1, int.MaxValue, true)]
    [InlineData(int.MaxValue, 1, 1, int.MaxValue, false)]
    [InlineData(1, int.MaxValue, int.MaxValue, 1, false)]
    [InlineData(0, 960, 1600, 960, false)]
    [InlineData(1600, int.MinValue, 1600, 960, false)]
    public void Aspect_comparison_does_not_overflow_or_accept_nonpositive_dimensions(
        int imageWidth, int imageHeight, int width, int height, bool matches) =>
        Assert.Equal(matches, VideoStartImageUpload.MatchesAspectRatio(imageWidth, imageHeight, width, height));

    [Fact]
    public void Create_recomputes_dimension_advice_without_reopening_the_file()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", "Views", "CreateWorkspaceView.cs"));
        Assert.Contains("_videoWidth.ValueChanged += (_, _) => RenderVideoStartImageAspect();", view, StringComparison.Ordinal);
        Assert.Contains("_videoHeight.ValueChanged += (_, _) => RenderVideoStartImageAspect();", view, StringComparison.Ordinal);
        Assert.Contains("if (picker == _videoStartPickerRequest && !string.IsNullOrEmpty(picked))", view, StringComparison.Ordinal);
        int start = view.IndexOf("private void RenderVideoStartImageAspect()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("private UIElement BuildEditPanel()", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string render = view[start..end];
        Assert.Contains("if (_videoStartImageHeader is not { } image) return;", render, StringComparison.Ordinal);
        Assert.Contains("VideoStartImageUpload.MatchesAspectRatio(image.Width, image.Height, width, height)", render, StringComparison.Ordinal);
        Assert.Contains("requested", render, StringComparison.Ordinal);
        Assert.Contains("actual output size before generation", render, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenAsync", render, StringComparison.Ordinal);
        Assert.DoesNotContain("BitmapDecoder", render, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(VideoStartImageUpload.MaximumBytes + 1)]
    public async Task Empty_and_oversized_files_are_refused_before_payload_read(long length)
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var file = File.OpenWrite(path)) file.SetLength(length);
            await Assert.ThrowsAsync<InvalidDataException>(() => VideoStartImageUpload.ReadPickedFileAsync(path, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Selected_image_bytes_are_preserved_exactly_and_pre_cancel_never_opens()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] expected = StartImageFixtures.Png(1280, 720);
            await File.WriteAllBytesAsync(path, expected);
            byte[] actual = await VideoStartImageUpload.ReadPickedFileAsync(path, default);
            Assert.Equal(expected, actual);
            MediaStartImageValidator.ValidateForVideo(actual, 1280, 720);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                VideoStartImageUpload.ReadPickedFileAsync(path + ".missing", new CancellationToken(canceled: true)));
        }
        finally { File.Delete(path); }
    }
}
