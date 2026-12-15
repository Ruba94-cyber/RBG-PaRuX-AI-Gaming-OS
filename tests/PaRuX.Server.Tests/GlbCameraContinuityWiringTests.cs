using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbCameraContinuityWiringTests
{
    [Fact]
    public void Recentring_stays_with_the_exact_loaded_camera_and_does_not_change_the_reviewed_model()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string panel = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "LocalGlbPreviewPanel.cs"));

        Assert.Contains("""CreateInteractive(original, T, "Chat_GLB_Local", ownsPreview: StillHere)""", view);
        Assert.Contains("initialCamera: activePreview.ReadCamera(), ownsPreview: StillHere", view);
        Assert.Contains("automationPrefix + \"_CenterView\"", panel);
        Assert.Contains("result.Children.Add(center);", panel);
        int start = panel.IndexOf("center.Click +=", StringComparison.Ordinal);
        int end = panel.IndexOf("move.PreviewKeyDown +=", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string handler = panel[start..end];
        Assert.Contains("!result.IsLoaded || result.Parent == null || ownsPreview?.Invoke() == false", handler);
        Assert.Contains("pointer.HasValue || pan == Vector2.Zero) return;", handler);
        Assert.Contains("pan = Vector2.Zero;", handler);
        Assert.Contains("Invalidate();", handler);
        Assert.DoesNotContain("ApplyCamera", handler);
        Assert.DoesNotContain(".Value =", handler);
        Assert.DoesNotContain("SelectedIndex =", handler);
        Assert.DoesNotContain("Save", handler);
    }

    [Fact]
    public void Replacing_a_review_reads_only_the_current_view_and_returns_it_to_the_original()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));

        int review = source.IndexOf("review.Click +=", StringComparison.Ordinal);
        Assert.True(review >= 0);
        int verified = source.IndexOf("if (!InputsStillMatch())", review, StringComparison.Ordinal);
        int camera = source.IndexOf("initialCamera: activePreview.ReadCamera()", review, StringComparison.Ordinal);
        int adoption = source.IndexOf("activePreview = nextPreview;", review, StringComparison.Ordinal);
        Assert.True(verified > review && camera > verified && adoption > camera);

        int restore = source.IndexOf("originalPreview.ApplyCamera(activePreview.ReadCamera());", StringComparison.Ordinal);
        Assert.True(restore > adoption);
        int original = source.IndexOf("activePreview = originalPreview;", restore, StringComparison.Ordinal);
        int retire = source.IndexOf("matchesReview = null;", restore, StringComparison.Ordinal);
        Assert.True(original > restore && retire > original);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = false;", source[original..]);
    }
}
