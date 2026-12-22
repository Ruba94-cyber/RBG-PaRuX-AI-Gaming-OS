using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX;

public sealed partial class MainWindow
{
    private readonly PlayniteTvConnectionGate _tvConnectionGate = new();
    private DisplayAreaWatcher? _tvConnectionWatcher;
    private CancellationTokenSource? _tvConnectionProbe;
    private CancellationTokenSource? _explicitTvBaselineCheck;
    private long _explicitTvBaselineConfigRevision;
    private bool _tvProbeMayLaunch;
    private bool _tvConnectionObserverStarted;
    private bool _tvInitialEnumerationCompleted;
    private bool _tvAutomaticDispatchActive;
    private string? _tvConnectionSelectionKey;
    private WorkflowQueueIdentity? _tvConnectionBaselineCore;
    private SettingsStore.TvConnectionPreference? _armedTvConnection;
    private string? _tvFailedSelectionKey;
    internal event Action? TvConnectionObservationChanged;

    private sealed record StartupTvAbsence(ConsoleStartupTvProbe.Result Review, long Started, DateTimeOffset Utc,
        SettingsStore.TvConnectionPreference Incarnation, WorkflowQueueIdentity Core);
    private StartupTvAbsence? _pendingStartupTvAbsence, _initialWatcherAbsence;
    private (PlayniteTvProbeBinding Binding, StartupTvAbsence Absence)? _probeStartupAbsence;

    // The absence carry must name the peer which answered every contributing
    // startup read, not whichever Core happens to be current on UI resumption.
    private sealed class StartupTvTopologySource(IConsoleTopologyProvider source, Func<bool> ownsRead) : IConsoleTopologyProvider
    {
        private bool _admitted;
        internal WorkflowQueueIdentity? Peer { get; private set; }

        public async Task<GamingDisplaySnapshotDto?> ReadAsync(CancellationToken ct)
        {
            // Keep the existing test seam, without attributing synthetic readings to a real Core.
            if (source is not GamingCoreTopologyProvider) return await source.ReadAsync(ct);
            bool OwnsPeer() => ownsRead() && !ct.IsCancellationRequested
                && (Peer is null || PaRuXServerController.TryReadReviewedCoreIdentity() == Peer);
            if (!_admitted)
            {
                _admitted = true;
                Peer = await PlayniteClient.Current.AdmitConnectedTvCoreAsync(OwnsPeer, ct);
            }
            return Peer is { } reviewed && OwnsPeer()
                ? await PlayniteClient.Current.ReadConnectedTvTopologyAsync(reviewed, OwnsPeer, ct)
                : null;
        }
    }

    private void RememberStartupTvAbsence(ConsoleStartupTvProbe.Result review, SettingsStore.TvConnectionPreference incarnation,
        WorkflowQueueIdentity? reviewedCore)
    {
        if (review is not { HasSelection: true, TvPresent: false, TvAbsenceConfirmed: true } ||
            !ReferenceEquals(incarnation, SettingsStore.Current.CommittedTvConnection) || incarnation.SelectionKey is null ||
            !ConsoleStartupPreferenceStillEnabled(alwaysConsole: false) ||
            !SettingsStore.Current.Data.ConsoleStartOnTvConnection || _playniteConsoleHandoffActive ||
            App.IsShuttingDown || CorporateMode.IsActive ||
            review.StartupAbsenceStarted is not { } started ||
            reviewedCore is null || PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore ||
            !review.MatchesTvSelection(SettingsStore.Current.Data.ConsoleTvs))
            return;
        _pendingStartupTvAbsence = new(review, started.Monotonic, started.Utc, incarnation, reviewedCore);
    }

    internal void StartPlayniteTvConnectionObserver()
    {
        if (_tvConnectionObserverStarted || App.IsShuttingDown || CorporateMode.IsActive) return;
        _tvConnectionObserverStarted = true;
        SettingsStore.Current.Changed += OnTvConnectionSettingsChanged;
        SettingsStore.Current.CommittedTvConnectionChanged += OnCommittedTvConnectionChanged;
        var startupAbsence = _pendingStartupTvAbsence;
        _pendingStartupTvAbsence = null;
        ReconcilePlayniteTvConnectionObserverCore(startupAbsence);
    }

    private void OnTvConnectionSettingsChanged(object? sender, EventArgs args)
    {
        // Retire the explicit read even if two edits put the same selection
        // back before the queued watcher reconciliation observes either.
        Interlocked.Increment(ref _explicitTvBaselineConfigRevision);
    }

