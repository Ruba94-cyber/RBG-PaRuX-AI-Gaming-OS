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
        int panelStart = view.IndexOf("private UIElement BuildVideoPanel()", StringComparison.Ordinal);
        int panelEnd = view.IndexOf("private async Task SetVideoStartImageAsync(", StringComparison.Ordinal);
        Assert.True(panelStart >= 0 && panelEnd > panelStart);
        string panel = view[panelStart..panelEnd];
        Assert.Contains("_videoWidth.ValueChanged += (_, _) => { ++_videoDraftRevision; ++_videoCanvasRevision; RenderVideoStartImageAspect(); }", panel, StringComparison.Ordinal);
        Assert.Contains("_videoHeight.ValueChanged += (_, _) => { ++_videoDraftRevision; ++_videoCanvasRevision; RenderVideoStartImageAspect(); }", panel, StringComparison.Ordinal);

        int clickStart = panel.IndexOf("chooseStart.Click += async", StringComparison.Ordinal);
        int clearStart = panel.IndexOf("var clearStart", StringComparison.Ordinal);
        Assert.True(clickStart >= 0 && clearStart > clickStart);
        string click = panel[clickStart..clearStart];
        int request = click.IndexOf("long picker = ++_videoStartPickerRequest;", StringComparison.Ordinal);
        int pick = click.IndexOf("await PickFileAsync(", StringComparison.Ordinal);
        int guard = click.IndexOf("if (picker == _videoStartPickerRequest", StringComparison.Ordinal);
        int adopt = click.IndexOf("await SetVideoStartImageAsync(picked);", StringComparison.Ordinal);
        Assert.True(request >= 0 && pick > request && guard > pick && adopt > guard);
        string admission = click[guard..adopt];
        Assert.Contains("!string.IsNullOrEmpty(picked)", admission, StringComparison.Ordinal);
        Assert.Contains("_selectedMode == \"Video\" && _createLoaded && Visibility == Visibility.Visible", admission, StringComparison.Ordinal);
        Assert.Contains("!GamingManager.Current.IsActive", admission, StringComparison.Ordinal);

        Assert.Contains("RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => OnCreateWorkspaceVisibilityChanged());",
            view, StringComparison.Ordinal);
        int hiddenStart = view.IndexOf("private void OnCreateWorkspaceVisibilityChanged()", StringComparison.Ordinal);
        int hiddenEnd = view.IndexOf("private void ObserveModelInventory()", StringComparison.Ordinal);
        Assert.True(hiddenStart >= 0 && hiddenEnd > hiddenStart);
        string workspaceVisibility = view[hiddenStart..hiddenEnd];
        int hidden = workspaceVisibility.IndexOf("if (Visibility != Visibility.Visible)", StringComparison.Ordinal);
        Assert.True(hidden >= 0);
        Assert.Contains("++_videoStartPickerRequest;", workspaceVisibility[hidden..], StringComparison.Ordinal);
        Assert.Contains("++_videoInputVisit;", workspaceVisibility[hidden..], StringComparison.Ordinal);

        string tabs = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "CreateWorkspaceView.Tabs.cs"));
        int leaves = tabs.IndexOf("if (_selectedMode == \"Video\" && selected != \"Video\")", StringComparison.Ordinal);
        int changes = tabs.IndexOf("foreach (KeyValuePair<string, UIElement> pair", StringComparison.Ordinal);
        Assert.True(leaves >= 0 && changes > leaves);
        Assert.Contains("++_videoStartPickerRequest;", tabs[leaves..changes], StringComparison.Ordinal);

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

    [Fact]
    public void Create_preview_advice_uses_the_same_format_and_side_limits_as_generation()
    {
        const string path = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, path));
        int from = view.IndexOf("private async Task SetVideoStartImageAsync(", StringComparison.Ordinal);
        int to = view.IndexOf("private void RenderVideoStartImageAspect()", StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        string preview = view[from..to];
        int read = preview.IndexOf("await VideoStartImageUpload.ReadPickedFileAsync(path,", StringComparison.Ordinal);
        int selected = preview.IndexOf("if (!OwnsPreview()) return;", StringComparison.Ordinal);
        int inspect = preview.IndexOf("VideoStartImageHeader.Inspect(bytes)", StringComparison.Ordinal);
        int pin = preview.IndexOf("_reviewedPickedVideoStart = reviewed;", StringComparison.Ordinal);
        int advice = preview.IndexOf("RenderVideoStartImageAspect();", StringComparison.Ordinal);
        Assert.True(read >= 0 && selected > read && inspect > selected && pin > inspect && advice > pin);
        Assert.DoesNotContain("BitmapDecoder", preview);
    }

    [Fact]
    public async Task Picked_image_review_rejects_replaced_bytes_with_the_same_path_size_header_and_timestamp()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] original = StartImageFixtures.Png(1280, 720);
            await File.WriteAllBytesAsync(path, original);
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            var held = new VideoStartImageUpload.ReviewedBytes(await VideoStartImageUpload.ReadPickedFileAsync(path, default));
            Assert.True(held.Matches(original));

            byte[] replacement = (byte[])original.Clone();
            replacement[^1] ^= 0x4a;
            await File.WriteAllBytesAsync(path, replacement);
            File.SetLastWriteTimeUtc(path, stamp);
            byte[] read = await VideoStartImageUpload.ReadPickedFileAsync(path, default);
            Assert.Equal(original.Length, read.Length);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.Equal(VideoStartImageHeader.Inspect(original), VideoStartImageHeader.Inspect(read));
            Assert.False(held.Matches(read));
            Assert.False(held.Matches(read.AsSpan(1)));

            await File.WriteAllBytesAsync(path, original);
            Assert.True(held.Matches(await VideoStartImageUpload.ReadPickedFileAsync(path, default)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Create_never_enhances_or_dispatches_an_unreviewed_picked_video_reference()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "CreateWorkspaceView.cs"));
        int preview = view.IndexOf("private async Task SetVideoStartImageAsync(", StringComparison.Ordinal);
        int previewEnd = view.IndexOf("private void RenderVideoStartImageAspect", preview, StringComparison.Ordinal);
        string observed = view[preview..previewEnd];
        Assert.Contains("IsCurrentPickedVideoInput(visit, selection, requiresStartImage)", observed);
        Assert.Contains("_reviewedPickedVideoStart = null;", observed);
        int pin = observed.IndexOf("_reviewedPickedVideoStart = reviewed;", StringComparison.Ordinal);
        int guard = observed.LastIndexOf("if (!OwnsPreview()) return;", StringComparison.Ordinal);
        Assert.True(guard >= 0 && pin > guard);

        int generation = view.IndexOf("private async Task GenerateMediaAsync(", StringComparison.Ordinal);
        int refusePending = view.IndexOf("galleryStart is null && pickedReview is null", generation, StringComparison.Ordinal);
        int read = view.IndexOf(": await VideoStartImageUpload.ReadPickedFileAsync(selectedStartImage!, ticket.Token)", generation, StringComparison.Ordinal);
        int match = view.IndexOf("galleryStart is null && pickedReview?.Matches(reviewedVideoReference) != true", generation, StringComparison.Ordinal);
        int enhance = view.IndexOf("ApplyPromptEnhancementAsync(_enhanceVideo", generation, StringComparison.Ordinal);
        int dispatch = view.IndexOf("RunWithCompanionConsentAsync(request, type, progress, ticket.Token", generation, StringComparison.Ordinal);
        Assert.True(generation >= 0 && refusePending > generation && read > refusePending && match > read
            && enhance > match && dispatch > enhance);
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
