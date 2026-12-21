using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Playnite;

internal enum PlayniteRestoreOutcome { Restored, Failed, Deferred }

/// <summary>What the Playnite session signal may ask of the AI side. Implemented over <see cref="WorkloadOrchestrator"/>.</summary>
internal interface IPlayniteYieldTarget
{
    string CurrentState { get; }
    long? ActiveSessionVersion { get; }
    Task<long?> EnterAsync(CancellationToken ct);
    Task<PlayniteRestoreOutcome> ExitAsync(long version, Func<bool> confirmIdle, CancellationToken ct);
    bool HasDeferredRestore(long version);
    void RegisterOwnedGame(int pid, DateTime startUtc, string imagePath, long version);
    void ClearOwnedGame(long version);
}

internal sealed class OrchestratorYieldTarget : IPlayniteYieldTarget
{
    private readonly WorkloadOrchestrator _orchestrator;
    public OrchestratorYieldTarget(WorkloadOrchestrator orchestrator) => _orchestrator = orchestrator;
    public string CurrentState => _orchestrator.CurrentState;
    public long? ActiveSessionVersion => _orchestrator.ActivePlayniteGameSessionVersion;
    public Task<long?> EnterAsync(CancellationToken ct) => _orchestrator.EnterPlayniteGameSessionAsync(ct);
    public Task<PlayniteRestoreOutcome> ExitAsync(long version, Func<bool> confirmIdle, CancellationToken ct) =>
        _orchestrator.ExitPlayniteGameSessionWithFreshIdleAsync(version, confirmIdle, ct);
    public bool HasDeferredRestore(long version) => _orchestrator.HasDeferredPlayniteRestore(version);
    public void RegisterOwnedGame(int pid, DateTime startUtc, string imagePath, long version) =>
        _orchestrator.RegisterOwnedGameProcess(new WorkloadOrchestrator.OwnedGameProcess(pid, startUtc, imagePath, version));
    public void ClearOwnedGame(long version) => _orchestrator.ClearOwnedGameProcess(version);
}