    private void OnCommittedTvConnectionChanged() =>
        DispatcherQueue.TryEnqueue(ReconcilePlayniteTvConnectionObserver);

    private string? EligibleTvConnectionSelectionKey()
    {
        if (!_tvConnectionObserverStarted || App.IsShuttingDown || CorporateMode.IsActive) return null;

        return SettingsStore.Current.CommittedTvConnection.SelectionKey;
    }

    private static string? LiveTvConnectionSelectionKey() => SettingsStore.TvConnectionSelectionKey(
        SettingsStore.Current.Data.ConsoleStartOnTvConnection, SettingsStore.Current.Data.ConsoleTvs);

    internal bool CanRetryPlayniteTvConnectionObserver() =>
        _tvConnectionWatcher is null && _tvFailedSelectionKey is { } failed &&
        ReferenceEquals(_armedTvConnection, SettingsStore.Current.CommittedTvConnection) &&
        string.Equals(EligibleTvConnectionSelectionKey(), failed, StringComparison.Ordinal);

    internal void RetryPlayniteTvConnectionObserver()
    {
        if (!CanRetryPlayniteTvConnectionObserver() || _tvAutomaticDispatchActive) return;
        _tvFailedSelectionKey = null;
        ReconcilePlayniteTvConnectionObserver();
    }

    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    private sealed record ReviewedTvBaselineTopology(bool Supported, string Message,
        IReadOnlyList<GamingDisplayModeDto> Displays, bool InventoryIncomplete)
    {
        internal GamingDisplaySnapshotDto Snapshot() => new(Supported, Message, Displays)
            { InventoryIncomplete = InventoryIncomplete };
    }

    internal bool IsCheckingTvBaseline => _explicitTvBaselineCheck is { IsCancellationRequested: false };

    internal bool CanCheckTvBaseline() =>
        _explicitTvBaselineCheck is null && !_tvConnectionGate.HasTvBaseline && _tvInitialEnumerationCompleted
        && _tvConnectionWatcher is { } watcher && OwnsTvWatcher(watcher) && _tvConnectionProbe is null
        && !_tvAutomaticDispatchActive && _tvConnectionSelectionKey is { } key
        && string.Equals(key, EligibleTvConnectionSelectionKey(), StringComparison.Ordinal);

    internal async Task<bool?> CheckTvBaselineAsync(Func<bool> ownsView, CancellationToken viewToken)
    {
        if (!ownsView() || viewToken.IsCancellationRequested || !CanCheckTvBaseline()
            || _tvConnectionWatcher is not { } watcher || _tvConnectionSelectionKey is not { } selection)
            return null;

        long reviewedConfig = Interlocked.Read(ref _explicitTvBaselineConfigRevision);
        var peer = PaRuXServerController.TryReadReviewedCoreIdentity();
        if (peer is null) return false;
        using var check = CancellationTokenSource.CreateLinkedTokenSource(viewToken);
        var budget = TimeSpan.FromSeconds(3);
        long started = Stopwatch.GetTimestamp();
        check.CancelAfter(budget);
        _explicitTvBaselineCheck = check;
        bool Current() => ReferenceEquals(_explicitTvBaselineCheck, check)
            && OwnsTvWatcher(watcher)
            && _tvInitialEnumerationCompleted && !_tvConnectionGate.HasTvBaseline
            && _tvConnectionProbe is null && !_tvAutomaticDispatchActive
            && !viewToken.IsCancellationRequested && ownsView()
            && Interlocked.Read(ref _explicitTvBaselineConfigRevision) == reviewedConfig
            && string.Equals(_tvConnectionSelectionKey, selection, StringComparison.Ordinal)
            && string.Equals(EligibleTvConnectionSelectionKey(), selection, StringComparison.Ordinal)
            && string.Equals(LiveTvConnectionSelectionKey(), selection, StringComparison.Ordinal)
            && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
        bool WithinBudget()
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
            return !check.IsCancellationRequested && elapsed >= TimeSpan.Zero && elapsed < budget;
        }

