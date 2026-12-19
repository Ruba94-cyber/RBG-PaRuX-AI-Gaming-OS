using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

// ---- Playnite integration (optional USER_MANAGED / SYSTEM_DETECTED component). PaRuX never edits Playnite's files, config, themes or library. ----

public static class PlayniteModes
{
    public const string Desktop = "desktop";
    public const string Console = "console";
    public static bool IsValid(string? mode) => mode is Desktop or Console;
}

/// <summary>What was found on this PC. Read-only evidence; "Source" says where it was found.</summary>
public sealed class PlayniteComponentDto
{
    public string Id { get; set; } = "playnite";
    public ComponentOwnership Ownership { get; set; } = ComponentOwnership.SYSTEM_DETECTED;
    public bool Detected { get; set; }
    /// <summary>"installed" | "portable" | "running" | "located" | "none"</summary>
    public string InstallKind { get; set; } = "none";
    /// <summary>"registry" | "local-app-data" | "app-data" | "program-files" | "process" | "user-located" | "none"</summary>
    public string Source { get; set; } = "none";
    public string? Folder { get; set; }
    public string? DesktopExe { get; set; }
    public string? FullscreenExe { get; set; }
    public string? Version { get; set; }
    public bool Running { get; set; }
    /// <summary>True when the owner chose "Skip": nothing is probed in the background and no AI yield happens.</summary>
    public bool Skipped { get; set; }
    public string[] Actions { get; set; } = System.Array.Empty<string>();
}

public sealed class PlayniteSettingsDto
{
    /// <summary>Stop PaRuX-owned inference while a Playnite game runs and give AI back afterwards. On by default.</summary>
    public bool AiYieldEnabled { get; set; } = true;
    /// <summary>"desktop" | "console" (Playnite Fullscreen).</summary>
    public string StartMode { get; set; } = PlayniteModes.Desktop;
    public string? TargetDisplayId { get; set; }
    /// <summary>Console mode only when the chosen display is connected; otherwise the fallback below applies.</summary>
    public bool ConsoleOnlyWhenTargetConnected { get; set; }
    /// <summary>"normal" | "minimized" (ConsoleStartupPolicy fallbacks) when the chosen display is missing.</summary>
    public string FallbackWithoutDisplay { get; set; } = ConsoleStartupPolicy.FallbackNormal;
    public bool ReturnToPaRuXOnClose { get; set; } = true;
    /// <summary>Start Playnite (in StartMode) when PaRuX itself starts. Off by default.</summary>
    public bool LaunchAtStartup { get; set; }
    /// <summary>When PaRuX itself starts in Console mode, start Playnite Fullscreen (with the theme the owner selected in Playnite). On by default; needs Playnite found and not skipped.</summary>
    public bool ConsoleStartsPlaynite { get; set; } = true;
    public bool Skipped { get; set; }
}

/// <summary>Exact reviewed preferences. Skip/Unskip and the located folder are separately owned.</summary>
public sealed record PlayniteReviewedPreferences(
    [property: JsonRequired] bool AiYieldEnabled,
    [property: JsonRequired] string StartMode,
    [property: JsonRequired] string? TargetDisplayId,
    [property: JsonRequired] bool ConsoleOnlyWhenTargetConnected,
    [property: JsonRequired] string FallbackWithoutDisplay,
    [property: JsonRequired] bool ReturnToPaRuXOnClose,
    [property: JsonRequired] bool LaunchAtStartup,
    [property: JsonRequired] bool ConsoleStartsPlaynite)
{
    public static PlayniteReviewedPreferences Capture(PlayniteSettingsDto dto) => new(dto.AiYieldEnabled,
        dto.StartMode, dto.TargetDisplayId, dto.ConsoleOnlyWhenTargetConnected, dto.FallbackWithoutDisplay,
        dto.ReturnToPaRuXOnClose, dto.LaunchAtStartup, dto.ConsoleStartsPlaynite);
}

