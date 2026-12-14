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
