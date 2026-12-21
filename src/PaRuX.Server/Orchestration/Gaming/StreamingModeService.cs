using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

internal enum StreamingState { Idle, Starting, Active, Stopping, Failed }
internal enum StreamingStepOutcome { Done, Skipped, Failed, Cancelled, TimedOut }

internal sealed record SunshineProbe(bool Installed, bool Running);
/// <summary>A process PaRuX itself started. Only such a handle may ever be stopped by PaRuX.</summary>
internal sealed record OwnedProcessHandle(int Pid, DateTime StartedUtc);

/// <summary>
/// A monitor identity. <see cref="StableId"/> is the EDID-derived identifier from the topology; <see cref="DisplayId"/> is the
/// Windows device name, which changes with ports and arrangement and is therefore only a hint unless no StableId is known.
/// </summary>
internal sealed record StreamingDisplayCandidate(string DisplayId, string? StableId = null);

internal sealed record StreamingDisplayTarget(string DisplayId, DisplayChangeKind Kind, string Value, string? StableId = null);

/// <summary>Explicit consent flags. Nothing is started or changed unless the matching flag is true.
/// <see cref="KnownDisplays"/> is the owner's ordered list of TVs to try when the chosen display is not connected.</summary>
internal sealed record StreamingStartRequest(bool AllowStartSunshine, StreamingDisplayTarget? Display, bool AllowDisplayChange,
    IReadOnlyList<StreamingDisplayCandidate>? KnownDisplays = null);

internal enum StreamingTargetOutcome { Requested, Fallback, NotConnected }

internal sealed record StreamingTargetDecision(StreamingTargetOutcome Outcome, StreamingDisplayCandidate? Chosen, string Reason);

internal sealed record StreamingStep(string Name, StreamingStepOutcome Outcome, string Detail);

internal sealed record StreamingStatus(StreamingState State, string Message, bool SunshineOwnedByPaRuX,
    bool DisplayRestorePending, IReadOnlyList<StreamingStep> Steps);

/// <summary>Seam over Sunshine. There is deliberately no method that edits Sunshine config, installs it or kills arbitrary processes.</summary>
internal interface IStreamingHost
{
    SunshineProbe ProbeSunshine();
    Task<OwnedProcessHandle> StartSunshineAsync(CancellationToken ct);
    Task<bool> StopOwnedSunshineAsync(OwnedProcessHandle handle, CancellationToken ct);
}

/// <summary>Display seam: read the current value, apply a new one, and (as restorer) put a journaled value back.</summary>
internal interface IStreamingDisplayController : IDisplayChangeRestorer
{
    string? Read(string displayId, DisplayChangeKind kind);
    bool Apply(string displayId, DisplayChangeKind kind, string value);
    DisplayJournalEntry? PrepareJournaled(DisplayJournalEntry proposed) => proposed;
    bool ApplyJournaled(DisplayJournalEntry entry) => Apply(entry.DisplayId, entry.Kind, entry.AppliedValue);
}

/// <summary>
/// Bounded, cancellable streaming-mode start/stop. Every display change goes through the write-ahead journal; failure or
/// cancellation rolls back exactly what this session did; only a Sunshine process PaRuX started is ever stopped.
/// </summary>
internal sealed class StreamingModeService
{
    internal const string JournalOwner = "streaming-mode";
    private readonly IStreamingHost _host;
    private readonly IStreamingDisplayController _display;
    private readonly DisplayChangeJournal _journal;
    private readonly TimeSpan _stepTimeout;
    private readonly object _gate = new();
    private readonly List<StreamingStep> _steps = new();
    private Guid _recoveryRevision = Guid.NewGuid();
    private StreamingState _state = StreamingState.Idle;
    private string _message = "Streaming mode is off.";
    private OwnedProcessHandle? _owned;
    // A caller timeout only stops waiting. Keep the exact admitted host task
    // until it hands back an owned handle or finishes without one.
    private Task<OwnedProcessHandle>? _pendingSunshineStart;
    // WaitAsync bounds the caller's wait, not a synchronous native driver call.
    // Retain the task and its write-ahead record until the call really finishes.
    private Task<bool>? _pendingApply;
    private sealed record PendingDisplayRestore(DisplayJournalEntry Entry, Task<RestoreOutcome> Work);
    private volatile PendingDisplayRestore? _pendingRestore;
    private bool _recovering;
    private readonly Func<IReadOnlyList<StreamingDisplayCandidate>>? _connectedProbe;