public sealed record PlayniteReviewedPreferencesEdit(
    [property: JsonRequired] PlayniteReviewedPreferences Expected,
    [property: JsonRequired] PlayniteReviewedPreferences Desired);

/// <summary>Owner-only observation, never authority to start forwarding input.</summary>
public sealed record PlayniteControllerSessionDto(ManualGamePadSessionReceipt? Session);

public sealed class PlayniteSessionDto
{
    /// <summary>"idle" | "game-detected" | "yielding" | "yielded" | "restoring" | "user-override" | "failed" | "disabled"</summary>
    public string State { get; set; } = "idle";
    public bool PlayniteRunning { get; set; }
    public bool PaRuXLaunchedPlaynite { get; set; }
    public string? LaunchedMode { get; set; }
    public int TrackedProcessCount { get; set; }
    /// <summary>A confirmed game session can still be active while no process is present during exit grace.</summary>
    public bool GameSessionActive { get; set; }
    public string? GameProcessName { get; set; }
    public DateTime? SessionStartedUtc { get; set; }
    public DateTime? LastEndedUtc { get; set; }
    /// <summary>Process fields describe the last observation, or no observation at all,
    /// when true. They cannot establish a close or support-app handoff.</summary>
    public bool ProcessSnapshotUnavailable { get; set; }
    /// <summary>In-memory sequence of successfully published process observations, scoped to LauncherEpoch.
    /// Zero means unknown (including an older Core); repeated status reads do not increment it.</summary>
    public long ProcessObservationSequence { get; set; }
    public string? LastError { get; set; }
    public int YieldAttempts { get; set; }
    /// <summary>Increments each time a Playnite process PaRuX started has closed; the app returns to PaRuX on a change.</summary>
    public long PaRuXLaunchedClosedCounter { get; set; }
    /// <summary>In-memory ownership generation; counters from different launchers do not have a common history.</summary>
    public Guid LauncherEpoch { get; set; }
}

/// <summary>
/// Pure return-to-AI policy. The caller captures the close counter before opening
/// Playnite, so even a process that closes before the first UI poll is observed.
/// Never bring PaRuX forward while another PaRuX-started Playnite is still alive.
/// </summary>
public static class PlayniteReturnWatchPolicy
{
    internal static bool HasActiveGame(PlayniteSessionDto session) =>
        session.GameSessionActive || session.TrackedProcessCount != 0;

    public static bool ShouldBringForward(long? beforeLaunchCounter, PlayniteStatusDto? current, bool forceReturn = false) =>
        beforeLaunchCounter.HasValue &&
        current is not null &&
        (current.Settings.ReturnToPaRuXOnClose || forceReturn) &&
        !current.Session.PaRuXLaunchedPlaynite &&
        !current.Session.PlayniteRunning &&
        !current.Component.Running &&
        !HasActiveGame(current.Session) &&
        current.Session.PaRuXLaunchedClosedCounter > beforeLaunchCounter.Value;

    /// <summary>
    /// Clear an owned Console handoff after the exact Playnite launch has closed and
    /// every tracked game has exited. This deliberately does NOT depend on the
    /// optional "bring PaRuX to front" preference.
    /// </summary>
    public static bool OwnedCloseSettled(long? beforeLaunchCounter, PlayniteStatusDto? current) =>
        beforeLaunchCounter.HasValue &&
        current is not null &&
        !current.Session.PaRuXLaunchedPlaynite &&
        !current.Session.PlayniteRunning &&
        !current.Component.Running &&
        !HasActiveGame(current.Session) &&
        current.Session.PaRuXLaunchedClosedCounter > beforeLaunchCounter.Value;

    /// <summary>
    /// When Playnite was already running and is not PaRuX-owned, clear only the
    /// Console handoff after an observed process exit. Never foreground PaRuX.
    /// </summary>
    public static bool ExternalCloseSettled(PlayniteStatusDto? current, bool observedRunning) =>
        observedRunning && current is not null &&
        !current.Session.PlayniteRunning &&
        !current.Component.Running &&
        !HasActiveGame(current.Session);

