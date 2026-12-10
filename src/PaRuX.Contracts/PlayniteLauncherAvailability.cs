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
}