    /// <param name="connectedProbe">
    /// Optional identity-verified view of connected monitors (see <see cref="FromTopology"/>). Without it, only explicitly
    /// name-only requests can use the display seam; a Windows alias cannot substitute for a requested stable monitor.
    /// </param>
    public StreamingModeService(IStreamingHost host, IStreamingDisplayController display, DisplayChangeJournal journal, TimeSpan stepTimeout,
        Func<IReadOnlyList<StreamingDisplayCandidate>>? connectedProbe = null)
    {
        _host = host; _display = display; _journal = journal; _stepTimeout = stepTimeout; _connectedProbe = connectedProbe;
    }

    /// <summary>Pure decision: which connected monitor to use for a streaming display change. Never picks an arbitrary monitor.</summary>
    /// <remarks>
    /// Order: the requested monitor if connected; otherwise the first connected owner-known monitor in owner order; otherwise
    /// <see cref="StreamingTargetOutcome.NotConnected"/> (the caller must then leave the topology unchanged). When the requested
    /// monitor carries a StableId, only a StableId match counts, so an identical-named TV or a Windows name reused by another
    /// monitor is never taken for it.
    /// </remarks>
    internal static StreamingTargetDecision ChooseTarget(IReadOnlyList<StreamingDisplayCandidate> connected, StreamingDisplayCandidate requested,
        IReadOnlyList<StreamingDisplayCandidate> known)
    {
        StreamingDisplayCandidate? hit = MatchConnected(connected, requested);
        if (hit is not null)
            return new(StreamingTargetOutcome.Requested, hit, "Chosen display is connected.");
        bool requireStableFallback = !string.IsNullOrWhiteSpace(requested.StableId) ||
            connected.Any(c => !string.IsNullOrWhiteSpace(c.StableId));
        foreach (StreamingDisplayCandidate k in known)
        {
            if (requireStableFallback && string.IsNullOrWhiteSpace(k.StableId)) continue;
            StreamingDisplayCandidate? m = MatchConnected(connected, k);
            if (m is not null)
                return new(StreamingTargetOutcome.Fallback, m, $"Chosen display is not connected; using known display '{m.DisplayId}' instead.");
        }
        return new(StreamingTargetOutcome.NotConnected, null, "Chosen display is not connected or could not be identified; display left unchanged.");
    }

