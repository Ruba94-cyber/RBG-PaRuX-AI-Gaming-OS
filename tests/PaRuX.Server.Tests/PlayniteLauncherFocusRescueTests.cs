using PaRuX.Contracts;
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
        Assert.True(render >= 0);
        int stopAvailability = view.IndexOf("bool canStopStreaming = streaming?.CanStop == true;", render, StringComparison.Ordinal);
        int readsFocus = view.IndexOf("bool lostFocus = LosesHomeFocus(", render, StringComparison.Ordinal);
        int switchReview = view.IndexOf("bool canSwitch = PlayniteLauncherAvailability.ReviewSwitch(st) is not null;", render, StringComparison.Ordinal);
        int hidesSwitch = view.IndexOf("_switch.Visibility = canSwitch ?", render, StringComparison.Ordinal);
        Assert.True(stopAvailability > render && switchReview > stopAvailability
            && readsFocus > switchReview && hidesSwitch > readsFocus);
        Assert.Contains("available.DesktopDetected, canSwitch, canStopStreaming", view[readsFocus..hidesSwitch]);
        int hidesStop = view.IndexOf("_stopStreaming.Visibility = canStopStreaming ? Visibility.Visible : Visibility.Collapsed;",
            render, StringComparison.Ordinal);
        int rescue = view.IndexOf("QueueFocus(PlayniteLauncherFocusAnchor.FirstFocusable, rescueOnly: true);", hidesStop,
            StringComparison.Ordinal);
        Assert.True(render >= 0 && readsFocus > render && hidesStop > readsFocus && rescue > hidesStop);
        int guard = view.IndexOf("if (lostFocus)", hidesStop, StringComparison.Ordinal);
        Assert.True(guard > hidesStop && rescue > guard);
        Assert.DoesNotContain("Click", view[guard..rescue]);
        Assert.DoesNotContain("Invoke", view[guard..rescue]);
        Assert.Contains("IsUsableFocus(CurrentFocus())", view);
        Assert.Contains("ShouldApply(epoch, _focusEpoch, _disposed, rescueOnly, hasValidFocus)", view);
    }

    [Theory]
    [InlineData("Active", false, false, false, true)]
    [InlineData("Active", true, true, true, false)]
    [InlineData("Idle", false, true, false, true)]
    [InlineData("Failed", true, false, false, true)]
    [InlineData("Idle", false, false, false, false)]
    [InlineData("Stopping", false, false, true, false)]
    [InlineData("Unconfirmed", true, true, false, false)]
    [InlineData(null, false, false, false, false)]
    public void Actual_stop_availability_distinguishes_stream_activity_from_actionability(
        string? state, bool pendingDisplay, bool pendingOwned, bool recovering, bool expected)
    {
        StreamingRecoveryObservation? observation = state is null ? null
            : new(Guid.NewGuid(), state, pendingDisplay, pendingOwned, recovering);

        Assert.Equal(expected, observation?.CanStop == true);
    }
}