    /// <summary>Keep watching a long-running user-launched Playnite, not only PaRuX-owned processes.</summary>
    public static bool HasActiveFrontendOrGames(PlayniteStatusDto? current) =>
        current is not null &&
        (current.Session.PaRuXLaunchedPlaynite || current.Session.PlayniteRunning ||
         current.Component.Running || HasActiveGame(current.Session));

    /// <summary>
    /// A game can outlive Playnite itself. Do not steal focus while it is running;
    /// keep the old counter until its tracked process exits, then return to PaRuX.
    /// </summary>
    public static bool KeepPendingClose(long? beforeLaunchCounter, PlayniteStatusDto? current, bool forceReturn = false) =>
        beforeLaunchCounter.HasValue &&
        current is not null &&
        (current.Settings.ReturnToPaRuXOnClose || forceReturn) &&
        !current.Session.PaRuXLaunchedPlaynite &&
        HasActiveGame(current.Session) &&
        current.Session.PaRuXLaunchedClosedCounter > beforeLaunchCounter.Value;
}

public sealed class PlayniteStatusDto
{
    /// <summary>Positive support for an owner-reviewed switch; omitted/false on older Core builds.</summary>
    public bool ReviewedSwitchSupported { get; set; }
    public PlayniteComponentDto Component { get; set; } = new();
    public PlayniteSettingsDto Settings { get; set; } = new();
    public PlayniteSessionDto Session { get; set; } = new();
}

/// <summary>
/// UI admission policy for NEW Playnite Desktop/Fullscreen requests, before
/// any window activation. Gamepad, shortcut and Games Tools entry points
/// must use the same predicate. The Core independently rechecks game activity
/// when the launch request actually arrives.
/// </summary>
public static class PlayniteLauncherForegroundPolicy
{
    public static bool RequiresGamePreflight(PlayniteLauncherAction action) =>
        action is PlayniteLauncherAction.Console or PlayniteLauncherAction.Desktop;

    /// <summary>A repeated explicit Console request must not foreground PaRuX over its own current handoff.</summary>
    public static bool AlreadyHandledConsoleRequest(PlayniteLauncherAction action, bool fromRequest,
        bool handoffActive, long currentEpoch, long ownedEpoch) =>
        action == PlayniteLauncherAction.Console && fromRequest && handoffActive
        && currentEpoch != 0 && currentEpoch == ownedEpoch;

    public static bool MayOpen(PlayniteLauncherAction action, bool nativeGameActive, PlayniteStatusDto? status)
    {
        if (!RequiresGamePreflight(action)) return true; // explicit settings/setup can be opened by the owner
        return !nativeGameActive && HasKnownNoGame(status?.Session);
    }

    /// <summary>A cached idle value is not proof when the process observation failed or a game is still active.</summary>
    public static bool HasKnownNoGame(PlayniteSessionDto? session) =>
        session is { ProcessSnapshotUnavailable: false, TrackedProcessCount: 0, GameSessionActive: false,
            State: "idle" or "disabled" } && string.IsNullOrEmpty(session.GameProcessName);
}

public enum PlayniteLauncherRequestDisposition
{
    Start,
    ForwardToOpenSurface,
    QueueLatest,
    Ignore
}

/// <summary>Pure admission policy for the single launcher surface's async gate.</summary>
public static class PlayniteLauncherRequestPolicy
{
    public static PlayniteLauncherRequestDisposition Decide(bool surfaceOpen, bool opening, bool closing)
    {
        if (closing) return PlayniteLauncherRequestDisposition.QueueLatest;
        if (surfaceOpen) return PlayniteLauncherRequestDisposition.ForwardToOpenSurface;
        if (opening) return PlayniteLauncherRequestDisposition.Ignore;
        return PlayniteLauncherRequestDisposition.Start;
    }
}

public sealed class PlayniteLocateRequest { public string Path { get; set; } = string.Empty; }

