using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbResetModelWiringTests
{
    [Fact]
    public void Model_reset_reuses_review_invalidation_without_saving_or_resetting_the_camera()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int reset = source.IndexOf("void ResetModelChanges()", StringComparison.Ordinal);
        Assert.True(reset >= 0);
        int invalidate = source.IndexOf("void Invalidate()", reset, StringComparison.Ordinal);
        Assert.True(invalidate > reset);
        string resetBody = source[reset..invalidate];
        Assert.Contains("resetModel.Click += (_, _) => ResetModelChanges();", source);
        Assert.Contains("!StillHere() || !session.CanSaveGlbCopy(owner)", resetBody);
        Assert.Contains("ScaleModeChanged();", resetBody);
        Assert.Contains("GroundModeChanged();", resetBody);
        Assert.DoesNotContain("SaveTransformedGlbCopyAsync", resetBody);
        Assert.DoesNotContain("LocalGlbPreviewPanel.Create", resetBody);
        string retirement = source[invalidate..source.IndexOf("ContentDialogResult choice;", invalidate, StringComparison.Ordinal)];
        Assert.Contains("viewportHolder.Children.Add(originalPanel);", retirement);
        Assert.Contains("matchesReview = null;", retirement);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = false;", retirement);
    }
    [Fact]
    public void Restoring_last_reviewed_settings_never_reuses_previous_copy_or_approval()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int review = source.IndexOf("review.Click += async", StringComparison.Ordinal);
        int checkedInputs = source.IndexOf("if (!InputsStillMatch())", review, StringComparison.Ordinal);
        int successful = source.IndexOf("lastReviewedDraft = requestedDraft;", review, StringComparison.Ordinal);
        int error = source.IndexOf("catch (", review, StringComparison.Ordinal);
        Assert.True(review >= 0 && checkedInputs > review && successful > checkedInputs && error > successful);
        int restore = source.IndexOf("void RestoreReviewedSettings()", StringComparison.Ordinal);
        int reset = source.IndexOf("void ResetModelChanges()", StringComparison.Ordinal);
        Assert.True(restore >= 0 && reset > restore);
        string transition = source[restore..reset];
        Assert.Contains("!StillHere() || !session.CanSaveGlbCopy(owner)", transition);
        Assert.Contains("GroundModeChanged();", transition);
        Assert.DoesNotContain("SaveTransformedGlbCopyAsync", transition);
        Assert.DoesNotContain("IsPrimaryButtonEnabled = true", transition);
        Assert.Contains("bool HasPendingModelEdits() => revised != null || lastReviewedDraft is not null", source);
        Assert.Contains("lastReviewedDraft = null;", source[reset..]);
    }

}
