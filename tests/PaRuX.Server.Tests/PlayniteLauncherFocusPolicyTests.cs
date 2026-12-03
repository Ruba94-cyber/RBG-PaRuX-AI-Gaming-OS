using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherFocusPolicyTests
{
    [Theory]
    [InlineData(PlayniteLauncherPage.Settings, PlayniteLauncherPage.Home, PlayniteLauncherFocusAnchor.SettingsTile)]
    [InlineData(PlayniteLauncherPage.Shortcuts, PlayniteLauncherPage.Settings, PlayniteLauncherFocusAnchor.ShortcutsEntry)]
    [InlineData(PlayniteLauncherPage.Home, PlayniteLauncherPage.Settings, PlayniteLauncherFocusAnchor.FirstFocusable)]
    [InlineData(PlayniteLauncherPage.Settings, PlayniteLauncherPage.Shortcuts, PlayniteLauncherFocusAnchor.FirstFocusable)]
    [InlineData(PlayniteLauncherPage.Home, PlayniteLauncherPage.Home, PlayniteLauncherFocusAnchor.FirstFocusable)]
    public void Back_selects_the_entry_that_opened_the_subpage(PlayniteLauncherPage from,
        PlayniteLauncherPage to, PlayniteLauncherFocusAnchor expected) =>
        Assert.Equal(expected, PlayniteLauncherFocusPolicy.ForTransition(from, to));

    [Theory]
    [InlineData(4, 4, false, true, true, false)]  // A refresh never steals usable focus.
    [InlineData(4, 4, false, true, false, true)]  // Rescue lost/hidden focus on the same page.
    [InlineData(4, 4, false, false, true, true)]  // Back deliberately chooses its anchor.
    [InlineData(4, 6, false, false, false, false)] // Back-and-forth has made the queued request stale.
    [InlineData(4, 6, false, true, false, false)]
    [InlineData(4, 4, true, false, false, false)]
    [InlineData(4, 4, true, true, false, false)]
    public void Focus_requests_are_scoped_to_the_live_page(int requestedEpoch, int currentEpoch,
        bool disposed, bool rescueOnly, bool hasValidFocus, bool expected) =>
        Assert.Equal(expected, PlayniteLauncherFocusPolicy.ShouldApply(requestedEpoch, currentEpoch,
            disposed, rescueOnly, hasValidFocus));
}