public sealed class PlayniteLaunchRequest
{
    /// <summary>"desktop" | "console"; null = the saved start mode.</summary>
    public string? Mode { get; set; }
    public string? DisplayId { get; set; }
    /// <summary>True when the owner asked for Console right now (--playnite-console, "always start in Console mode", a launcher button):
    /// the "only when the TV is connected" rule is then not applied, so Console can always be started, with or without a TV.</summary>
    public bool Explicit { get; set; }
}

/// <summary>Stable monitor identity plus the connected display identifier from the same topology observation.</summary>
public sealed record PlayniteConnectedTvLaunchRequest(string? DisplayId, string? StableDisplayId);

/// <summary>Baseline observed when beginning an exact owned mode switch. Not a session key or process identifier.</summary>
public sealed record PlayniteSwitchReturnAnchor(Guid LauncherEpoch, long BeforeCloseCounter, string PreviousMode);

/// <summary>The exact owned generation observed before the owner requests a graceful mode switch.</summary>
public sealed record PlayniteReviewedSwitchRequest(string? DisplayId, PlayniteSwitchReturnAnchor? Source);

/// <summary>Close counter from the exact Core launcher admitting this owned launch, not from an earlier client status.</summary>
public sealed record PlayniteOwnedLaunchReturnAnchor(Guid LauncherEpoch, long BeforeCloseCounter);

/// <summary>New owned Fullscreen generation and the exact executable the launcher requested.
/// The Desktop still has to observe the actual process image and window owner.</summary>
public sealed record PlayniteOwnedFullscreenFocus(int Pid, DateTime StartedUtc, string ExecutablePath);

public sealed class PlayniteLaunchResultDto
{
    public bool Ok { get; set; }
    /// <summary>"started" | "already-running" | "refused"</summary>
    public string Outcome { get; set; } = "refused";
    public string? Mode { get; set; }
    public string? Message { get; set; }
    /// <summary>For accepted already-running replies, whether Core owns that process. Null means unreported.</summary>
    public bool? ExistingProcessOwnedByPaRuX { get; set; }
    /// <summary>Only for an accepted new or already-running PaRuX-owned frontend.</summary>
    public PlayniteOwnedLaunchReturnAnchor? OwnedLaunchReturnAnchor { get; set; }
    /// <summary>Optional evidence for delayed Desktop focus of a newly started owned Fullscreen process.</summary>
    public PlayniteOwnedFullscreenFocus? OwnedFullscreenFocus { get; set; }
    /// <summary>Only for a confirmed different mode started after closing the owned source.</summary>
    public PlayniteSwitchReturnAnchor? SwitchReturnAnchor { get; set; }
}

/// <summary>Official release of JosefNemec/Playnite resolved for the owner to confirm. Nothing is downloaded by resolving it.</summary>
public sealed class PlayniteInstallPlanDto
{
    public bool Available { get; set; }
    public string? Version { get; set; }
    public string? AssetName { get; set; }
    public string? DownloadUrl { get; set; }
    public long SizeBytes { get; set; }
    /// <summary>SHA-256 from the release metadata; null when the release provides none.</summary>
    public string? Sha256 { get; set; }
    public string? TargetFolder { get; set; }
    public string? Message { get; set; }
}

public sealed class PlayniteInstallRequest
{
    public bool Consent { get; set; }
    public string Version { get; set; } = string.Empty;
    /// <summary>The checksum the owner saw in the plan; the download must match it.</summary>
    public string? Sha256 { get; set; }
    /// <summary>Required only when the release provides no checksum: the owner accepts an unverified download.</summary>
    public bool AcceptUnverified { get; set; }
}

public sealed class PlayniteInstallStatusDto
{
    /// <summary>"idle" | "downloading" | "verifying" | "extracting" | "completed" | "failed" | "cancelled"</summary>
    public string Stage { get; set; } = "idle";
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public string? Error { get; set; }
    public string? Version { get; set; }
}
