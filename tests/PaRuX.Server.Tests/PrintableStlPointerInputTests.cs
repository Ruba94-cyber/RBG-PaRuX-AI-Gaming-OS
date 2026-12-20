using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlPointerInputTests
{
    [Fact]
    public void Pointer_press_requires_the_live_review_before_ruler_hole_or_drag_input()
    {
        string source = ReadViewport();
        string press = Section(source, "image.PointerPressed +=", "image.PointerMoved +=");
        int admission = press.IndexOf("e.Handled || pointerId.HasValue || !OwnsPointerInput()", StringComparison.Ordinal);
        Assert.True(admission >= 0);
        Assert.True(admission < press.IndexOf("PlaceRulerPoint(", StringComparison.Ordinal));
        Assert.True(admission < press.IndexOf("PlaceHoleCenter(", StringComparison.Ordinal));
        Assert.True(admission < press.IndexOf("CapturePointer(", StringComparison.Ordinal));
        Assert.Contains("OwnsPointerInput() => !closed && image.IsLoaded && scope.IsCurrent();", source);
    }

    [Fact]
    public void Matching_drag_releases_on_retirement_before_any_further_camera_change()
    {
        string source = ReadViewport();
        string move = Section(source, "image.PointerMoved +=", "image.PointerWheelChanged +=");
        int identity = move.IndexOf("if (pointerId != e.Pointer.PointerId) return;", StringComparison.Ordinal);
        int admission = move.IndexOf("if (!OwnsPointerInput())", StringComparison.Ordinal);
        int release = move.IndexOf("EndDrag(image, e);", StringComparison.Ordinal);
        int mutation = move.IndexOf("var point = e.GetCurrentPoint(image).Position;", StringComparison.Ordinal);
        Assert.True(identity >= 0 && admission > identity && release > admission && mutation > release);
        Assert.Contains("if (e.Handled) return;", move[..mutation]);
        string cleanup = Section(source, "void EndDrag(", "static double NormalizeYaw");
        Assert.Contains("pointerId = null;", cleanup);
        Assert.Contains("image.ReleasePointerCapture(e.Pointer);", cleanup);
    }

    [Fact]
    public void Wheel_zoom_respects_current_drag_and_zoom_limits_before_consuming_scroll()
    {
        string wheel = Section(ReadViewport(), "image.PointerWheelChanged +=", "image.PointerReleased +=");
        int admission = wheel.IndexOf("e.Handled || pointerId.HasValue || !OwnsPointerInput()", StringComparison.Ordinal);
        int point = wheel.IndexOf("e.GetCurrentPoint(image)", StringComparison.Ordinal);
        int clamp = wheel.IndexOf("if (zoom.Value == previousZoom) return;", StringComparison.Ordinal);
        int pan = wheel.IndexOf("PanForAnchoredZoom(", StringComparison.Ordinal);
        int consume = wheel.IndexOf("e.Handled = true;", StringComparison.Ordinal);
        Assert.True(admission >= 0 && point > admission && clamp > point && pan > clamp && consume > pan);
        Assert.Contains("pointer.Properties.IsHorizontalMouseWheel || delta == 0", wheel);
    }

    private static string Section(string source, string begin, string end)
    {
        int first = source.IndexOf(begin, StringComparison.Ordinal);
        Assert.True(first >= 0);
        int last = source.IndexOf(end, first, StringComparison.Ordinal);
        Assert.True(last > first);
        return source[first..last];
    }

    private static string ReadViewport()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
