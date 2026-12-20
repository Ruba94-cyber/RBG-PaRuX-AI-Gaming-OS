using System.Diagnostics;
using System.Runtime.InteropServices;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Providers;

namespace PaRuX.Server.Orchestration.Gaming.Playnite;

/// <summary>A Playnite process PaRuX itself started (the only kind PaRuX may ask to close).</summary>
internal interface IOwnedPlayniteProcess : IDisposable
{
    int Id { get; }
    DateTime StartUtc { get; }
    bool HasExited { get; }
    bool CloseMainWindow();
    bool WaitForExit(int milliseconds);
    event Action? Exited;
}

internal interface IPlayniteProcessHost
{
    IOwnedPlayniteProcess? Start(string exePath, string workingDirectory, bool minimized);
    /// <summary>Brings the window of an already running Playnite to the front. Returns false when Windows kept the focus elsewhere.</summary>
    bool Focus(int pid);
}

internal sealed class WindowsPlayniteProcessHost : IPlayniteProcessHost
{
    private sealed class Owned : IOwnedPlayniteProcess
    {
        private readonly Process _process;
        public Owned(Process process)
        {
            _process = process;
            StartUtc = process.StartTime.ToUniversalTime();
            _process.EnableRaisingEvents = true;
            _process.Exited += (_, _) => Exited?.Invoke();
        }
        public int Id => _process.Id;
        public DateTime StartUtc { get; }
        public bool HasExited { get { try { return _process.HasExited; } catch (InvalidOperationException) { return true; } } }
        public bool CloseMainWindow() { try { return _process.CloseMainWindow(); } catch (InvalidOperationException) { return false; } }
        public bool WaitForExit(int milliseconds) { try { return _process.WaitForExit(milliseconds); } catch (InvalidOperationException) { return true; } }
        public event Action? Exited;
        public void Dispose() => _process.Dispose();
    }

    public IOwnedPlayniteProcess? Start(string exePath, string workingDirectory, bool minimized)
    {
        var info = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            WindowStyle = minimized ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal
        };
        Process? started = Process.Start(info);
        return started is null ? null : new Owned(started);
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    public bool Focus(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using Process p = Process.GetProcessById(pid);
            IntPtr hwnd = p.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return false;
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9 /* SW_RESTORE */);
            SetForegroundWindow(hwnd);
            return GetForegroundWindow() == hwnd;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

/// <summary>
/// Starts Playnite Desktop or Fullscreen: validated executable, its own folder as working directory, one instance, and an optional
/// chosen display (only when that display is connected). It never edits Playnite, never starts a second copy, and closes only a
/// Playnite process it started itself, by asking the window to close (never by terminating).
/// </summary>
internal sealed class PlayniteLauncher
{
    private readonly IPlayniteProcessHost _host;
    private readonly IPlayniteEnvironment _env;
    private readonly Func<string?, bool> _displayConnected;
    private readonly Func<string, string, bool> _stableDisplayConnected;
    private readonly object _gate = new();
    private IOwnedPlayniteProcess? _owned;
    private Action? _recordOwnedExit;
    private string? _ownedMode;
    private long _closedCounter;

    public PlayniteLauncher(IPlayniteProcessHost host, IPlayniteEnvironment env, Func<string?, bool> displayConnected,
        Func<string, string, bool>? stableDisplayConnected = null)
    {
        _host = host;
        _env = env;
        _displayConnected = displayConnected;
        _stableDisplayConnected = stableDisplayConnected ?? ((_, _) => false);
    }

    public bool PaRuXLaunched { get { lock (_gate) return _owned is { HasExited: false }; } }
    public string? LaunchedMode { get { lock (_gate) return _owned is { HasExited: false } ? _ownedMode : null; } }
    public long ClosedCounter => Interlocked.Read(ref _closedCounter);
    public int? OwnedPid { get { lock (_gate) return _owned is { HasExited: false } ? _owned.Id : null; } }
    public Guid ObservationEpoch { get; } = Guid.NewGuid();
    public (int Pid, DateTime StartUtc)? OwnedIdentity { get { lock (_gate) return _owned is { HasExited: false } o ? (o.Id, o.StartUtc) : null; } }
    public string? LastExePath { get; private set; }

