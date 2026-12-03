namespace PaRuX.Contracts;

// These are focus destinations, never launcher actions. Moving focus cannot invoke a command.
public enum PlayniteLauncherPage { Home, Settings, Shortcuts }
public enum PlayniteLauncherFocusAnchor { FirstFocusable, SettingsTile, ShortcutsEntry }

public static class PlayniteLauncherFocusPolicy
{
    public static PlayniteLauncherFocusAnchor ForTransition(PlayniteLauncherPage from, PlayniteLauncherPage to) =>
        (from, to) switch
        {
            (PlayniteLauncherPage.Settings, PlayniteLauncherPage.Home) => PlayniteLauncherFocusAnchor.SettingsTile,
            (PlayniteLauncherPage.Shortcuts, PlayniteLauncherPage.Settings) => PlayniteLauncherFocusAnchor.ShortcutsEntry,
            _ => PlayniteLauncherFocusAnchor.FirstFocusable
        };

    public static bool ShouldApply(int requestedEpoch, int currentEpoch, bool disposed,
        bool rescueOnly, bool hasValidFocus) =>
        requestedEpoch == currentEpoch && !disposed && (!rescueOnly || !hasValidFocus);
}
