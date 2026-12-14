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
}