    /// <summary>Decides the mode to start: an explicit request wins; the owner's "only when the TV is connected" rule uses ConsoleStartupPolicy.</summary>
    internal (string Mode, bool Minimized, string? Note) ResolveMode(PlayniteSettingsDto settings, string? requestedMode, string? requestedDisplay, bool explicitRequest = false)
    {
        string mode = PlayniteModes.IsValid(requestedMode) ? requestedMode! : settings.StartMode;
        if (mode != PlayniteModes.Console) return (PlayniteModes.Desktop, false, null);
        string? display = string.IsNullOrWhiteSpace(requestedDisplay) ? settings.TargetDisplayId : requestedDisplay;
        // An explicit request (the owner asked for Console now) never depends on a TV being connected.
        if (explicitRequest || !settings.ConsoleOnlyWhenTargetConnected) return (PlayniteModes.Console, false, null);
        ConsoleStartupDecision decision = ConsoleStartupPolicy.Decide(true, display, _displayConnected(display), settings.FallbackWithoutDisplay);
        return decision switch
        {
            ConsoleStartupDecision.EnterConsole => (PlayniteModes.Console, false, null),
            ConsoleStartupDecision.Minimize => (PlayniteModes.Desktop, true, "The chosen display is not connected: Playnite Desktop was started minimized."),
            _ => (PlayniteModes.Desktop, false, "The chosen display is not connected: Playnite Desktop was started instead of Fullscreen.")
        };
    }

    public PlayniteLaunchResultDto Launch(PlayniteComponentDto component, PlayniteSettingsDto settings, string? requestedMode, string? requestedDisplay, bool explicitRequest = false) =>
        LaunchCore(component, settings, requestedMode, requestedDisplay, explicitRequest, requireConnectedDisplay: false, stableDisplayId: null, canDispatch: null);

    /// <summary>Automatic connection intent: never focus, switch or start Desktop when the exact target is absent.</summary>
    internal PlayniteLaunchResultDto LaunchForConnectedTv(PlayniteComponentDto component, PlayniteSettingsDto settings,
        string? displayId, string? stableDisplayId, Func<bool>? canDispatch = null) =>
        LaunchCore(component, settings, PlayniteModes.Console, displayId, explicitRequest: false, requireConnectedDisplay: true,
            stableDisplayId, canDispatch);

    internal PlayniteLaunchResultDto LaunchForConnectedTv(PlayniteComponentDto component, PlayniteSettingsStore settings,
        string? displayId, string? stableDisplayId, Func<bool> canDispatch) =>
        LaunchForConnectedTv(component, settings.Get(), displayId, stableDisplayId, () =>
        {
            // A persisted opt-out/Skip while the process or display probes were
            // running supersedes the settings captured at request admission.
            PlayniteSettingsDto current = settings.Get();
            // Check the live request and Gaming gates after acquiring the latest settings.
            return current.ConsoleStartsPlaynite && !current.Skipped && canDispatch();
        });

    internal PlayniteLaunchResultDto LaunchAtStartup(Func<PlayniteComponentDto> inspect,
        PlayniteSettingsStore settings, string? displayId, Func<bool> canDispatch)
    {
        var (generation, saved) = settings.ReadStartupChoice();
        if (!saved.LaunchAtStartup || saved.Skipped)
            return Refused("Playnite startup is no longer enabled; nothing was changed.");
        return LaunchCore(inspect(), saved, requestedMode: null, displayId, explicitRequest: false,
            requireConnectedDisplay: false, stableDisplayId: null, canDispatch: null,
            startup: new StartupDispatch(settings, generation, canDispatch));
    }

    private sealed record StartupDispatch(PlayniteSettingsStore Settings, long Generation, Func<bool> CanDispatch)
    {
        internal bool TryRun<T>(Func<T> action, out T result)
        {
            // Game state/cancellation can retire an admitted request while startup probes run.
            bool saved = Settings.TryRunStartupAction(Generation,
                () => CanDispatch() ? (true, action()) : (false, default(T)!), out (bool ran, T value) receipt);
            result = receipt.value;
            return saved && receipt.ran;
        }
    }

