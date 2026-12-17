using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbCameraContinuityWiringTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(6)]
    public void Fitting_resets_zoom_and_pan_without_rotating_the_current_view(int direction)
    {
        var camera = new LocalGlbPreviewCamera(-38, 67, 2.4, direction, new(43, -19));
        var fitted = camera.FitFrame(true, false, () => true)!.Value;
        Assert.Equal(camera with { Zoom = 1, Pan = System.Numerics.Vector2.Zero }, fitted);
        Assert.Equal(fitted, fitted.FitFrame(true, false, () => true));
    }

    [Fact]
    public void Fit_preserves_the_comparison_frame_selection()
    {
        var camera = new LocalGlbPreviewCamera(23, 70, 2, 4, new(80, 31))
            { KeepModelPositions = true };
        Assert.True(camera.FitFrame(true, false, () => true)!.Value.KeepModelPositions);
        Assert.False(LocalGlbPreviewCamera.Default.KeepModelPositions);
    }

    [Fact]
    public void Replacing_a_comparison_preserves_its_frame_without_showing_the_previous_original()
    {
        const string relative = "src/PaRuX.App/Services/LocalGlbPreviewPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("bool showOriginal = false;", view);
        Assert.Contains("bool keepModelPositions = start.KeepModelPositions;", view);
        Assert.Contains("IsChecked = keepModelPositions,", view);
        Assert.Contains("KeepModelPositions = keepModelPositions }, ApplyCamera);", view);
        int start = view.IndexOf("void ApplyCamera(Camera camera)", StringComparison.Ordinal);
        int fence = view.IndexOf("TryRead(camera.Direction, ownsPreview, out _)", start, StringComparison.Ordinal);
        int restore = view.IndexOf("keepModelPositions = camera.KeepModelPositions;", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && fence > start && restore > fence);
        Assert.Contains("keepPositions.IsChecked = keepModelPositions;", view[restore..]);
        Assert.Contains("ApplyCamera(Camera.Default with { KeepModelPositions = keepModelPositions })", view);
    }

    [Fact]
    public void Fitting_refuses_detached_dragging_retired_or_unknown_views()
    {
        var camera = new LocalGlbPreviewCamera(-38, 67, 2.4, 5, new(43, -19));
        Assert.Null(camera.FitFrame(false, false, () => true));
        Assert.Null(camera.FitFrame(true, true, () => true));
        Assert.Null(camera.FitFrame(true, false, () => false));
        Assert.Null((camera with { Direction = -1 }).FitFrame(true, false, () => true));
        Assert.NotNull(camera.FitFrame(true, false, null));
    }

    [Fact]
    public void Fit_control_uses_current_camera_without_changing_review_or_comparison_selection()
    {
        const string relative = "src/PaRuX.App/Services/LocalGlbPreviewPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("automationPrefix + \"_FitView\"", view);
        int start = view.IndexOf("fit.Click +=", StringComparison.Ordinal);
        int end = view.IndexOf("center.Click +=", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string handler = view[start..end];
        Assert.Contains("yaw.Value, pitch.Value, zoom.Value, view.SelectedIndex, pan", handler);
        Assert.Contains("FitFrame(result.IsLoaded && result.Parent != null, pointer.HasValue, ownsPreview)", handler);
        Assert.Contains("ApplyCamera(fitted)", handler);
        Assert.DoesNotContain("showOriginal", handler);
        Assert.Contains("KeepModelPositions = keepModelPositions", handler);
        Assert.DoesNotContain("keepModelPositions =", handler);
        Assert.DoesNotContain("Save", handler);
    }

    [Fact]
    public void Hiding_the_cached_chat_retires_glb_picker_preview_and_save_for_that_visit()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int opening = view.IndexOf("private async Task OpenLocalGlbAsync(", StringComparison.Ordinal);
        int preview = view.IndexOf("private async Task PreviewAndOrientGlbAsync(", StringComparison.Ordinal);
        Assert.True(opening >= 0 && preview > opening);
        string scope = view[opening..preview];

        Assert.Contains("if (!IsLoaded || Visibility != Visibility.Visible ||", scope);
        Assert.Contains("StillHere() => IsLoaded && Visibility == Visibility.Visible", scope);
        int subscribe = scope.IndexOf("RegisterPropertyChangedCallback(VisibilityProperty", StringComparison.Ordinal);
        int picker = scope.IndexOf("await picker.PickSingleFileAsync()", StringComparison.Ordinal);
        Assert.True(subscribe >= 0 && picker > subscribe);
        Assert.Contains("if (Visibility != Visibility.Visible) Invalidate();", scope);
        Assert.Contains("if (selected == null || !StillHere()) return;", scope);
        Assert.Contains("PreviewAndOrientGlbAsync(session, owner, root, path, StillHere", scope);
        Assert.Contains("UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);", scope);
    }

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
    public void Reverse_directions_feed_the_same_owned_preview_and_comparison_camera()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string panel = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "LocalGlbPreviewPanel.cs"));

        int prior = panel.IndexOf("""translate("Side view",""", StringComparison.Ordinal);
        int bottom = panel.IndexOf("""translate("Bottom view",""", StringComparison.Ordinal);
        int rear = panel.IndexOf("""translate("Rear view",""", StringComparison.Ordinal);
        int opposite = panel.IndexOf("""translate("Opposite side view",""", StringComparison.Ordinal);
        Assert.True(prior >= 0 && bottom > prior && rear > bottom && opposite > rear);
        Assert.Contains("if (!LocalGlbPreviewDirection.TryRead(camera.Direction, ownsPreview, out _)) return;", panel);
        Assert.Contains("if (result.IsLoaded && result.Parent != null) Draw();", panel);
        int draw = panel.IndexOf("void Draw()", StringComparison.Ordinal);
        int admit = panel.IndexOf("TryRead(view.SelectedIndex, ownsPreview, out var axis)", draw, StringComparison.Ordinal);
        int compare = panel.IndexOf("comparisonOriginal.RenderComparisonInto", draw, StringComparison.Ordinal);
        int owner = panel.IndexOf("if (!LocalGlbPreviewDirection.IsCurrent(ownsPreview)) return;", compare, StringComparison.Ordinal);
        int publish = panel.IndexOf("bitmap.Invalidate();", owner, StringComparison.Ordinal);
        Assert.True(draw >= 0 && admit > draw && compare > admit && owner > compare && publish > owner);
        Assert.Contains("keepModelPositions, axis", panel[compare..owner]);
        Assert.Contains("initialCamera: activePreview.ReadCamera(), ownsPreview: StillHere", view);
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