    private static StreamingDisplayCandidate? MatchConnected(IReadOnlyList<StreamingDisplayCandidate> connected, StreamingDisplayCandidate wanted)
    {
        if (!string.IsNullOrWhiteSpace(wanted.StableId))
        {
            var matches = connected.Where(c => string.Equals(c.StableId, wanted.StableId, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            return matches is [var exact] ? exact : null;
        }
        // An entry without a StableId cannot be told apart from a monitor that reused its Windows name: on a verified topology it
        // is never used as a fallback (the requested display itself still matches by name, as the owner chose it explicitly).
        return connected.FirstOrDefault(c => string.Equals(c.DisplayId, wanted.DisplayId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Identity-verified connected monitors from the Windows topology snapshot (empty when topology is unsupported).</summary>
    internal static IReadOnlyList<StreamingDisplayCandidate> FromTopology(GamingDisplaySnapshotDto snapshot) =>
        !snapshot.Supported || snapshot.InventoryIncomplete ? Array.Empty<StreamingDisplayCandidate>()
            : snapshot.Displays.Select(d => new StreamingDisplayCandidate(d.DisplayId, d.StableId)).ToArray();

    private IReadOnlyList<StreamingDisplayCandidate> ConnectedNow(StreamingDisplayTarget requested)
    {
        if (_connectedProbe is not null)
        {
            IReadOnlyList<StreamingDisplayCandidate> verified = Array.Empty<StreamingDisplayCandidate>();
            try { verified = _connectedProbe(); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { }
            if (verified.Count > 0) return verified;
        }
        // A missing topology cannot prove the identity of a chosen TV, even if its old alias is readable.
        if (!string.IsNullOrWhiteSpace(requested.StableId)) return Array.Empty<StreamingDisplayCandidate>();
        // Name-only check for an explicitly name-only request. No identity is claimed.
        return _display.Read(requested.DisplayId, requested.Kind) is null
            ? Array.Empty<StreamingDisplayCandidate>()
            : new[] { new StreamingDisplayCandidate(requested.DisplayId) };
    }

    public StreamingStatus Status()
    {
        lock (_gate)
        {
            // A timed-out startup call may still hold the journal lock inside a native driver.
            // Status must remain readable and conservatively report pending until recovery exits.
            bool pending = _recovering || _pendingRestore is not null || _journal.Pending(JournalOwner).Count > 0;
            return new(_state, _message, _owned is not null, pending, _steps.ToArray());
        }
    }

    internal StreamingRecoveryObservation ObserveRecovery()
    {
        lock (_gate)
            return new(_recoveryRevision, _state.ToString(),
                _recovering || _pendingRestore is not null || _journal.Pending(JournalOwner).Count > 0,
                _owned is not null || _pendingSunshineStart is not null, _recovering);
    }

    /// <summary>Call at app start: restores display changes a crashed streaming session left behind.</summary>
    public DisplayRecoveryReport RecoverAfterCrash()
    {
        lock (_gate)
        {
            if (_recovering || _state is StreamingState.Starting or StreamingState.Active or StreamingState.Stopping ||
                _pendingApply != null || _pendingRestore != null || _pendingSunshineStart != null || _owned != null)
                return new DisplayRecoveryReport(0, 0, 1, false);
            _recovering = true;
            _recoveryRevision = Guid.NewGuid();
        }
        try
        {
            DisplayRecoveryReport report = _journal.RecoverAfterCrash(_display, JournalOwner);
            lock (_gate)
            {
                if (report.Restored + report.Discarded + report.Failed > 0 || report.JournalWasCorrupt)
                    _message = report.Clean
                        ? "Display settings left by an interrupted streaming session were restored."
                        : "Some display settings from an interrupted streaming session could not be restored yet; review recovery.";
            }
            return report;
        }
        finally
        {
            lock (_gate)
            {
                _recovering = false;
                _recoveryRevision = Guid.NewGuid();
            }
        }
    }

    public async Task<StreamingStatus> StartAsync(StreamingStartRequest request, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_state is StreamingState.Starting or StreamingState.Active or StreamingState.Stopping)
                throw new InvalidOperationException("Streaming mode is already " + _state.ToString().ToLowerInvariant() + ".");
            if (_recovering)
                throw new InvalidOperationException("Display recovery is still running. Try again when it finishes.");
            if (_pendingApply != null || _pendingRestore != null || _pendingSunshineStart != null || _owned != null ||
                _journal.Pending(JournalOwner).Count > 0)
                throw new InvalidOperationException("A previous session still has pending recovery. Use Stop before starting again.");
            _recoveryRevision = Guid.NewGuid();
            _state = StreamingState.Starting; _steps.Clear(); _owned = null; _message = "Starting streaming mode.";
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            // 0. Display target: decided before anything starts. A missing monitor with no connected owner-known fallback stops here.
            StreamingTargetDecision? decision = null;
            StreamingDisplayTarget? target = null;
            if (request.Display is not null && request.AllowDisplayChange)
            {
                StreamingDisplayTarget requested = request.Display;
                decision = ChooseTarget(ConnectedNow(requested),
                    new StreamingDisplayCandidate(requested.DisplayId, requested.StableId),
                    request.KnownDisplays ?? Array.Empty<StreamingDisplayCandidate>());
                if (decision.Outcome == StreamingTargetOutcome.NotConnected)
                    return await FailAsync(decision.Reason, "display", StreamingStepOutcome.Failed);
                if (requested.Kind == DisplayChangeKind.Hdr && requested.StableId is not null &&
                    (decision.Outcome != StreamingTargetOutcome.Requested ||
                     !string.Equals(requested.StableId, decision.Chosen!.StableId, StringComparison.OrdinalIgnoreCase)))
                    return await FailAsync("HDR requires the selected monitor's verified identity; no fallback display is changed.", "display", StreamingStepOutcome.Failed);
                target = requested with { DisplayId = decision.Chosen!.DisplayId, StableId = decision.Chosen.StableId };
            }

            // 1. Sunshine: never installed, never configured, never adopted for stopping.
            SunshineProbe probe = _host.ProbeSunshine();
            if (!probe.Installed)
                return await FailAsync("Sunshine is not installed. PaRuX does not install it; install it yourself, then retry.", "sunshine", StreamingStepOutcome.Failed);
            if (probe.Running)
                AddStep("sunshine", StreamingStepOutcome.Skipped, "Sunshine was already running; PaRuX will leave it running.");
            else if (!request.AllowStartSunshine)
                return await FailAsync("Sunshine is not running and starting it needs your consent.", "sunshine", StreamingStepOutcome.Skipped);
            else
            {
                Task<OwnedProcessHandle> start = _host.StartSunshineAsync(ct);
                lock (_gate) _pendingSunshineStart = start;
                OwnedProcessHandle h = await start.WaitAsync(_stepTimeout, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    _owned = h;
                    _pendingSunshineStart = null;
                }
                ct.ThrowIfCancellationRequested();
                AddStep("sunshine", StreamingStepOutcome.Done, "Started Sunshine (PaRuX owns this process).");
            }

            // 2. Display: only with consent, journaled before the change.
            if (request.Display is null)
                AddStep("display", StreamingStepOutcome.Skipped, "No display change requested.");
            else if (!request.AllowDisplayChange)
                AddStep("display", StreamingStepOutcome.Skipped, "Display change not applied: no consent given.");
            else
            {
                StreamingDisplayTarget t = target!;
                if (decision!.Outcome == StreamingTargetOutcome.Fallback) AddStep("display-target", StreamingStepOutcome.Done, decision.Reason);
                ct.ThrowIfCancellationRequested();
                if (t.StableId is not null && _connectedProbe is not null &&
                    !IsSameConnectedMonitor(t))
                    return await FailAsync("The chosen monitor changed before applying the display setting.", "display", StreamingStepOutcome.Failed);
                string? previous = _display.Read(t.DisplayId, t.Kind);
                if (previous is null)
                    return await FailAsync("The current display value could not be read, so it cannot be restored; nothing was changed.", "display", StreamingStepOutcome.Failed);
                string id = Guid.NewGuid().ToString("N");
                var proposed = new DisplayJournalEntry(id, t.Kind, t.DisplayId, previous, t.Value, DateTime.UtcNow, JournalOwner, t.StableId);
                DisplayJournalEntry? entry = await Task.Run(() => _display.PrepareJournaled(proposed), ct)
                        .WaitAsync(_stepTimeout, ct).ConfigureAwait(false);
                if (entry is null)
                    return await FailAsync("The exact display mode could not be prepared for safe restoration. No display change was made.",
                        "display", StreamingStepOutcome.Failed);
                ct.ThrowIfCancellationRequested();
                _journal.Begin(entry);
                ct.ThrowIfCancellationRequested();
                _pendingApply = Task.Run(() =>
                {
                    if (t.StableId is not null && _connectedProbe is not null && !IsSameConnectedMonitor(t)) return false;
                    if (!_journal.IsNewestExact(entry) || (entry.ExpectedAppliedMode is not null && ct.IsCancellationRequested))
                        return false;
                    bool applied = _display.ApplyJournaled(entry);
                    // Preserve exact readback even if the caller stopped waiting
                    // while the admitted temporary mode call was in flight.
                    return applied && (entry.ExpectedAppliedMode is null || _journal.ConfirmObservedMode(entry));
                }, CancellationToken.None);
                bool ok = await _pendingApply.WaitAsync(_stepTimeout, ct).ConfigureAwait(false);
                _pendingApply = null;
                if (!ok)
                    return await FailAsync("Windows rejected or could not verify the display change.", "display", StreamingStepOutcome.Failed);
                AddStep("display", StreamingStepOutcome.Done,
                    t.Kind == DisplayChangeKind.Hdr && previous == t.Value
                        ? "The display already had the requested HDR setting; no change was needed."
                        : "Display changed; it will be restored when streaming mode stops.");
            }
            lock (_gate) { _state = StreamingState.Active; _message = "Streaming mode is active."; }
        }
        catch (OperationCanceledException) { return await FailAsync("Streaming start was cancelled.", "start", StreamingStepOutcome.Cancelled); }
        catch (TimeoutException) { return await FailAsync("A streaming step timed out.", "start", StreamingStepOutcome.TimedOut); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception) { return await FailAsync("Streaming start failed: " + ex.Message, "start", StreamingStepOutcome.Failed); }
        return Status();
    }

    /// <summary>Stops streaming mode and restores what this session changed. Restore is bounded and ignores caller cancellation.</summary>
    public async Task<StreamingStatus> StopAsync()
    {
        BeginStop(null);
        await FinishStopAsync().ConfigureAwait(false);
        return Status();
    }

    internal async Task<StreamingRecoveryObservation> StopReviewedAsync(Guid review)
    {
        BeginStop(review);
        return await FinishStopAsync().ConfigureAwait(false);
    }

    private void BeginStop(Guid? review)
    {
        lock (_gate)
        {
            if (_recovering || _state is StreamingState.Starting or StreamingState.Stopping)
                throw new InvalidOperationException("A streaming start, stop or recovery is still in progress.");
            if (review is { } exact && (exact != _recoveryRevision || !ObserveRecovery().CanStop))
                throw new InvalidOperationException("The reviewed streaming recovery is no longer available.");
            _recoveryRevision = Guid.NewGuid();
            _state = StreamingState.Stopping; _message = "Stopping streaming mode.";
        }
    }

    private async Task<StreamingRecoveryObservation> FinishStopAsync()
    {
        bool clean = await RollbackAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _state = clean ? StreamingState.Idle : StreamingState.Failed;
            _message = clean ? "Streaming mode is off; no recorded display restoration is pending."
                : _pendingSunshineStart is not null || _owned is not null
                    ? "The Sunshine session cleanup was not confirmed. Review recovery before retrying."
                    : "Streaming mode stopped, but display restoration or session cleanup was not confirmed. Review recovery before retrying.";
            // Snapshot before another Start, Stop or crash recovery can acquire this gate.
            return ObserveRecovery();
        }
    }

    private async Task<StreamingStatus> FailAsync(string message, string step, StreamingStepOutcome outcome)
    {
        AddStep(step, outcome, message);
        bool clean = await RollbackAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _state = StreamingState.Failed;
            _message = clean ? message : message + (_pendingSunshineStart is not null || _owned is not null
                ? " Sunshine session cleanup is still pending. Use Stop again after the host responds."
                : " Rollback was incomplete; restore points stay recorded.");
        }
        return Status();
    }

    /// <summary>Undoes this session: restore journaled display values, stop an owned Sunshine. Bounded; never uses the caller's token.</summary>
    private async Task<bool> RollbackAsync()
    {
        bool clean = true;
        if (_pendingApply is { } apply)
        {
            if (!apply.IsCompleted)
            {
                clean = false;
                AddStep("restore", StreamingStepOutcome.TimedOut,
                    "Windows is still applying the display change. The restore point is retained; use Stop again when the driver responds.");
            }
            else
            {
                // A failed native call can still have changed a setting. Observe
                // the task and restore regardless of its success result.
                try { await apply.ConfigureAwait(false); }
                catch (Exception) { }
                _pendingApply = null;
            }
        }
        if (_pendingApply == null)
        {
            DisplayJournalEntry[] receipts = _journal.Pending(JournalOwner).Reverse().ToArray();
            if (_pendingRestore is { } existing && !DisplayChangeJournal.ReceiptMatches(existing.Entry, receipts.FirstOrDefault()))
            {
                clean = false;
                // A different receipt, even with the same ID, cannot inherit this task's result.
                // Drain the old task before permitting a separate explicit attempt.
                try
                {
                    await existing.Work.WaitAsync(_stepTimeout).ConfigureAwait(false);
                    _pendingRestore = null;
                }
                catch (TimeoutException) when (!existing.Work.IsCompleted) { /* later Stop can check again */ }
                catch (Exception ex) when (IsRestoreFailure(ex)) { _pendingRestore = null; }
                AddStep("restore", StreamingStepOutcome.Failed,
                    "The recorded display recovery changed during restoration. No different restore point was completed.");
            }
            else
            {
                foreach (DisplayJournalEntry entry in receipts)
                {
                    RestoreOutcome result;
                    PendingDisplayRestore attempt = _pendingRestore ??= new(entry, Task.Run(() =>
                        _journal.IsNewestExact(entry) ? _display.Restore(entry) : RestoreOutcome.Failed));
                    try
                    {
                        result = await attempt.Work.WaitAsync(_stepTimeout).ConfigureAwait(false);
                        _pendingRestore = null;
                    }
                    catch (TimeoutException) when (!attempt.Work.IsCompleted)
                    {
                        clean = false;
                        AddStep("restore", StreamingStepOutcome.TimedOut, "Windows is still restoring the display; use Stop again later.");
                        break;
                    }
                    catch (Exception ex) when (IsRestoreFailure(ex))
                    { _pendingRestore = null; result = RestoreOutcome.Failed; }

                    if (result is not (RestoreOutcome.Restored or RestoreOutcome.NotApplicable) ||
                        !_journal.CompleteNewestExact(entry))
                    {
                        clean = false;
                        AddStep("restore", StreamingStepOutcome.Failed,
                            "Could not complete restoration of " + entry.Kind + " on " + entry.DisplayId + ".");
                        break; // do not undo an older change before its newer dependency
                    }
                    AddStep("restore", result == RestoreOutcome.Restored ? StreamingStepOutcome.Done : StreamingStepOutcome.Skipped,
                        result == RestoreOutcome.Restored ? "Restored " + entry.Kind + " on " + entry.DisplayId + "."
                            : "Retired the legacy restore point without changing a display.");
                }
            }
        }
        Task<OwnedProcessHandle>? pendingSunshine;
        lock (_gate) pendingSunshine = _pendingSunshineStart;
        if (pendingSunshine is { IsCompleted: false })
        {
            clean = false;
            AddStep("sunshine-stop", StreamingStepOutcome.TimedOut,
                "The existing Sunshine start is still settling. Use Stop again when it responds.");
        }
        else if (pendingSunshine is not null)
        {
            OwnedProcessHandle? handedOver = null;
            // Keep the host's failure observed; it handed over no handle.
            try { handedOver = await pendingSunshine.ConfigureAwait(false); }
            catch (Exception) when (!pendingSunshine.IsCompletedSuccessfully) { }
            lock (_gate)
            {
                _owned = handedOver;
                _pendingSunshineStart = null;
            }
        }

        OwnedProcessHandle? owned;
        lock (_gate) owned = _owned;
        if (owned is not null)
        {
            bool stopped;
            try { stopped = await _host.StopOwnedSunshineAsync(owned, CancellationToken.None).WaitAsync(_stepTimeout).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { stopped = false; }
            if (stopped) { lock (_gate) _owned = null; AddStep("sunshine-stop", StreamingStepOutcome.Done, "Stopped the Sunshine process PaRuX started."); }
            else { clean = false; AddStep("sunshine-stop", StreamingStepOutcome.Failed, "Could not stop the Sunshine process PaRuX started."); }
        }
        return clean;
    }

    private static bool IsRestoreFailure(Exception ex) =>
        ex is TimeoutException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    private bool IsSameConnectedMonitor(StreamingDisplayTarget target)
    {
        IReadOnlyList<StreamingDisplayCandidate> connected = _connectedProbe!();
        var matches = connected.Where(c => string.Equals(c.StableId, target.StableId, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 && string.Equals(matches[0].DisplayId, target.DisplayId, StringComparison.OrdinalIgnoreCase);
    }

    private void AddStep(string name, StreamingStepOutcome outcome, string detail)
    {
        lock (_gate) _steps.Add(new StreamingStep(name, outcome, detail));
    }
}