    private PlayniteLaunchResultDto LaunchCore(PlayniteComponentDto component, PlayniteSettingsDto settings,
        string? requestedMode, string? requestedDisplay, bool explicitRequest, bool requireConnectedDisplay,
        string? stableDisplayId, Func<bool>? canDispatch, IOwnedPlayniteProcess? switchSource = null, StartupDispatch? startup = null)
    {
        bool reviewedSuccessor = switchSource is not null && canDispatch is not null;
        if (settings.Skipped) return Refused("Playnite is skipped. Choose it again in Settings before starting it.");
        if (requireConnectedDisplay && !settings.ConsoleStartsPlaynite)
            return Refused("Automatic Console startup is disabled; nothing was changed.");
        if (!component.Detected || component.Folder is null) return Refused("Playnite was not found. Locate it or install it first.");
        if (reviewedSuccessor && !CanUseReviewedSwitchTarget(settings, requestedMode!, requestedDisplay))
            return ReviewedSwitchTargetUnavailable(afterClose: true);
        (string mode, bool minimized, string? note) = reviewedSuccessor
            ? (requestedMode!, false, null)
            : requireConnectedDisplay ? (PlayniteModes.Console, false, null)
            : ResolveMode(settings, requestedMode, requestedDisplay, explicitRequest);
        string? exe = mode == PlayniteModes.Console ? component.FullscreenExe : component.DesktopExe;
        if (exe is null) return Refused(mode == PlayniteModes.Console
            ? "This Playnite folder has no Fullscreen executable." : "This Playnite folder has no Desktop executable.");
        if (!CustomExecutableInputProvider.IsSafeHelperPath(exe)) return Refused("The Playnite executable is missing, linked or unsafe to start.");

        lock (_gate)
        {
            // The graceful close wait must not authorize actions on a different owned session.
            if (switchSource is not null && (!ReferenceEquals(_owned, switchSource) || !switchSource.HasExited))
                return Refused("The original Playnite session is no longer available for this switch; nothing else was changed.");

            if (reviewedSuccessor && canDispatch?.Invoke() != true)
                return ReviewedSwitchInterrupted();

            // A just-started process may not yet be visible in a Windows process snapshot.
            // The exact process PaRuX owns is stronger evidence than discovery, and must
            // prevent another launch even if a user has since changed the located folder.
            long beforeOwnedFocus = ClosedCounter;
            if (_owned is { HasExited: false } owned)
            {
                if (requireConnectedDisplay) return Refused("Playnite is already running; nothing was changed.");
                bool sameMode = string.Equals(_ownedMode, mode, StringComparison.Ordinal);
                bool focused = false;
                if (sameMode && !TryDispatchStartup(() => _host.Focus(owned.Id), out focused))
                    return Refused("Playnite startup is no longer available; nothing was changed.");
                return new PlayniteLaunchResultDto
                {
                    Ok = sameMode,
                    Outcome = "already-running",
                    Mode = _ownedMode,
                    ExistingProcessOwnedByPaRuX = sameMode ? true : null,
                    OwnedLaunchReturnAnchor = sameMode ? new(ObservationEpoch, beforeOwnedFocus) : null,
                    Message = sameMode
                        ? (focused ? "Playnite is already running; it was brought to the front."
                                   : "Playnite is already running; Windows kept the focus elsewhere.")
                        : "Playnite is already running in the other mode. Use Switch mode or close it first."
                };
            }

            // For Playnite not launched by PaRuX, use the read-only OS process snapshot.
            // A reviewed switch cannot borrow the focus/start behavior of a
            // separately launched Playnite, even in the exact target folder.
            PlayniteRunningProcess? running = reviewedSuccessor ? null : _env.RunningPlaynite()
                .FirstOrDefault(r => PlayniteLocator.IsInFolder(r.ExePath, component.Folder));
            if (running is not null)
            {
                if (requireConnectedDisplay) return Refused("Playnite is already running; nothing was changed.");
                bool sameMode = string.Equals(Path.GetFileName(running.ExePath), Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase);
                bool focused = false;
                if (sameMode && !TryDispatchStartup(() => _host.Focus(running.Pid), out focused))
                    return Refused("Playnite startup is no longer available; nothing was changed.");
                return new PlayniteLaunchResultDto
                {
                    Ok = sameMode,
                    Outcome = "already-running",
                    Mode = sameMode ? mode : (mode == PlayniteModes.Console ? PlayniteModes.Desktop : PlayniteModes.Console),
                    ExistingProcessOwnedByPaRuX = sameMode ? false : null,
                    Message = sameMode
                        ? (focused ? "Playnite is already running; it was brought to the front." : "Playnite is already running; Windows kept the focus elsewhere.")
                        : "Playnite is already running in the other mode. Use Switch mode (works when PaRuX started it) or close it first."
                };
            }
            try
            {
                if (requireConnectedDisplay)
                {
                    if (!ConsoleDisplaySelectionPolicy.ValidDisplayId(requestedDisplay) || !IsStrongDisplayId(stableDisplayId))
                        return Refused("The selected TV is not connected; no Playnite process was started.");
                    if (!_env.CanProvePlayniteIsAbsent())
                        return Refused("No safe new Playnite session could be started; nothing was changed.");
                    // The process inventory may run long enough for a display change.
                    // Check the exact connected target after that inventory, not before.
                    if (!_stableDisplayConnected(requestedDisplay!, stableDisplayId!))
                        return Refused("The selected TV is not connected; no Playnite process was started.");
                    if (canDispatch?.Invoke() == false)
                        return Refused("The automatic start is no longer available; nothing was changed.");
                }
                // HasExited can become visible before its event callback runs.
                // Account for that exact retired process before anchoring a new
                // launch, so a delayed predecessor signal cannot prove this close.
                if (_owned is { HasExited: true }) _recordOwnedExit?.Invoke();
                if (reviewedSuccessor)
                {
                    if (!CanProveNoCompetingPlaynite()) return ReviewedSwitchInterrupted();
                    if (!CanUseReviewedSwitchTarget(settings, requestedMode!, requestedDisplay))
                        return ReviewedSwitchTargetUnavailable(afterClose: true);
                    if (canDispatch?.Invoke() != true) return ReviewedSwitchInterrupted();
                }
                long beforeStart = ClosedCounter;
                if (!TryDispatchStartup(() => _host.Start(exe, component.Folder, minimized), out IOwnedPlayniteProcess? started))
                    return Refused("Playnite startup is no longer available; nothing was changed.");
                if (started is null) return Refused("Windows did not start Playnite.");
                _owned?.Dispose();
                _owned = started;
                _ownedMode = mode;
                LastExePath = exe;
                // An exit that races event subscription and the initial HasExited
                // check must advance the return-watch counter exactly once.
                var exitGate = new object();
                bool exitRecorded = false;
                void RecordExit()
                {
                    // A successor's synchronous reconciliation must not
                    // observe a claimed exit before its counter is published.
                    // Never acquire the launcher gate from the process event.
                    lock (exitGate)
                    {
                        if (exitRecorded) return;
                        Interlocked.Increment(ref _closedCounter);
                        exitRecorded = true;
                    }
                }
                _recordOwnedExit = RecordExit;
                started.Exited += RecordExit;
                if (started.HasExited) RecordExit();
                return new PlayniteLaunchResultDto
                {
                    Ok = true, Outcome = "started", Mode = mode, Message = note,
                    OwnedLaunchReturnAnchor = new(ObservationEpoch, beforeStart),
                    OwnedFullscreenFocus = mode == PlayniteModes.Console && !requireConnectedDisplay
                        ? TryObserveFullscreenFocus(started, exe) : null
                };
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return Refused("Playnite could not be started: " + ex.GetType().Name);
            }
        }

        bool TryDispatchStartup<T>(Func<T> effect, out T result)
        {
            if (startup is not null) return startup.TryRun(effect, out result);
            result = effect();
            return true;
        }
    }

