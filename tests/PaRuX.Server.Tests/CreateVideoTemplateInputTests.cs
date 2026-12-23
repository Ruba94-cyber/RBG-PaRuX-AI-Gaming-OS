using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateVideoTemplateInputTests
{
    [Fact]
    public void Built_in_templates_have_distinct_reference_expectations()
    {
        var templates = WorkspaceTemplateCatalog.For(TemplateWorkspaces.MediaVideo);
        Assert.Equal("true", Assert.Single(templates, t => t.Id == "media.video.fromImage").Field("needsStartImage"));
        Assert.NotEqual("true", Assert.Single(templates, t => t.Id == "media.video.text").Field("needsStartImage"));
    }

    [Fact]
    public void Template_change_retires_the_previous_reference_and_pending_picker_or_gallery_handoff()
    {
        string view = Read();
        string template = Between(view, "private void ApplyVideoTemplate(", "private void SetVideoTemplateInput(");
        Assert.Contains("bool needsStartImage = template.Field(\"needsStartImage\") == \"true\";", template);
        Assert.Contains("SetVideoTemplateInput(needsStartImage);", template);
        string reset = Between(view, "private void SetVideoTemplateInput(", "private void UseVideoTextOnly()");
        Assert.Contains("++_videoStartPickerRequest;", reset);
        Assert.Contains("SetVideoStartImageAsync(null)", reset);
        Assert.Contains("_videoTemplateRequiresStartImage = needsStartImage;", reset);
        string text = Between(view, "private void UseVideoTextOnly()", "/// <summary>One-click aspect-ratio");
        Assert.Contains("SetVideoTemplateInput(false);", text);
        Assert.DoesNotContain("_videoPrompt.Text =", text);
        Assert.DoesNotContain("GenerateMediaAsync", text);
    }

    [Fact]
    public void Any_selected_video_reference_is_checked_once_before_enhancement()
    {
        string generation = Between(Read(), "private async Task GenerateMediaAsync(", "private async Task<(MediaAsset Asset");
        int block = generation.IndexOf("else if (type == \"video\")", StringComparison.Ordinal);
        int missing = generation.IndexOf("requiresVideoReference && !hasPickedVideoReference",
            block, StringComparison.Ordinal);
        Assert.True(missing >= 0);
        int read = generation.IndexOf("reviewedVideoReference = chatStart is not null", missing, StringComparison.Ordinal);
        Assert.True(read > missing);
        int check = generation.IndexOf("VideoStartImageHeader.Inspect(reviewedVideoReference)", read, StringComparison.Ordinal);
        Assert.True(check > read);
        int enhance = generation.IndexOf("ApplyPromptEnhancementAsync(_enhanceVideo", check, StringComparison.Ordinal);
        Assert.True(enhance > check);
        Assert.Contains("return;", generation[missing..read]);
        Assert.Contains(": await VideoStartImageUpload.ReadPickedFileAsync(selectedStartImage!, ticket.Token);", generation[read..check]);
        Assert.Contains("OwnsVideo()", generation[read..check]);
        int scope = generation.IndexOf("OwnsVideo()", enhance, StringComparison.Ordinal);
        int upload = generation.IndexOf("Convert.ToBase64String(reviewedVideoReference)", scope, StringComparison.Ordinal);
        Assert.True(scope > enhance && upload > scope);
        Assert.Contains("hasPickedVideoReference = !string.IsNullOrEmpty(selectedStartImage);", generation[..check]);
        Assert.Contains("if (hasPickedVideoReference)", generation[missing..read]);
        Assert.Contains("ticket.Token, OwnsVideo", generation[enhance..scope]);
        int endOfVideo = generation.IndexOf("else if (type is \"edit\"", enhance, StringComparison.Ordinal);
        Assert.True(endOfVideo > enhance);
        Assert.DoesNotContain("ReadPickedFileAsync(", generation[enhance..endOfVideo]);
        Assert.Single(generation.Split("ReadPickedFileAsync(selectedStartImage!", StringSplitOptions.None).Skip(1));
        Assert.DoesNotContain("SourceImageBase64 = Convert.ToBase64String(start)", generation);
    }

    [Fact]
    public void Exiting_video_retires_pending_picks_and_required_review_but_entering_does_not_consume_a_gallery_handoff()
    {
        string tabs = Read("src/PaRuX.App/Views/CreateWorkspaceView.Tabs.cs");
        string exit = Between(tabs, "if (_selectedMode == \"Video\" && selected != \"Video\")", "foreach (KeyValuePair");
        Assert.Contains("++_videoStartPickerRequest;", exit);
        Assert.Contains("++_videoInputVisit;", exit);
        Assert.DoesNotContain("SetVideoStartImageAsync", exit);
        string view = Read();
        Assert.Contains("_videoTemplateRequiresStartImage == requiresStartImage && _videoInputVisit == visit && _videoStartImageRevision == selection", view);
        Assert.Contains("_selectedMode == \"Video\" && _createLoaded && Visibility == Visibility.Visible", view);
    }

    [Fact]
    public void Required_review_can_retire_before_model_or_dialog_without_changing_other_callers()
    {
        string enhancer = Read("src/PaRuX.App/Views/MediaPromptEnhancerUi.cs");
        string preflight = Between(enhancer, "GetStatusAsync(ct)", "PromptEnhancementResult result =");
        Assert.Contains("if (stillCurrent?.Invoke() == false) return null;", preflight);
        string model = Between(enhancer, "PromptEnhancementResult result =", "await ChatClient.Current.StreamAsync(");
        Assert.Contains("if (stillCurrent?.Invoke() == false) throw new OperationCanceledException(token);", model);
        string preDialog = Between(enhancer, "cloudConsent: false, ct: ct);", "var original =");
        Assert.Contains("if (stillCurrent?.Invoke() == false) return null;", preDialog);
        Assert.Contains("if (stillCurrent?.Invoke() == false || choice == ContentDialogResult.None) return null;", enhancer);
    }

    [Fact]
    public void Hiding_cached_create_retires_pending_video_input_without_resetting_selected_reference()
    {
        string main = Read("src/PaRuX.App/MainWindow.LazyPages.cs");
        string hide = Between(main, "private void HideLazyPages()", "private void ShowLazyPageError(");
        Assert.Contains("page = entry.Value.Instance;", hide);
        Assert.Contains("page.Visibility = Visibility.Collapsed;", hide);

        string view = Read();
        Assert.Contains("RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => OnCreateWorkspaceVisibilityChanged());", view);
        string callback = Between(view, "private void OnCreateWorkspaceVisibilityChanged()", "private void ObserveModelInventory()");
        string retirement = Between(callback, "if (Visibility != Visibility.Visible)", "ObserveModelInventory();");
        Assert.Contains("++_videoStartPickerRequest;", retirement);
        Assert.Contains("++_videoInputVisit;", retirement);
        Assert.DoesNotContain("SetVideoStartImageAsync", callback);
        Assert.DoesNotContain("SelectMode(", callback);
    }

    [Fact]
    public void Picked_input_scope_retires_on_gaming_and_at_each_existing_retry_boundary()
    {
        string result = Read("src/PaRuX.App/Views/CreateWorkspaceView.Result.cs");
        string game = Between(result, "private void OnCreateGamingStateChanged(", "private void LaunchResult(");
        Assert.Contains("++_videoInputVisit;", game);
        string view = Read();
        string retry = Between(view, "private async Task<(MediaAsset Asset", "private async Task<string> SaveMediaAssetAsync");
        Assert.Contains("if (stillCurrent?.Invoke() == false || exactVideoSource?.Invoke() == false)\n                    throw new OperationCanceledException(ct);", retry);
        Assert.Contains("continueVideo = OwnsVideo;", view);
        Assert.Contains("await RunWithCompanionConsentAsync(request, type, progress, ticket.Token,", view);
        Assert.Contains("continueInpaint ?? continueVideo ?? continueImage ?? continueReviewedEdit, type == \"video\" ? review => acceptedVideo = review : null,", view);
        string video = Between(view, "else if (type == \"video\")", "else if (type is \"edit\"");
        Assert.DoesNotContain("continueInpaint =", video);
        Assert.Contains("CheckCurrent();\n                return await MediaJobClient.Current.RunWithReceiptAsync(request, progress, ct, acceptedVideo,\n                    acceptedVideo is null ? null : CheckCurrent);", retry);
        Assert.Contains("CheckCurrent();\n                var content", retry);
        Assert.Contains("await dialog.ShowAsync();\n                CheckCurrent();", retry);
        Assert.Contains("CheckCurrent();\n                _progress.Value = 0;", retry);
        string decision = Between(retry, "ContentDialogResult choice = await dialog.ShowAsync();", "fetched = await MediaJobClient.Current.FetchCompanionsAsync(plan, ct);");
        Assert.Contains("if (choice != ContentDialogResult.Primary)\n                    throw new MediaDependencyJobException", decision);
        string replay = Between(retry, "Retrying the media job once", "return await MediaJobClient.Current.RunWithReceiptAsync(request, progress, ct, acceptedVideo,\n                    acceptedVideo is null ? null : CheckCurrent);");
        Assert.Contains("CheckCurrent();", replay);
    }

    private static string Between(string text, string first, string last)
    {
        int begin = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(begin >= 0, first);
        int end = text.IndexOf(last, begin, StringComparison.Ordinal);
        Assert.True(end > begin, last);
        return text[begin..end];
    }

    private static string Read(string relative = "src/PaRuX.App/Views/CreateWorkspaceView.cs")
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }
}
