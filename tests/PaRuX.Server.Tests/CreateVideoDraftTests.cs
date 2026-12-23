using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateVideoDraftTests
{
    [Theory]
    [InlineData(false, 7, 9, 10, false, true)]
    [InlineData(true, 7, 9, 10, true, true)]
    [InlineData(false, 8, 9, 10, false, false)]
    [InlineData(true, 8, 9, 10, true, false)]
    [InlineData(false, 7, 10, 10, false, false)]
    [InlineData(true, 7, 10, 10, true, false)]
    [InlineData(false, 7, 9, 12, false, false)]
    [InlineData(true, 7, 9, 12, true, false)]
    [InlineData(true, 7, 9, 10, false, false)]
    public void Text_and_image_video_own_only_the_original_visit_selection_and_recipe(
        bool originalReference, long visit, long selection, long revision, bool currentReference, bool current)
    {
        var draft = new CreateVideoDraft(7, 9, 10, 4, originalReference, "synthetic scene", 832, 480, 5.5, 24, 21, 9007199254740993);
        var request = new MediaJobRequest { Type = "video", Seed = -1 };
        draft.Apply(request);
        Assert.Equal("synthetic scene", request.Prompt);
        Assert.Equal((832, 480, 5.5, 24, 21), (request.Width, request.Height, request.DurationSeconds, request.Fps, request.Steps));
        Assert.Equal(9007199254740993, request.Seed);
        Assert.False(request.PromptAlreadyReviewed); // enhancement consent remains separate
        Assert.Empty(request.SourceImageBase64); // a reviewed image must still pass existing bytes checks
        Assert.Equal(current, draft.Owns(visit, selection, revision, 4, currentReference));
    }

    [Theory]
    [InlineData(4L, true)]
    [InlineData(5L, false)]
    [InlineData(null, false)]
    public void Draft_cannot_start_after_local_preference_mutation_or_while_it_is_unsettled(long? revision, bool owns)
    {
        var draft = new CreateVideoDraft(7, 9, 10, 4, false, "synthetic scene", 832, 480, 5.5, 24, 21, 9007199254740993);
        Assert.Equal(owns, draft.Owns(7, 9, 10, revision, false));
    }

    [Fact]
    public void Create_keeps_frozen_inputs_and_checks_original_draft_at_both_sends_without_losing_accepted_output()
    {
        const string viewPath = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string path) => File.ReadAllText(Path.Combine(root!.FullName, path));
        var view = Read(viewPath);
        int draft = view.IndexOf("draft.Apply(request)", StringComparison.Ordinal);
        // 97b42f5b2 takes either the exact saved Chat image or the picked file.
        int intake = view.IndexOf("reviewedVideoReference = chatStart is not null", StringComparison.Ordinal);
        Assert.Contains(": await VideoStartImageUpload.ReadPickedFileAsync(selectedStartImage!, ticket.Token);", view);
        int enhance = view.IndexOf("await ApplyPromptEnhancementAsync(_enhanceVideo", StringComparison.Ordinal);
        int send = view.IndexOf("continueInpaint ?? continueVideo ?? continueImage ?? continueReviewedEdit, type ==", StringComparison.Ordinal);
        int save = view.IndexOf("string path = await SaveMediaAssetAsync(asset", StringComparison.Ordinal);
        Assert.Contains("bool IsCurrent() => (continueInpaint ?? continueVideo ?? continueImage ?? continueReviewedEdit)?.Invoke() != false;", view);
        int afterSave = view.IndexOf("if (!IsCurrent()) { FinishOperation(ticket); return; }", save, StringComparison.Ordinal);
        int show = view.IndexOf("ShowResult(path);", save, StringComparison.Ordinal);
        Assert.True(draft >= 0 && draft < intake && intake < enhance && enhance < send);
        Assert.DoesNotContain("_videoWidth.Value", view[enhance..send]);
        Assert.True(send < save && save < afterSave && afterSave < show);
        Assert.Contains("if (_modelRefresh.ReadVideoPreferenceRevision() is not long preferenceRevision)", view);
        Assert.Contains("_modelRefresh.ReadVideoPreferenceRevision(), _videoTemplateRequiresStartImage", view);
        Assert.Contains("if (!storedResult && acceptedVideo is { } interrupted)", view);
        Assert.Contains("OfferInterruptedVideoReview(interrupted, recoveryVisit)", view);
        Assert.Equal(2, view.Split("acceptedVideo is null ? null : CheckCurrent", StringSplitOptions.None).Length - 1);

        var client = Read("src/PaRuX.App/Services/MediaJobClient.cs");
        int entry = client.IndexOf("internal Task<(MediaAsset Asset, MediaJobProvenance? Provenance)> RunWithReceiptAsync", StringComparison.Ordinal);
        int review = client.IndexOf("ReadReviewedVideoJobAsync", StringComparison.Ordinal);
        Assert.Contains("verifyBeforeCreate: verifyBeforeCreate", client[entry..review]);
        int check = client.IndexOf("verifyBeforeCreate?.Invoke();", StringComparison.Ordinal);
        int post = client.IndexOf("await transport.SendAsync(create, completion, createToken)", StringComparison.Ordinal);
        Assert.True(check >= 0 && check < post);
        Assert.DoesNotContain("await ", client[check..post]);
    }
}