/// <summary>
/// Watches the Playnite process tree and turns the game-session signal into the existing Gaming hard-off: stop PaRuX-owned inference
/// (VRAM release is verified inside the orchestrator), pause downloads/indexing, and on exit restore AI availability without reloading
/// models. It starts and stops nothing but its own orchestrator transition, so it can never terminate or suspend a process PaRuX does not own.
/// Entry and exit are bounded (3 attempts with back-off), cancellable, and a failure is reported as a failure, never as success.
/// </summary>
internal sealed class PlayniteSessionService : BackgroundService
{
    internal const int MaxAttempts = 3;
    internal static readonly TimeSpan[] Backoff = { TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) };
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan DetectCache = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RestoreObservationBudget = TimeSpan.FromSeconds(2);

    private readonly PlayniteSettingsStore _settings;
    private readonly PlayniteLocator _locator;
    private readonly PlayniteLauncher _launcher;
    private readonly IProcessSnapshotSource _source;
    private readonly IPlayniteYieldTarget _target;
    private readonly PlayniteGameSessionTracker _tracker;
    private readonly Func<DateTime> _clock;
    private readonly Func<TimeSpan> _elapsedClock;
    private readonly ILogger<PlayniteSessionService>? _logger;
    private readonly IPlaynitePadSessionTarget? _padTarget;
    private sealed record PadBinding(ManualGamePadSessionReceipt Receipt, TrackedProcess Process, long WorkloadVersion);
    private PadBinding? _pad;
    private const int MaxPadCandidatesPerVersion = 16;
    private long? _padAttemptVersion;
    private readonly HashSet<(int Pid, DateTime StartUtc)> _padAttempts = new();
    private static readonly TimeSpan MaxPadRetryWindow = TimeSpan.FromSeconds(12);
    private PadRetry? _padRetry;
    private sealed record PadRetry(long Version, TrackedProcess Process, TimeSpan Opened, TimeSpan Since, int RetriesUsed);
    private readonly object _gate = new();

    private PlayniteComponentDto? _component;
    private TimeSpan _componentAt;
    private string _state = "idle";
    private long? _drivenVersion;
    private bool _pendingYield;
    private int _attempts;
    private TimeSpan _nextAttempt;
    private int _exitAttempts;
    private bool _pendingExit;
    private TimeSpan _nextExitAttempt;
    private string? _lastError;
    private DateTime? _sessionStartedUtc, _lastEndedUtc;
    private volatile PlayniteTrackerResult? _last;
    private TimeSpan _boostUntil;
    private bool _lastTickFailed;
    private bool _snapshotUnavailable;
    private long _processObservationSequence;

    /// <summary>How long the watcher waits before its next snapshot (see <see cref="PlayniteWatchCadence"/>).</summary>
    internal TimeSpan NextDelay => ComputeNextDelay();

    /// <summary>Asks for the fast tick for <see cref="PlayniteWatchCadence.BoostWindow"/>: PaRuX is launching Playnite, or the UI is
    /// actively watching the session. Never slows anything down; the idle tick resumes by itself afterwards.</summary>
    internal void Boost()
    {
        lock (_gate) _boostUntil = _elapsedClock() + PlayniteWatchCadence.BoostWindow;
    }

    public PlayniteSessionService(PlayniteSettingsStore settings, PlayniteLocator locator, PlayniteLauncher launcher,
        IProcessSnapshotSource source, IPlayniteYieldTarget target, PlayniteGameSessionTracker? tracker = null,
        Func<DateTime>? clock = null, ILogger<PlayniteSessionService>? logger = null, IPlaynitePadSessionTarget? padTarget = null,
        Func<TimeSpan>? elapsedClock = null)
    {
        _settings = settings;
        _locator = locator;
        _launcher = launcher;
        _source = source;
        _target = target;
        _tracker = tracker ?? new PlayniteGameSessionTracker(Environment.ProcessId);
        _clock = clock ?? (() => DateTime.UtcNow);
        // Keep process identities and displayed dates in UTC, but do not let an
        // NTP/manual clock jump decide entry, restore, or retry timing.
        var monotonic = System.Diagnostics.Stopwatch.StartNew();
        _elapsedClock = elapsedClock ?? (() => monotonic.Elapsed);
        _logger = logger;
        _padTarget = padTarget;
    }

    public PlayniteComponentDto Component(bool refresh = false)
    {
        PlayniteSettingsDto s = _settings.Get();
        lock (_gate)
        {
            if (refresh || _component is null || _elapsedClock() - _componentAt > DetectCache)
            {
                _component = _locator.Detect(_settings.LocatedFolder);
                _componentAt = _elapsedClock();
            }
            _component.Skipped = s.Skipped;
            if (s.Skipped) _component.Actions = new[] { "unskip" };
            return _component;
        }
    }

    public PlayniteSessionDto GetSession()
    {
        lock (_gate)
        {
            return new PlayniteSessionDto
            {
                State = _state,
                PlayniteRunning = _last?.PlayniteAlive ?? false,
                PaRuXLaunchedPlaynite = _launcher.PaRuXLaunched,
                LaunchedMode = _launcher.LaunchedMode,
                TrackedProcessCount = _last?.Game.Count ?? 0,
                GameSessionActive = _last?.GameActive ?? false,
                GameProcessName = _last?.Primary?.Name,
                SessionStartedUtc = _sessionStartedUtc,
                LastEndedUtc = _lastEndedUtc,
                ProcessSnapshotUnavailable = _last is null || _snapshotUnavailable || _lastTickFailed,
                ProcessObservationSequence = _processObservationSequence,
                LastError = _snapshotUnavailable ? "The Playnite process snapshot is temporarily unavailable." : _lastError,
                YieldAttempts = _attempts,
                PaRuXLaunchedClosedCounter = _launcher.ClosedCounter,
                LauncherEpoch = _launcher.ObservationEpoch
            };
        }
    }

    internal ManualGamePadSessionReceipt? GetControllerSession()
    {
        long? authorizedVersion = _target.ActiveSessionVersion;
        PadBinding? binding;
        lock (_gate)
            binding = !_snapshotUnavailable && !_lastTickFailed && _pad is { } current &&
                authorizedVersion == current.WorkloadVersion && _drivenVersion == authorizedVersion &&
                _last?.ControllerCandidate is { } candidate && SameControllerCandidate(candidate, current.Process)
                ? current : null;
        // A game can exit, reuse its PID or lose its window between watcher
        // samples. Re-observe the single candidate before publishing a receipt
        // that could apply a profile. Missing evidence is not a confirmed exit.
        // Do not probe a process or enter the launcher lock under _gate.
        if (binding is null || binding.Process.Path is not { Length: > 0 } path ||
            !ConfirmControllerCandidate(binding.Process, path, binding.WorkloadVersion))
            return null;
        lock (_gate)
            return ReferenceEquals(_pad, binding) && !_snapshotUnavailable && !_lastTickFailed &&
                _drivenVersion == authorizedVersion && _last?.ControllerCandidate is { } latest &&
                SameControllerCandidate(latest, binding.Process) ? binding.Receipt : null;
    }

    /// <summary>True while a detected game is running, independently of automatic AI yield.</summary>
    public bool GameRunning { get { lock (_gate) return _last?.GameActive ?? false; } }

    // The automatic launch path already holds the launcher gate. Session readers
    // use the opposite lock order, so only read the published snapshot here.
    internal bool GameRunningAtDispatch => _last?.GameActive == true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TickAsync(stoppingToken).ConfigureAwait(false); lock (_gate) _lastTickFailed = false; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // The watcher must survive any single failure; it reports it instead of dying silently.
                lock (_gate) { _lastError = "The Playnite watcher failed once: " + ex.GetType().Name; _lastTickFailed = true; _padRetry = null; }
                _logger?.LogWarning("Playnite watcher tick failed: {Type}", ex.GetType().Name);
            }
            try { await Task.Delay(ComputeNextDelay(), stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private TimeSpan ComputeNextDelay()
    {
        PlayniteSettingsDto settings = _settings.Get();
        lock (_gate)
        {
            bool driving = _drivenVersion.HasValue || _pendingYield || _pendingExit || _pad is not null;
            var signals = new PlayniteWatchSignals(
                IntegrationEnabled: !settings.Skipped,
                PlayniteAlive: _last?.PlayniteAlive ?? false,
                GameCandidateOrActive: (_last?.GameActive ?? false) || (_last?.Game.Count ?? 0) > 0,
                Driving: driving,
                PaRuXLaunchedPlaynite: _launcher.PaRuXLaunched,
                BoostActive: _elapsedClock() < _boostUntil,
                LastTickFailed: _lastTickFailed || _snapshotUnavailable);
            return PlayniteWatchCadence.Next(signals);
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        PlayniteSettingsDto settings = _settings.Get();
        bool allowYield = !settings.Skipped && settings.AiYieldEnabled;
        bool driving;
        lock (_gate)
        {
            if (!allowYield)
            {
                // Yield is an optional action, not the process observer.
                // Drop only queued entry attempts; existing exact restore
                // obligations must still be driven when the game really ends.
                _pendingYield = false;
                _padRetry = null;
                if (_drivenVersion is null && !_pendingExit) _state = "disabled";
            }
            else if (_state == "disabled") _state = "idle";
            driving = _drivenVersion.HasValue || _pendingYield || _pendingExit || _pad is not null;
        }

        if (settings.Skipped && !driving)
        {
            _tracker.Reset();
            lock (_gate) { _last = null; _state = "disabled"; _snapshotUnavailable = false; }
            return;
        }

        DateTime now = _clock();
        TimeSpan elapsed = _elapsedClock();
        PlayniteComponentDto component = Component();
        PlayniteTrackerResult result;
        bool nothingTracked;
        lock (_gate) nothingTracked = !driving && !(_last?.GameActive ?? false) && (_last?.Game.Count ?? 0) == 0 && !_tracker.GameActive;
        if (nothingTracked && !_source.AnyProcessNamed(PlayniteGameSessionTracker.PlayniteNames))
        {
            // No Playnite process exists and nothing is tracked, so a full sample could only return "nothing": skip the process table.
            // Reset any pending debounce before the next complete observation.
            _tracker.Reset();
            result = new PlayniteTrackerResult(PlayniteTrackerEvent.None, false, false, Array.Empty<TrackedProcess>(), null);
        }
        else
        {
            DateTime captureStartedUtc = _clock();
            IReadOnlyList<ProcEntry>? table = _source.Capture();
            if (table is null || _clock() < captureStartedUtc)
            {
                _tracker.InterruptObservation();
                lock (_gate) { _snapshotUnavailable = true; _padRetry = null; }
                return;
            }
            result = _tracker.Sample(table, now, elapsed, _source.Identify, component.Folder, _launcher.OwnedIdentity, captureStartedUtc);
        }
        lock (_gate)
        {
            _last = result;
            _snapshotUnavailable = false;
            _processObservationSequence++;
        }

        switch (result.Event)
        {
            case PlayniteTrackerEvent.Start:
                OnGameStarted(now, elapsed, allowYield);
                break;
            case PlayniteTrackerEvent.End:
                OnGameEnded(now, elapsed, allowYield);
                break;
        }

        await DriveAsync(result, elapsed, component.Folder, ct).ConfigureAwait(false);
        if (!ct.IsCancellationRequested) ObserveControllerSession(result, allowYield);
        else lock (_gate) _padRetry = null;
    }

    private static bool SameProcess(TrackedProcess left, TrackedProcess right) =>
        left.Pid == right.Pid && left.StartUtc == right.StartUtc && left.OwnedRoot == right.OwnedRoot;

    private static bool SameExecutablePath(string? left, string? right) =>
        left is { Length: > 0 } &&
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // Contradictory image-path evidence hides the receipt without inventing an exit.
    private static bool SameControllerCandidate(TrackedProcess left, TrackedProcess right) =>
        SameProcess(left, right) && SameExecutablePath(left.Path, right.Path) &&
        SameExecutablePath(left.ObservedControllerRootPath, right.ObservedControllerRootPath);

    private void ObserveControllerSession(PlayniteTrackerResult result, bool allowYield)
    {
        if (_padTarget is null) return;
        PadBinding? ended = null;
        long? held;
        lock (_gate)
        {
            // The tracker deliberately keeps an unreadable live process in Game. Only
            // a complete snapshot that loses our exact generation can prove an exit.
            if (_pad is { } current && !result.Game.Any(process => SameProcess(process, current.Process)))
            {
                ended = current;
                _pad = null;
            }
            held = _pad is null && !_pendingExit && allowYield ? _drivenVersion : null;
        }
        if (ended is not null) _padTarget.Finish(ended.Receipt.Identity, confirmed: true);
        if (held is not { } version || _target.ActiveSessionVersion != version ||
            result.ControllerCandidate is not { OwnedRoot: not null, Path: { Length: > 0 } path } candidate)
        {
            lock (_gate) _padRetry = null;
            return;
        }

        lock (_gate)
        {
            // Preserve the original idle cost for a consumed attempt. Only a
            // pending transient miss needs fresh ownership probes on each tick.
            if (_padAttemptVersion == version && _padRetry is null &&
                (_padAttempts.Count >= MaxPadCandidatesPerVersion ||
                 _padAttempts.Contains((candidate.Pid, candidate.StartUtc)))) return;
        }
        if (!ConfirmControllerCandidate(candidate, path, version))
        {
            lock (_gate) _padRetry = null;
            return;
        }

        int retriesUsed = 0;
        TimeSpan attemptStarted = _elapsedClock();
        TimeSpan retryOpened = attemptStarted;
        lock (_gate)
        {
            if (_padAttemptVersion != version)
            {
                _padAttemptVersion = version;
                _padAttempts.Clear();
                _padRetry = null;
            }
            if (_padRetry is { } pending)
            {
                if (pending.Version != version || !SameControllerCandidate(pending.Process, candidate) ||
                    attemptStarted < pending.Since || attemptStarted - pending.Opened > MaxPadRetryWindow)
                    _padRetry = null;
                else
                {
                    TimeSpan delay = TimeSpan.FromSeconds(pending.RetriesUsed == 0 ? 2 : 5);
                    if (attemptStarted - pending.Since < delay) return;
                    retriesUsed = pending.RetriesUsed + 1;
                    retryOpened = pending.Opened;
                    _padRetry = null; // Consume admission before I/O; never replay an uncertain result.
                }
            }
            if (retriesUsed == 0 && (_padAttempts.Count >= MaxPadCandidatesPerVersion ||
                !_padAttempts.Add((candidate.Pid, candidate.StartUtc)))) return;
        }

        PlaynitePadRegistration registration = _padTarget.Register(version, path);
        ManualGamePadSessionReceipt? receipt = registration.Receipt;
        if (receipt is null && registration.TransientLibraryRead && retriesUsed < 2 &&
            ConfirmControllerCandidate(candidate, path, version))
        {
            TimeSpan completed = _elapsedClock();
            if (completed >= attemptStarted && completed - retryOpened <= MaxPadRetryWindow)
                lock (_gate) _padRetry = new(version, candidate, retryOpened, completed, retriesUsed);
        }
        if (receipt is not null)
        {
            // Resolving the saved game and creating the ledger entry can cross
            // a process, ownership or policy change. A new receipt is not evidence
            // that the candidate still has authority to change forwarded input.
            if (!ConfirmControllerCandidate(candidate, path, version))
                _padTarget.Finish(receipt.Identity, confirmed: false);
            else lock (_gate) { _pad = new PadBinding(receipt, candidate, version); }
        }
    }

    private bool ConfirmControllerCandidate(TrackedProcess candidate, string path, long version)
    {
        try
        {
            if (candidate.OwnedRoot is not { } root || _launcher.OwnedIdentity != root) return false;
            ProcDetail? fresh = _source.Identify(candidate.Pid);
            if (fresh is not { HasWindow: true } || fresh.StartUtc != candidate.StartUtc ||
                !SameExecutablePath(path, fresh.Path)) return false;

            // The owned launch handle establishes the generation we started, but not
            // that the selected installation's executable is still observable now.
            ProcDetail? freshRoot = _source.Identify(root.Pid);
            return freshRoot is not null && freshRoot.StartUtc == root.StartUtc &&
                SameExecutablePath(candidate.ObservedControllerRootPath, freshRoot.Path) &&
                _launcher.OwnedIdentity == root && _target.ActiveSessionVersion == version &&
                _settings.Get() is { AiYieldEnabled: true, Skipped: false };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        { return false; }
    }

    private void OnGameStarted(DateTime now, TimeSpan elapsed, bool allowYield)
    {
        lock (_gate)
        {
            _sessionStartedUtc = now;
            _lastError = null;
            _attempts = 0;
            _exitAttempts = 0;
            bool wasRestoring = _pendingExit;
            if (wasRestoring && _drivenVersion is { } deferred && _target.HasDeferredRestore(deferred))
            {
                // Keep the old pending restore only. A successor neither
                // becomes owned nor acquires controller/pause authority.
                _pendingYield = false;
                _state = "restore-deferred";
                return;
            }
            _pendingExit = false;
            if (wasRestoring && _drivenVersion is { } held && _target.ActiveSessionVersion == held)
            {
                // A new game began during a restore retry. AI is still off
                // under our exact version, so keep its restore obligation but
                // forget the old game process. This grants no control of the
                // new game's process.
                _target.ClearOwnedGame(held);
                _pendingYield = false;
                _state = "yielded";
                return;
            }
            if (!allowYield)
            {
                _drivenVersion = null;
                _pendingYield = false;
                _state = "disabled";
                return;
            }
            if (_target.CurrentState != "AiReady")
            {
                // Gaming is already on (another session, or a hard-off still held): AI is already off, there is nothing to drive.
                _state = "yielded";
                _drivenVersion = null;
                _pendingYield = false;
                return;
            }
            _state = "game-detected";
            _pendingYield = true;
            _nextAttempt = elapsed;
        }
    }

    private void OnGameEnded(DateTime now, TimeSpan elapsed, bool allowYield)
    {
        lock (_gate)
        {
            _lastEndedUtc = now;
            _pendingYield = false;
            if (_drivenVersion.HasValue)
            {
                _pendingExit = true;
                _exitAttempts = 0;
                _nextExitAttempt = elapsed;
                _state = "restoring";
            }
            else
            {
                _state = allowYield ? "idle" : "disabled";
            }
        }
    }

    private async Task DriveAsync(PlayniteTrackerResult result, TimeSpan elapsed, string? installFolder, CancellationToken ct)
    {
        bool tryEnter, tryExit;
        long? version;
        lock (_gate)
        {
            version = _drivenVersion;
            // The owner pressed "Return to AI" during the game: respect it for the rest of this game.
            if (version.HasValue && !_pendingExit && _target.ActiveSessionVersion != version)
            {
                _target.ClearOwnedGame(version.Value);
                _drivenVersion = null;
                _state = "user-override";
                version = null;
            }
            tryEnter = _pendingYield && result.Primary is not null && elapsed >= _nextAttempt;
            // A replacement may be present before its start debounce finishes.
            // Keep the existing yield while the tracker judges that candidate;
            // it can still hand off on Start or resume this retry if the candidate disappears.
            tryExit = _pendingExit && !result.GameActive && result.Game.Count == 0 && elapsed >= _nextExitAttempt;
        }

        if (tryEnter && _settings.Get() is { AiYieldEnabled: true, Skipped: false })
            await TryEnterAsync(result, ct).ConfigureAwait(false);
        if (tryExit && version is { } v) await TryExitAsync(v, installFolder, ct).ConfigureAwait(false);
    }

    private async Task TryEnterAsync(PlayniteTrackerResult result, CancellationToken ct)
    {
        lock (_gate) { _attempts++; _state = "yielding"; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AttemptTimeout);
        long? version = null;
        string? failure = null;
        try { version = await _target.EnterAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { failure = "Entering Gaming timed out."; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { failure = "Entering Gaming failed: " + ex.GetType().Name; }

        if (version is long entered)
        {
            lock (_gate)
            {
                _drivenVersion = entered;
                _pendingYield = false;
                _state = "yielded";
                _lastError = null;
            }
            // Yield tracks more than we may pause (e.g. store-launched games).
            // Preserve the restore obligation even when a pause receipt is refused.
            TryRegisterPauseOwner(result.Primary, entered, ct);
            return;
        }

        lock (_gate)
        {
            failure ??= "Gaming resources could not be released; AI was left as it was.";
            _lastError = failure;
            if (_attempts >= MaxAttempts)
            {
                _pendingYield = false;
                _state = "failed";
            }
            else
            {
                _state = "game-detected";
                _nextAttempt = RetryAfterFailure(_attempts);
            }
        }
    }

    private void TryRegisterPauseOwner(TrackedProcess? game, long version, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || game is not { OwnedRoot: { } root, Path: { Length: > 0 } path }
            || _launcher.OwnedIdentity != root || _target.ActiveSessionVersion != version)
            return;

        // Entering Gaming can await VRAM release. Confirm the same game
        // process generation and path again, not a PID reused in the meantime.
        ProcDetail? fresh = _source.Identify(game.Pid);
        if (fresh is null || fresh.StartUtc != game.StartUtc
            || !SameExecutablePath(path, fresh.Path)
            || _settings.Get() is not { AiYieldEnabled: true, Skipped: false }
            || ct.IsCancellationRequested || _launcher.OwnedIdentity != root || _target.ActiveSessionVersion != version)
            return;
        _target.RegisterOwnedGame(game.Pid, game.StartUtc, path, version);
    }

    private async Task TryExitAsync(long version, string? installFolder, CancellationToken ct)
    {
        lock (_gate) _exitAttempts++;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AttemptTimeout);
        PlayniteRestoreOutcome outcome = PlayniteRestoreOutcome.Failed;
        string? failure = null;
        try
        {
            outcome = await _target.ExitAsync(version, () => ConfirmRestoreIdle(installFolder, timeout.Token),
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { failure = "Restoring AI timed out."; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { failure = "Restoring AI failed: " + ex.GetType().Name; }

        lock (_gate)
        {
            if (outcome == PlayniteRestoreOutcome.Deferred)
            {
                // No AI transition was attempted. Preserve the exact pending
                // cleanup and don't count this observation as a failed restore.
                _exitAttempts--;
                _state = "restore-deferred";
                _lastError = null;
                _nextExitAttempt = _elapsedClock() + Backoff[1];
                return;
            }
            bool ok = outcome == PlayniteRestoreOutcome.Restored;
            // The version moved on (the owner returned to AI by hand, or a newer session began): nothing is left to restore.
            if (!ok && _target.ActiveSessionVersion != version && _target.CurrentState == "AiReady") ok = true;
            if (ok)
            {
                _target.ClearOwnedGame(version);
                _drivenVersion = null;
                _pendingExit = false;
                _state = "idle";
                _lastError = null;
                return;
            }
            _lastError = failure ?? "AI could not be restored automatically. Use Return to AI.";
            if (_exitAttempts >= MaxAttempts)
            {
                _pendingExit = false;
                _drivenVersion = null;
                _state = "failed";
            }
            else _nextExitAttempt = RetryAfterFailure(_exitAttempts);
        }
    }

    private bool ConfirmRestoreIdle(string? installFolder, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        try
        {
            TimeSpan began = _elapsedClock();
            bool Fresh()
            {
                TimeSpan now = _elapsedClock();
                return !ct.IsCancellationRequested && now >= began && now - began < RestoreObservationBudget;
            }

            var owner = _launcher.OwnedIdentity;
            DateTime captureStartedUtc = _clock();
            var capture = _source.Capture();
            DateTime captureFinishedUtc = _clock();
            // The synchronous snapshot cannot be interrupted. A late capture
            // never authorizes reopening and does not spawn another probe.
            return Fresh() && capture is not null && captureFinishedUtc >= captureStartedUtc &&
                _tracker.ConfirmRestoreIdle(capture, captureFinishedUtc, _elapsedClock(),
                    pid => Fresh() ? _source.Identify(pid) : null, installFolder, owner, captureStartedUtc)
                && _launcher.OwnedIdentity == owner && Fresh();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        { return false; }
    }

    // A slow failed transition must not consume the backoff for its own retry.
    private TimeSpan RetryAfterFailure(int attempts) =>
        _elapsedClock() + Backoff[Math.Min(attempts, Backoff.Length - 1)];
}
