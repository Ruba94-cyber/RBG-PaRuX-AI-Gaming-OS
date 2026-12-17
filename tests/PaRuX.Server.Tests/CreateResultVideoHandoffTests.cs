using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateResultVideoHandoffTests
{
    [Theory]
    [InlineData("generated.PNG", true)]
    [InlineData("generated.jpg", true)]
    [InlineData("generated.JPEG", true)]
    [InlineData("generated.webp", true)]
    [InlineData("generated.bmp", false)]
    [InlineData("generated.png.mp4", false)]
    [InlineData("generated.webp ", false)]
    [InlineData(null, false)]
    public void Result_offers_only_formats_supported_by_the_start_image_loader(string? path, bool eligible) =>
        Assert.Equal(eligible, VideoStartImageUpload.IsSupportedGeneratedFileName(path));

    [Fact]
    public void A_result_cannot_override_a_new_picker_clear_or_replacement_and_never_dispatches_media()
    {
        const string target = "src/PaRuX.App/Views/CreateWorkspaceView.Result.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, target)))
            root = root.Parent;
        Assert.NotNull(root);
        string result = File.ReadAllText(Path.Combine(root.FullName, target));
        const string start = "private async void UseResultAsVideoStart_Click";
        string handoff = result.Split(start)[1].Split("private static Button ResultButton")[0];
        Assert.Contains("_resultPath is not { } result", handoff);
        Assert.Contains("VideoStartImageUpload.IsSupportedGeneratedFileName(result)", handoff);
        Assert.Contains("long handoff = ++_videoStartPickerRequest;", handoff);
        Assert.Contains("SelectMode(\"Video\");", handoff);
        Assert.Contains("handoff != _videoStartPickerRequest", handoff);
        Assert.Contains("!string.Equals(result, _resultPath, StringComparison.Ordinal)", handoff);
        Assert.Contains("await SetVideoStartImageAsync(result);", handoff);
        Assert.DoesNotContain("_videoStartImagePath =", result);
        Assert.DoesNotContain("GenerateMediaAsync", handoff);
        Assert.DoesNotContain("MediaJob", handoff);
        Assert.DoesNotContain("Prewarm", handoff);
    }

    [Fact]
    public void The_shared_picker_path_retires_old_advice_and_pins_generation_to_the_same_revision()
    {
        const string target = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, target)))
            root = root.Parent;
        Assert.NotNull(root);
        string create = File.ReadAllText(Path.Combine(root.FullName, target));
        string selection = create.Split("private async Task SetVideoStartImageAsync")[1]
            .Split("private void RenderVideoStartImageAspect")[0];
        Assert.Contains("long selection = ++_videoStartImageRevision;", selection);
        Assert.Contains("_videoStartImageHeader = null;", selection);
        Assert.Contains("_videoStartCheck.Text = string.Empty;", selection);
        Assert.Contains("if (!OwnsPreview()) return;", selection);
        Assert.Contains("OwnsPreview() => IsCurrentPickedVideoInput(visit, selection, requiresStartImage);", selection);
        Assert.Contains("RenderVideoStartImageAspect();", selection);
        Assert.Contains("if (picker == _videoStartPickerRequest && !string.IsNullOrEmpty(picked)", create);
        string admission = Between(create, "private bool IsCurrentPickedVideoInput(", "private async Task GenerateMediaAsync(");
        Assert.Contains("_selectedMode == \"Video\"", admission);
        Assert.Contains("!GamingManager.Current.IsActive", admission);
        Assert.Contains("!LocalAiController.Current.IsGameActive()", admission);
        Assert.Contains("_videoTemplateRequiresStartImage == requiresStartImage", admission);
        Assert.Contains("_videoInputVisit == visit && _videoStartImageRevision == selection", admission);

        string generation = Between(create, "private async Task GenerateMediaAsync(", "private async Task<(MediaAsset Asset");
        Assert.Contains("string? selectedStartImage = type == \"video\" ? _videoStartImagePath : null;", generation);
        Assert.Contains("long selectedStartImageRevision = _videoStartImageRevision;", generation);
        Assert.Contains("long videoVisit = _videoInputVisit;", generation);
        Assert.Contains("OwnsPickedVideoReference() => IsCurrentPickedVideoInput(videoVisit, selectedStartImageRevision, requiresVideoReference);", generation);
        Assert.Contains("continuePickedVideo = hasPickedVideoReference ? OwnsPickedVideoReference : null;", generation);

        string preflight = Between(generation, "else if (type == \"video\")", "else if (type is \"edit\"");
        string read = "reviewedVideoReference = await VideoStartImageUpload.ReadPickedFileAsync(selectedStartImage!, ticket.Token);";
        string guard = "if (!OwnsPickedVideoReference()) { FinishOperation(ticket); return; }";
        string beforeRead = Between(preflight, "ticket = BeginOperation(", read);
        Assert.Contains(guard, beforeRead);
        Assert.Contains("ticket.Token.ThrowIfCancellationRequested();", beforeRead);
        string afterRead = Between(preflight, read, "VideoStartImageHeader.Inspect(reviewedVideoReference)");
        Assert.Contains(guard, afterRead);
        Assert.Contains("ticket.Token.ThrowIfCancellationRequested();", afterRead);
        string afterEnhancement = preflight[preflight.IndexOf("if (!await ApplyPromptEnhancementAsync(_enhanceVideo", StringComparison.Ordinal)..];
        Assert.Contains(guard, afterEnhancement);
        Assert.DoesNotContain("ReadPickedFileAsync(", afterEnhancement);

        string reuse = Between(generation, "ticket ??= BeginOperation(", "var jobClock");
        Assert.Contains("if (selectedStartImageRevision != _videoStartImageRevision)", reuse);
        Assert.Contains("if (reviewedVideoReference is not null)", reuse);
        Assert.Contains(guard, Between(reuse, "if (reviewedVideoReference is not null)", "request.SourceImageBase64 = Convert.ToBase64String(reviewedVideoReference);"));
        Assert.DoesNotContain("ReadPickedFileAsync(", reuse);
        Assert.Contains("await RunWithCompanionConsentAsync(request, type, progress, ticket.Token,", generation);
        Assert.Contains("continueInpaint ?? continuePickedVideo, type == \"video\" ? review => acceptedVideo = review : null);", generation);
    }

    private static string Between(string text, string start, string end)
    {
        int first = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, start);
        int last = text.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last > first, end);
        return text[first..last];
    }
}
