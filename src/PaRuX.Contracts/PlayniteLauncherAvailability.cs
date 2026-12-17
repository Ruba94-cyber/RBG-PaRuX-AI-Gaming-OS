namespace PaRuX.Contracts;

/// <summary>Presentation only. Detected executables are not authorization or proof of a launch.</summary>
public readonly record struct PlayniteLauncherAvailability(
    bool StatusKnown, bool Skipped, bool DesktopDetected, bool FullscreenDetected, bool CanSwitch)
{
    public bool CanLaunch(string? mode) => mode switch
    {
        PlayniteModes.Desktop => DesktopDetected,
        PlayniteModes.Console => FullscreenDetected,
        _ => false
    };

    public bool IsPartial => DesktopDetected != FullscreenDetected;
    public bool ShowSetup => !DesktopDetected || !FullscreenDetected;

    public static PlayniteLauncherAvailability FromStatus(PlayniteStatusDto? status)
    {
        if (status is null) return default;
        var component = status.Component;
        if (component is not { Detected: true, Skipped: false })
            return new(true, component?.Skipped == true, false, false, false);
        bool desktop = !string.IsNullOrWhiteSpace(component.DesktopExe);
        bool fullscreen = !string.IsNullOrWhiteSpace(component.FullscreenExe);
        bool canSwitch = status.Session is { PaRuXLaunchedPlaynite: true } owned &&
            PlayniteLauncherForegroundPolicy.HasKnownNoGame(owned) && (owned.LaunchedMode switch
        {
            PlayniteModes.Desktop => fullscreen,
            PlayniteModes.Console => desktop,
            _ => false
        });
        return new(true, false, desktop, fullscreen, canSwitch);
    }

    public static PlayniteOwnedLaunchReturnAnchor? ConfirmOwnedLaunchReturn(PlayniteLaunchResultDto? result) =>
        result is { Ok: true, OwnedLaunchReturnAnchor: { BeforeCloseCounter: >= 0 } anchor }
        && anchor.LauncherEpoch != Guid.Empty && PlayniteModes.IsValid(result.Mode)
        && ((result.Outcome == "started" && result.ExistingProcessOwnedByPaRuX != false) ||
            (result.Outcome == "already-running" && result.ExistingProcessOwnedByPaRuX == true))
            ? anchor : null;

    public static PlayniteSwitchReturnAnchor? ReviewSwitch(PlayniteStatusDto? status) =>
        FromStatus(status).CanSwitch && status is { ReviewedSwitchSupported: true, Session: { } session } && session.LauncherEpoch != Guid.Empty
        && session.PaRuXLaunchedClosedCounter >= 0 && PlayniteModes.IsValid(session.LaunchedMode)
            ? new(session.LauncherEpoch, session.PaRuXLaunchedClosedCounter, session.LaunchedMode!) : null;

    public static PlayniteSwitchReturnAnchor? ConfirmSwitchReturn(PlayniteStatusDto? before, PlayniteLaunchResultDto? result)
    {
        if (!FromStatus(before).CanSwitch || before?.Session is not { } session ||
            result is not { Ok: true, Outcome: "started", SwitchReturnAnchor: { } anchor } ||
            session.LauncherEpoch == Guid.Empty || anchor.LauncherEpoch != session.LauncherEpoch ||
            anchor.BeforeCloseCounter < 0 || anchor.BeforeCloseCounter != session.PaRuXLaunchedClosedCounter ||
            anchor.PreviousMode != session.LaunchedMode)
            return null;
        string? target = session.LaunchedMode switch
        {
            PlayniteModes.Console => PlayniteModes.Desktop,
            PlayniteModes.Desktop => PlayniteModes.Console,
            _ => null
        };
        return target is not null && result.Mode == target ? anchor : null;
    }

}

/// <summary>Pure admission for a delayed raise; legacy/external/mismatched processes cannot borrow a handoff.</summary>
public static class PlayniteFullscreenFocusPolicy
{
    public static PlayniteOwnedFullscreenFocus? FromLaunch(PlayniteLaunchResultDto? launch) =>
        launch is { Ok: true, Mode: PlayniteModes.Console, Outcome: "started", ExistingProcessOwnedByPaRuX: not false, OwnedFullscreenFocus: { } focus }
        && PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(launch) is not null && IsValid(focus) ? focus : null;

    public static bool Matches(PlayniteOwnedFullscreenFocus expected, int observedPid, DateTime observedStartedUtc,
        string? observedPath, uint windowOwnerPid) =>
        IsValid(expected) && observedPid == expected.Pid && windowOwnerPid == (uint)expected.Pid
        && observedStartedUtc.Kind == DateTimeKind.Utc && observedStartedUtc == expected.StartedUtc
        && string.Equals(expected.ExecutablePath, observedPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsValid(PlayniteOwnedFullscreenFocus focus)
    {
        if (focus.Pid <= 0 || focus.StartedUtc.Kind != DateTimeKind.Utc || focus.StartedUtc == DateTime.MinValue ||
            string.IsNullOrEmpty(focus.ExecutablePath) || focus.ExecutablePath.Length > 1024 ||
            focus.ExecutablePath.Any(char.IsControl)) return false;
        try
        {
            return Path.IsPathFullyQualified(focus.ExecutablePath)
                && string.Equals(Path.GetFileName(focus.ExecutablePath), "Playnite.FullscreenApp.exe", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFullPath(focus.ExecutablePath), focus.ExecutablePath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