        try
        {
            TvConnectionObservationChanged?.Invoke();
            if (!Current()) return null;
            if (!WithinBudget()) return false;
            var topology = await MediaCheckpointsClient.SendReviewedAsync<ReviewedTvBaselineTopology>(
                peer, "/api/v1/gaming/displays", null, check.Token, method: HttpMethod.Get,
                maximumResponseBytes: 128 * 1024, timeout: budget,
                readResponse: (http, ct) => http.StatusCode == HttpStatusCode.OK
                    && !http.Headers.NonValidated.Contains("Content-Range") && http.Content.Headers.ContentEncoding.Count == 0
                    ? ReviewedAuditHttpBody.ReadAsync<ReviewedTvBaselineTopology>(http, 128 * 1024, ct)
                    : throw new LocalAiException("TV monitoring topology is unavailable."));
            if (!Current()) return null;
            if (!WithinBudget()
                || !_tvConnectionGate.TryEstablishExplicitTvBaseline(SettingsStore.Current.Data.ConsoleTvs, topology.Snapshot()))
                return false;
            _tvConnectionBaselineCore = peer;
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or LocalAiException or OperationCanceledException
            or System.IO.IOException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return Current() ? false : null;
        }
        finally
        {
            if (ReferenceEquals(_explicitTvBaselineCheck, check))
            {
                _explicitTvBaselineCheck = null;
                TvConnectionObservationChanged?.Invoke();
            }
        }
    }

    private void RetireExplicitTvBaselineCheck()
    {
        var check = _explicitTvBaselineCheck;
        _explicitTvBaselineCheck = null;
        try { check?.Cancel(); }
        catch (AggregateException) { } // An owner's cancelled read must not stop the native event path.
    }

    private void ReconcilePlayniteTvConnectionObserver() => ReconcilePlayniteTvConnectionObserverCore(null);

    private void ReconcilePlayniteTvConnectionObserverCore(StartupTvAbsence? startupAbsence)
    {
        var incarnation = SettingsStore.Current.CommittedTvConnection;
        string? key = EligibleTvConnectionSelectionKey();
        if (key is null || key != incarnation.SelectionKey)
        {
            _tvFailedSelectionKey = null;
            ReleasePlayniteTvConnectionWatcher();
            TvConnectionObservationChanged?.Invoke();
            return;
        }
        // Unrelated Settings saves must not make an interrupted watcher retry by itself.
        if (string.Equals(key, _tvFailedSelectionKey, StringComparison.Ordinal)
            && ReferenceEquals(incarnation, _armedTvConnection)) return;
        if (_tvConnectionWatcher != null && ReferenceEquals(incarnation, _armedTvConnection)) return;
        _tvFailedSelectionKey = null;
        ReleasePlayniteTvConnectionWatcher();
        try
        {
            _tvConnectionSelectionKey = key;
            _armedTvConnection = incarnation;
            _initialWatcherAbsence = ReferenceEquals(startupAbsence?.Incarnation, incarnation) ? startupAbsence : null;
            DisplayAreaWatcher watcher = DisplayArea.CreateWatcher();
            _tvConnectionWatcher = watcher;
            watcher.EnumerationCompleted += OnTvInitialEnumerationCompleted;
            watcher.Added += OnTvDisplayAdded;
            watcher.Removed += OnTvDisplayRemoved;
            watcher.Updated += OnTvDisplayAdded;
            watcher.Stopped += OnTvWatcherStopped;
            watcher.Start();
        }
        catch (Exception ex)
        {
            ReleasePlayniteTvConnectionWatcher();
            _tvFailedSelectionKey = key;
            _armedTvConnection = incarnation;
            Log.Write("Playnite TV connection watcher could not start: " + ex.GetType().Name);
        }
        TvConnectionObservationChanged?.Invoke();
    }

    private void OnTvWatcherStopped(DisplayAreaWatcher sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_tvConnectionWatcher != sender) return;
            string? stoppedKey = _tvConnectionSelectionKey;
            var stoppedIncarnation = _armedTvConnection;
            ReleasePlayniteTvConnectionWatcher(stopNative: false);
            if (stoppedKey is not null && ReferenceEquals(stoppedIncarnation, SettingsStore.Current.CommittedTvConnection)
                && string.Equals(EligibleTvConnectionSelectionKey(), stoppedKey, StringComparison.Ordinal))
            {
                _tvFailedSelectionKey = stoppedKey;
                _armedTvConnection = stoppedIncarnation;
            }
            TvConnectionObservationChanged?.Invoke();
        });

    private void OnTvInitialEnumerationCompleted(DisplayAreaWatcher sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!OwnsTvWatcher(sender) || _tvInitialEnumerationCompleted) return;
            _tvInitialEnumerationCompleted = true;
            var startupAbsence = _initialWatcherAbsence;
            _initialWatcherAbsence = null;
            if (startupAbsence is null)
                QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ReadOnlyBaseline, retryUnavailableInitialBaseline: true);
            else
                QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ReadOnlyBaseline, retryUnavailableInitialBaseline: true,
                    startupAbsence: startupAbsence);
        });

    private void OnTvDisplayAdded(DisplayAreaWatcher sender, DisplayArea args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (OwnsTvWatcher(sender) && _tvInitialEnumerationCompleted)
                QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ConnectionChanged);
        });

    private void OnTvDisplayRemoved(DisplayAreaWatcher sender, DisplayArea args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (OwnsTvWatcher(sender) && _tvInitialEnumerationCompleted)
                QueuePlayniteTvProbe(PlayniteTvProbeTrigger.Removal);
        });

    private bool OwnsTvWatcher(DisplayAreaWatcher watcher) =>
        ReferenceEquals(_tvConnectionWatcher, watcher)
        && ReferenceEquals(_armedTvConnection, SettingsStore.Current.CommittedTvConnection);

    private void QueuePlayniteTvProbe(PlayniteTvProbeTrigger trigger, bool retryUnavailableInitialBaseline = false,
        StartupTvAbsence? startupAbsence = null, WorkflowQueueIdentity? postDispatchCore = null)
    {
        if (postDispatchCore is not null && (trigger != PlayniteTvProbeTrigger.ReadOnlyBaseline
            || retryUnavailableInitialBaseline || startupAbsence is not null
            || PaRuXServerController.TryReadReviewedCoreIdentity() != postDispatchCore)) return;
        // Fullscreen itself can raise another display-change event. Do not cancel
        // or duplicate an already admitted automatic start because of that event.
        if (_tvAutomaticDispatchActive || _tvConnectionWatcher is not { } watcher
            || _armedTvConnection is not { } incarnation || !OwnsTvWatcher(watcher)
            || _tvConnectionSelectionKey is not { } selection
            || !string.Equals(selection, EligibleTvConnectionSelectionKey(), StringComparison.Ordinal)) return;
        // The real event/baseline ticket wins; an owner read never consumes,
        // restarts or downgrades its launch intent.
        RetireExplicitTvBaselineCheck();
        var previous = _tvConnectionProbe;
        // A real connection event can overtake the initial enumeration
        // before any baseline was read. Keep its exact boot absence, never
        // give a new watch or the same key's replacement that evidence.
        if (startupAbsence is null && _probeStartupAbsence is { } pending
            && ReferenceEquals(pending.Absence.Incarnation, incarnation)
            && ConsoleStartupPreferenceStillEnabled(alwaysConsole: false)
            && pending.Binding.MayCarryStartupAbsence(trigger, _tvConnectionGate.HasTvBaseline,
                watcher, previous, selection, LiveTvConnectionSelectionKey(), incarnation,
                Stopwatch.GetElapsedTime(pending.Absence.Started), DateTimeOffset.UtcNow - pending.Absence.Utc))
            startupAbsence = pending.Absence;
        bool allowLaunch = PlayniteTvConnectionGate.CoalesceLaunchIntent(trigger,
            previous is { IsCancellationRequested: false } && _tvProbeMayLaunch);
        var ticket = new CancellationTokenSource(PlayniteTvConnectionGate.ObservationWindow);
        var binding = new PlayniteTvProbeBinding(watcher, ticket, selection, incarnation);
        _tvConnectionProbe = ticket;
        _probeStartupAbsence = startupAbsence is null ? null : (binding, startupAbsence);
        _tvProbeMayLaunch = allowLaunch;
        previous?.Cancel();
        TvConnectionObservationChanged?.Invoke();
        _ = ProbePlayniteTvConnectionAsync(ticket, allowLaunch, binding, retryUnavailableInitialBaseline, startupAbsence, postDispatchCore);
    }

    private async Task ProbePlayniteTvConnectionAsync(CancellationTokenSource ticket, bool allowLaunch,
        PlayniteTvProbeBinding binding, bool retryUnavailableInitialBaseline, StartupTvAbsence? startupAbsence,
        WorkflowQueueIdentity? postDispatchCore)
    {
        bool startupBridgeAdmitted = false;
        WorkflowQueueIdentity? observationCore = postDispatchCore;
        bool OwnsProbe() => binding.IsCurrent(_tvConnectionWatcher, _tvConnectionProbe,
            _tvConnectionSelectionKey, EligibleTvConnectionSelectionKey(), SettingsStore.Current.CommittedTvConnection)
            && string.Equals(_tvConnectionSelectionKey, LiveTvConnectionSelectionKey(), StringComparison.Ordinal)
            && (observationCore is null || PaRuXServerController.TryReadReviewedCoreIdentity() == observationCore)
            && (!startupBridgeAdmitted || startupAbsence is { } held
                && ConsoleStartupPreferenceStillEnabled(alwaysConsole: false)
                && PlayniteTvConnectionGate.IsStartupAbsenceFresh(
                    Stopwatch.GetElapsedTime(held.Started), DateTimeOffset.UtcNow - held.Utc));
        try
        {
            CancellationToken ct = ticket.Token;
            await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
            if (!OwnsProbe()) return;
            if (postDispatchCore is not null)
            {
                var before = await PlayniteClient.Current.ReadConnectedTvTopologyAsync(postDispatchCore, OwnsProbe, ct);
                if (!OwnsProbe() || before is not { Supported: true, InventoryIncomplete: false }) return;
                await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
                if (!OwnsProbe()) return;
                var after = await PlayniteClient.Current.ReadConnectedTvTopologyAsync(postDispatchCore, OwnsProbe, ct);
                if (!OwnsProbe() || after is not { Supported: true, InventoryIncomplete: false }) return;
                // Do not feed even the first observation into the baseline if
                // the held Core or watcher retired while collecting the pair.
                _tvConnectionGate.Observe(true, SettingsStore.Current.Data.ConsoleTvs, before, canLaunch: false);
                _tvConnectionGate.Observe(true, SettingsStore.Current.Data.ConsoleTvs, after, canLaunch: false);
                return;
            }
            // The first normal read historically admits a cold Core. Bind the
            // returned peer once; subsequent reads and dispatch never start one.
            observationCore = await PlayniteClient.Current.AdmitConnectedTvCoreAsync(OwnsProbe, ct);
            if (observationCore is null || !OwnsProbe()) return;
            if (_tvConnectionBaselineCore != observationCore)
            {
                _tvConnectionGate.Reset();
                _tvConnectionBaselineCore = observationCore;
            }
            GamingDisplaySnapshotDto? first = await PlayniteClient.Current
                .ReadConnectedTvTopologyAsync(observationCore, OwnsProbe, ct);
            if (!OwnsProbe()) return;
            // This is the original boot absence, including when a real connection event
            // replaced its initial ticket. It still cannot certify a launch by itself.
            if (first is { Supported: true, InventoryIncomplete: false } && startupAbsence is { } absence &&
                ReferenceEquals(absence.Incarnation, SettingsStore.Current.CommittedTvConnection) &&
                absence.Core == observationCore &&
                ConsoleStartupPreferenceStillEnabled(alwaysConsole: false) && CanLaunchForTvConnection() &&
                _tvConnectionGate.TrySeedStartupAbsence(absence.Review, SettingsStore.Current.Data.ConsoleTvs, first,
                    Stopwatch.GetElapsedTime(absence.Started), DateTimeOffset.UtcNow - absence.Utc))
            {
                startupBridgeAdmitted = true;
                allowLaunch = true;
            }
            PlayniteConnectedTvLaunchRequest? request = _tvConnectionGate.Observe(true,
                SettingsStore.Current.Data.ConsoleTvs, first, allowLaunch && CanLaunchForTvConnection());
            if (first is not { Supported: true })
            {
                if (!retryUnavailableInitialBaseline || allowLaunch) return;
                // Keep one bounded opportunity to establish the initially-off baseline.
                // This read can neither start Core nor certify an appearance, even if the
                // TV becomes visible before Core recovers.
                await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
                if (!OwnsProbe()) return;
                ct.ThrowIfCancellationRequested();
                var recovered = await PlayniteClient.Current.ReadConnectedTvTopologyAsync(observationCore, OwnsProbe, ct);
                if (!OwnsProbe()) return;
                ct.ThrowIfCancellationRequested();
                _tvConnectionGate.Observe(true, SettingsStore.Current.Data.ConsoleTvs, recovered, canLaunch: false);
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
            if (!OwnsProbe()) return;
            GamingDisplaySnapshotDto? latest = await PlayniteClient.Current.ReadConnectedTvTopologyAsync(observationCore, OwnsProbe, ct);
            if (!OwnsProbe()) return;
            request = _tvConnectionGate.Observe(true, SettingsStore.Current.Data.ConsoleTvs, latest,
                allowLaunch && CanLaunchForTvConnection(), confirmFirstRead: request);
            // The read-only baseline/removal pass may confirm absence, but never launches.
            if (!allowLaunch) return;

            // Windows can signal an attachment before Core's inventory includes it.
            // If it appeared only on the second read, let that same ticket confirm
            // this witness once without waiting for another Windows notification.
            if (request == null && _tvConnectionGate.HasPendingFirstAppearance && CanLaunchForTvConnection())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
                if (!OwnsProbe()) return;
                latest = await PlayniteClient.Current.ReadConnectedTvTopologyAsync(observationCore, OwnsProbe, ct);
                if (!OwnsProbe()) return;
                request = _tvConnectionGate.Observe(true, SettingsStore.Current.Data.ConsoleTvs, latest,
                    CanLaunchForTvConnection());
            }

            if (request == null || !CanLaunchForTvConnection() || !PlayniteTvConnectionGate.Matches(latest, request)) return;

            var dispatchCore = observationCore;
            _consoleRoutingInProgress = true;
            _tvAutomaticDispatchActive = true;
            try
            {
                // The normal handoff handles return, without a legacy launch fallback.
                await TryStartPlayniteConsoleAsync(automaticTv: request, cancellationToken: ct, ownsAutomaticTv: OwnsProbe,
                    reviewedAutomaticTvCore: dispatchCore);
            }
            finally
            {
                _tvAutomaticDispatchActive = false;
                _consoleRoutingInProgress = false;
                // Only the already-running Core may supply the passive baseline.
                // A failed or retired launch is never a reason to start Core again.
                if (dispatchCore is not null && _tvConnectionWatcher != null && _tvInitialEnumerationCompleted && !App.IsShuttingDown)
                    QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ReadOnlyBaseline, postDispatchCore: dispatchCore);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Write("Playnite TV connection check failed: " + ex.GetType().Name); }
        finally
        {
            if (ReferenceEquals(_tvConnectionProbe, ticket))
            {
                _tvConnectionProbe = null;
                _probeStartupAbsence = null;
                _tvProbeMayLaunch = false;
                TvConnectionObservationChanged?.Invoke();
            }
            ticket.Dispose();
        }
    }

    private bool AutomaticTvLaunchAllowed() => SettingsStore.Current.Data.ConsoleStartOnTvConnection
        && !App.IsShuttingDown && !CorporateMode.IsActive && !_playniteConsoleHandoffActive
        && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive();

    private bool CanLaunchForTvConnection() => !_consoleRoutingInProgress && AutomaticTvLaunchAllowed();

    private bool MayLaunchForSelectedTv(PlayniteConnectedTvLaunchRequest target, CancellationToken ct) =>
        !ct.IsCancellationRequested && AutomaticTvLaunchAllowed()
        && ConsoleTvRegistry.Sanitize(SettingsStore.Current.Data.ConsoleTvs).Any(t => t.Selected
            && string.Equals(t.StableId, target.StableDisplayId, StringComparison.OrdinalIgnoreCase));

    internal void StopPlayniteTvConnectionObserver()
    {
        if (_tvConnectionObserverStarted)
        {
            SettingsStore.Current.Changed -= OnTvConnectionSettingsChanged;
            SettingsStore.Current.CommittedTvConnectionChanged -= OnCommittedTvConnectionChanged;
        }
        _tvConnectionObserverStarted = false;
        _pendingStartupTvAbsence = null;
        _tvFailedSelectionKey = null;
        ReleasePlayniteTvConnectionWatcher();
    }

    private void ReleasePlayniteTvConnectionWatcher(bool stopNative = true)
    {
        RetireExplicitTvBaselineCheck();
        _tvConnectionProbe?.Cancel();
        _tvConnectionProbe = null;
        _probeStartupAbsence = null;
        _tvProbeMayLaunch = false;
        _tvInitialEnumerationCompleted = false;
        _initialWatcherAbsence = null;
        _tvConnectionSelectionKey = null;
        _tvConnectionBaselineCore = null;
        _armedTvConnection = null;
        _tvConnectionGate.Reset();
        if (_tvConnectionWatcher is not { } watcher) return;
        _tvConnectionWatcher = null;
        watcher.EnumerationCompleted -= OnTvInitialEnumerationCompleted;
        watcher.Added -= OnTvDisplayAdded;
        watcher.Removed -= OnTvDisplayRemoved;
        watcher.Updated -= OnTvDisplayAdded;
        watcher.Stopped -= OnTvWatcherStopped;
        if (!stopNative) return;
        try { watcher.Stop(); }
        catch (Exception ex) { Log.Write("Playnite TV connection watcher could not stop: " + ex.GetType().Name); }
    }
}
