using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherFocusRescueTests
{
    [Fact]
    public void Starting_a_busy_action_captures_home_focus_before_disabling_and_never_activates_a_fallback()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "PlayniteLauncherSurface.cs"));
        int begin = view.IndexOf("private void SetBusy(bool busy)", StringComparison.Ordinal);
        int end = view.IndexOf("private bool ActionEnabled(", begin, StringComparison.Ordinal);
        string busy = view[begin..end];
        Assert.Contains("busy && !_busy && !_disposed && _page == Page.Home ? CurrentFocus() : null", busy);
        Assert.Contains("IsUsableFocus(focused) && actions.Any(action => IsInside(focused, action))", busy);
        int capture = busy.IndexOf("bool lostFocus = ", StringComparison.Ordinal);
        int disable = busy.IndexOf("action.IsEnabled = !busy && ActionEnabled(action)", StringComparison.Ordinal);
        int rescue = busy.IndexOf("QueueFocus(PlayniteLauncherFocusAnchor.FirstFocusable, rescueOnly: true)", StringComparison.Ordinal);
        Assert.True(capture >= 0 && disable > capture && rescue > disable);
        Assert.Contains("if (lostFocus)", busy[disable..rescue]);
        Assert.DoesNotContain("Click", busy);
        Assert.DoesNotContain("Invoke", busy);
    }

    [Fact]
    public void Status_refresh_detects_a_focused_stop_streaming_control_before_hiding_it_and_only_rescues_lost_focus()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "PlayniteLauncherSurface.cs"));

        Assert.Contains("if (_page != Page.Home || CurrentFocus() is not { } focused) return false;", view);
        Assert.Contains("!streamOn && _stopStreaming.Visibility == Visibility.Visible && IsInside(focused, _stopStreaming)", view);
        Assert.Contains("!canSwitch && _switch.Visibility == Visibility.Visible && IsInside(focused, _switch)", view);
        Assert.Contains("!fullscreenAvailable && IsInside(focused, _console)", view);
        Assert.Contains("!desktopAvailable && IsInside(focused, _desktop)", view);

        int render = view.IndexOf("private void Render()", StringComparison.Ordinal);
        int readsFocus = view.IndexOf("bool lostFocus = LosesHomeFocus(", render, StringComparison.Ordinal);
        int switchReview = view.IndexOf("bool canSwitch = PlayniteLauncherAvailability.ReviewSwitch(st) is not null;", render, StringComparison.Ordinal);
        int hidesSwitch = view.IndexOf("_switch.Visibility = canSwitch ?", render, StringComparison.Ordinal);
        Assert.True(switchReview > render && readsFocus > switchReview && hidesSwitch > readsFocus);
        Assert.Contains("available.DesktopDetected, canSwitch, streamOn", view[readsFocus..hidesSwitch]);
        int hidesStop = view.IndexOf("_stopStreaming.Visibility = streamOn", render, StringComparison.Ordinal);
        int rescue = view.IndexOf("QueueFocus(PlayniteLauncherFocusAnchor.FirstFocusable, rescueOnly: true);", hidesStop,
            StringComparison.Ordinal);
        Assert.True(render >= 0 && readsFocus > render && hidesStop > readsFocus && rescue > hidesStop);
        Assert.Contains("if (lostFocus)", view[hidesStop..rescue]);
        Assert.Contains("IsUsableFocus(CurrentFocus())", view);
        Assert.Contains("ShouldApply(epoch, _focusEpoch, _disposed, rescueOnly, hasValidFocus)", view);
    }
}