    private static PlayniteOwnedFullscreenFocus? TryObserveFullscreenFocus(IOwnedPlayniteProcess owned, string executable)
    {
        try
        {
            if (owned.HasExited) return null;
            int pid = owned.Id;
            DateTime generation = owned.StartUtc;
            return !owned.HasExited && pid > 0 && generation.Kind == DateTimeKind.Utc && generation != DateTime.MinValue
                ? new(pid, generation, executable) : null;
        }
        catch (Exception)
        {
            // The process was already started and its return anchor recorded.
            // Optional focus metadata must not turn that success into a refusal.
            return null;
        }
    }

    internal static bool IsStrongDisplayId(string? id) => PlayniteTvConnectionGate.IsStrongDisplayId(id);

    internal static bool MatchesConnectedTv(GamingDisplaySnapshotDto? snapshot, string displayId, string stableDisplayId) =>
        PlayniteTvConnectionGate.Matches(snapshot, new(displayId, stableDisplayId));

    private IOwnedPlayniteProcess? _reviewedSwitchInProgress;

    /// <summary>Console &lt;-&gt; Desktop. Only possible for a Playnite that PaRuX started and only while no game is running.</summary>
    public PlayniteLaunchResultDto Switch(PlayniteComponentDto component, PlayniteSettingsDto settings, bool gameRunning,
        string? displayId, Func<bool>? stillKnownIdle = null, PlayniteSwitchReturnAnchor? reviewedSource = null,
        Func<bool>? reviewedDispatchAllowed = null)
    {
        string? current;
        IOwnedPlayniteProcess? owned;
        lock (_gate)
        {
            if (_reviewedSwitchInProgress is not null || !MatchesReviewedSource())
                return Refused("The reviewed Playnite session has changed or is already switching; nothing was closed.");
            owned = _owned is { HasExited: false } ? _owned : null;
            current = owned is null ? null : _ownedMode;
        }
        if (owned is null)
            return Refused("Playnite was not started by PaRuX, so PaRuX will not close it. Close it yourself, then start the other mode here.");
        if (gameRunning) return Refused("A game is running. Close the game first.");
        string target = current == PlayniteModes.Console ? PlayniteModes.Desktop : PlayniteModes.Console;

        // Preflight before touching the currently running Playnite. A missing TV, skipped
        // component or unavailable target executable must never close a working session.
        if (settings.Skipped) return Refused("Playnite is skipped. Choose it again in Settings before switching modes.");
        if (!component.Detected || string.IsNullOrWhiteSpace(component.Folder))
            return Refused("Playnite was not found. Locate it before switching modes.");
        var (resolvedMode, _, _) = ResolveMode(settings, target, displayId);
        if (resolvedMode != target)
            return Refused("The chosen display is not connected. Playnite was left running in its current mode.");
        string? targetExe = target == PlayniteModes.Console ? component.FullscreenExe : component.DesktopExe;
        if (targetExe is null || !CustomExecutableInputProvider.IsSafeHelperPath(targetExe))
            return Refused("The other Playnite executable is missing or unsafe. The current session was left open.");

        // Reconfirm the current process observation after display/executable
        // preflight. This does not start a second OS process enumeration.
        if (stillKnownIdle?.Invoke() == false)
            return Refused("Game activity is not confirmed idle. Playnite was left running in its current mode.");
        long beforeCloseCounter;
        bool claimed = false;
        try
        {
            lock (_gate)
            {
                if (reviewedSource is not null && !CanUseReviewedSwitchTarget(settings, target, displayId))
                    return ReviewedSwitchTargetUnavailable(afterClose: false);
                if (!ReferenceEquals(_owned, owned) || owned.HasExited)
                    return Refused("The original Playnite session is no longer available for this switch; nothing was changed.");
                if (_reviewedSwitchInProgress is not null || !MatchesReviewedSource() ||
                    (reviewedSource is not null && reviewedDispatchAllowed?.Invoke() != true))
                    return Refused("The reviewed Playnite session is no longer available; nothing was closed.");
                beforeCloseCounter = ClosedCounter;
                if (reviewedSource is not null)
                {
                    _reviewedSwitchInProgress = owned;
                    claimed = true;
                }
                owned.CloseMainWindow();
            }
            if (!owned.WaitForExit(10_000))
                return Refused("Playnite did not close in time (it may be asking to save). PaRuX never force-closes it; close it yourself.");
            PlayniteLaunchResultDto result = LaunchCore(component, settings, target, displayId, explicitRequest: false,
                requireConnectedDisplay: false, stableDisplayId: null, canDispatch: reviewedDispatchAllowed, switchSource: owned);
            if (current is PlayniteModes.Console or PlayniteModes.Desktop &&
                result is { Ok: true, Outcome: "started" } && result.Mode == target)
                result.SwitchReturnAnchor = new(ObservationEpoch, beforeCloseCounter, current);
            return result;
        }
        finally
        {
            if (claimed)
                lock (_gate)
                    if (ReferenceEquals(_reviewedSwitchInProgress, owned)) _reviewedSwitchInProgress = null;
        }

        // Called only under the launcher gate. Every accepted successor retires
        // its predecessor's close count, including an exit callback still in flight.
        bool MatchesReviewedSource() => reviewedSource is null ||
            reviewedSource.LauncherEpoch == ObservationEpoch && reviewedSource.BeforeCloseCounter == ClosedCounter &&
            reviewedSource.PreviousMode == _ownedMode;
    }

    private bool CanProveNoCompetingPlaynite()
    {
        // The no-Playnite observation also sees unreadable or other-folder
        // instances in production. It is a point-in-time precondition, not a lease.
        try { return _env.CanProvePlayniteIsAbsent(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or IOException or UnauthorizedAccessException or NotSupportedException)
        { return false; }
    }

    private bool CanUseReviewedSwitchTarget(PlayniteSettingsDto settings, string requested, string? displayId)
    {
        try { return ResolveMode(settings, requested, displayId).Mode == requested; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or IOException or UnauthorizedAccessException or NotSupportedException)
        { return false; }
    }

    private static PlayniteLaunchResultDto ReviewedSwitchTargetUnavailable(bool afterClose) =>
        Refused(afterClose
            ? "The chosen display is no longer available after the previous session closed; no successor was started."
            : "The chosen display is no longer available; Playnite was left running in its current mode.");

    private static PlayniteLaunchResultDto ReviewedSwitchInterrupted() =>
        Refused("The reviewed switch was interrupted after the previous session closed; no successor was started or focused.");

    private static PlayniteLaunchResultDto Refused(string message) => new() { Ok = false, Outcome = "refused", Message = message };
}
