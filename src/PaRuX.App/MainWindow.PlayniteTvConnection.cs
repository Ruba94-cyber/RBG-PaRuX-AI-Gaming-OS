using System;
using System.Linq;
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
    private bool _tvProbeMayLaunch;
    private bool _tvConnectionObserverStarted;
    private bool _tvInitialEnumerationCompleted;
    private bool _tvAutomaticDispatchActive;
    private string? _tvConnectionSelectionKey;
    private string? _tvFailedSelectionKey;
    internal event Action? TvConnectionObservationChanged;

    private sealed record StartupTvAbsence(ConsoleStartupTvProbe.Result Review, long Started, DateTimeOffset Utc);
    private StartupTvAbsence? _pendingStartupTvAbsence, _initialWatcherAbsence;

    private void RememberStartupTvAbsence(ConsoleStartupTvProbe.Result review)
    {
        if (review is not { HasSelection: true, TvPresent: false, TvAbsenceConfirmed: true } ||
            !ConsoleStartupPreferenceStillEnabled(alwaysConsole: false) ||
            !SettingsStore.Current.Data.ConsoleStartOnTvConnection || _playniteConsoleHandoffActive ||
            App.IsShuttingDown || CorporateMode.IsActive ||
            review.StartupAbsenceStarted is not { } started ||
            !review.MatchesTvSelection(SettingsStore.Current.Data.ConsoleTvs))
            return;
        _pendingStartupTvAbsence = new(review, started.Monotonic, started.Utc);
    }

    internal void StartPlayniteTvConnectionObserver()
    {
        if (_tvConnectionObserverStarted || App.IsShuttingDown || CorporateMode.IsActive) return;
        _tvConnectionObserverStarted = true;
        SettingsStore.Current.Changed += OnTvConnectionSettingsChanged;
        var startupAbsence = _pendingStartupTvAbsence;
        _pendingStartupTvAbsence = null;
        ReconcilePlayniteTvConnectionObserverCore(startupAbsence);
    }

    private void OnTvConnectionSettingsChanged(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(ReconcilePlayniteTvConnectionObserver);

    private string? EligibleTvConnectionSelectionKey()
    {
        if (!_tvConnectionObserverStarted || App.IsShuttingDown || CorporateMode.IsActive
            || !SettingsStore.Current.Data.ConsoleStartOnTvConnection) return null;

        string[] selected = ConsoleTvRegistry.Sanitize(SettingsStore.Current.Data.ConsoleTvs)
            .Where(t => t.Selected && PlayniteTvConnectionGate.IsStrongDisplayId(t.StableId))
            .Select(t => t.StableId.ToUpperInvariant()).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        return selected.Length == 0 ? null : string.Join('|', selected);
    }

    internal bool CanRetryPlayniteTvConnectionObserver() =>
        _tvConnectionWatcher is null && _tvFailedSelectionKey is { } failed &&
        string.Equals(EligibleTvConnectionSelectionKey(), failed, StringComparison.Ordinal);

    internal void RetryPlayniteTvConnectionObserver()
    {
        if (!CanRetryPlayniteTvConnectionObserver() || _tvAutomaticDispatchActive) return;
        _tvFailedSelectionKey = null;
        ReconcilePlayniteTvConnectionObserver();
    }

    private void ReconcilePlayniteTvConnectionObserver() => ReconcilePlayniteTvConnectionObserverCore(null);

    private void ReconcilePlayniteTvConnectionObserverCore(StartupTvAbsence? startupAbsence)
    {
        string? key = EligibleTvConnectionSelectionKey();
        if (key is null)
        {
            _tvFailedSelectionKey = null;
            ReleasePlayniteTvConnectionWatcher();
            TvConnectionObservationChanged?.Invoke();
            return;
        }
        // Unrelated Settings saves must not make an interrupted watcher retry by itself.
        if (string.Equals(key, _tvFailedSelectionKey, StringComparison.Ordinal)) return;
        if (_tvConnectionWatcher != null && string.Equals(key, _tvConnectionSelectionKey, StringComparison.Ordinal)) return;
        _tvFailedSelectionKey = null;
        ReleasePlayniteTvConnectionWatcher();
        try
        {
            _tvConnectionSelectionKey = key;
            _initialWatcherAbsence = startupAbsence;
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
            Log.Write("Playnite TV connection watcher could not start: " + ex.GetType().Name);
        }
        TvConnectionObservationChanged?.Invoke();
    }

    private void OnTvWatcherStopped(DisplayAreaWatcher sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_tvConnectionWatcher != sender) return;
            string? stoppedKey = _tvConnectionSelectionKey;
            ReleasePlayniteTvConnectionWatcher(stopNative: false);
            if (stoppedKey is not null &&
                string.Equals(EligibleTvConnectionSelectionKey(), stoppedKey, StringComparison.Ordinal))
                _tvFailedSelectionKey = stoppedKey;
            TvConnectionObservationChanged?.Invoke();
        });

    private void OnTvInitialEnumerationCompleted(DisplayAreaWatcher sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_tvConnectionWatcher != sender || _tvInitialEnumerationCompleted) return;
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
            if (_tvConnectionWatcher == sender && _tvInitialEnumerationCompleted)
                QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ConnectionChanged);
        });

    private void OnTvDisplayRemoved(DisplayAreaWatcher sender, DisplayArea args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_tvConnectionWatcher == sender && _tvInitialEnumerationCompleted)
                QueuePlayniteTvProbe(PlayniteTvProbeTrigger.Removal);
        });

    private void QueuePlayniteTvProbe(PlayniteTvProbeTrigger trigger, bool retryUnavailableInitialBaseline = false,
        StartupTvAbsence? startupAbsence = null)
    {
        // Fullscreen itself can raise another display-change event. Do not cancel
        // or duplicate an already admitted automatic start because of that event.
        if (_tvAutomaticDispatchActive || _tvConnectionWatcher is not { } watcher
            || _tvConnectionSelectionKey is not { } selection
            || !string.Equals(selection, EligibleTvConnectionSelectionKey(), StringComparison.Ordinal)) return;
        var previous = _tvConnectionProbe;
        bool allowLaunch = PlayniteTvConnectionGate.CoalesceLaunchIntent(trigger,
            previous is { IsCancellationRequested: false } && _tvProbeMayLaunch);
        var ticket = new CancellationTokenSource(PlayniteTvConnectionGate.ObservationWindow);
        _tvConnectionProbe = ticket;
        _tvProbeMayLaunch = allowLaunch;
        previous?.Cancel();
        _ = ProbePlayniteTvConnectionAsync(ticket, allowLaunch, new PlayniteTvProbeBinding(watcher, ticket, selection),
            retryUnavailableInitialBaseline, startupAbsence);
    }

    private async Task ProbePlayniteTvConnectionAsync(CancellationTokenSource ticket, bool allowLaunch,
        PlayniteTvProbeBinding binding, bool retryUnavailableInitialBaseline, StartupTvAbsence? startupAbsence)
    {
        bool startupBridgeAdmitted = false;
        bool OwnsProbe() => binding.IsCurrent(_tvConnectionWatcher, _tvConnectionProbe,
            _tvConnectionSelectionKey, EligibleTvConnectionSelectionKey())
            && (!startupBridgeAdmitted || startupAbsence is { } held
                && ConsoleStartupPreferenceStillEnabled(alwaysConsole: false)
                && PlayniteTvConnectionGate.IsStartupAbsenceFresh(
                    Stopwatch.GetElapsedTime(held.Started), DateTimeOffset.UtcNow - held.Utc));
        try
        {
            CancellationToken ct = ticket.Token;
            await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
            if (!OwnsProbe()) return;
            GamingDisplaySnapshotDto? first = await GamingCoreTopologyProvider.Provider.ReadAsync(ct);
            if (!OwnsProbe()) return;
            // This ticket alone can bridge the end of boot to initial enumeration.
            // A stale/unknown/replaced observation falls back to the read-only baseline.
            if (!allowLaunch && first is { Supported: true, InventoryIncomplete: false } && startupAbsence is { } absence &&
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
                var recovered = await GamingOrchestratorClient.Current.ReadRunningDisplayTopologyAsync(ct);
                if (!OwnsProbe()) return;
                ct.ThrowIfCancellationRequested();
                _tvConnectionGate.Observe(true, SettingsStore.Current.Data.ConsoleTvs, recovered, canLaunch: false);
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
            if (!OwnsProbe()) return;
            GamingDisplaySnapshotDto? latest = await GamingCoreTopologyProvider.Provider.ReadAsync(ct);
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
                latest = await GamingCoreTopologyProvider.Provider.ReadAsync(ct);
                if (!OwnsProbe()) return;
                request = _tvConnectionGate.Observe(true, SettingsStore.Current.Data.ConsoleTvs, latest,
                    CanLaunchForTvConnection());
            }

            if (request == null || !CanLaunchForTvConnection() || !PlayniteTvConnectionGate.Matches(latest, request)) return;

            _consoleRoutingInProgress = true;
            _tvAutomaticDispatchActive = true;
            try
            {
                // The normal handoff handles return, without a legacy launch fallback.
                await TryStartPlayniteConsoleAsync(automaticTv: request, cancellationToken: ct, ownsAutomaticTv: OwnsProbe);
            }
            finally
            {
                _tvAutomaticDispatchActive = false;
                _consoleRoutingInProgress = false;
                // Resample without launching to consume any topology changes caused by
                // Playnite (or a new watcher armed while the launch was being acknowledged).
                if (_tvConnectionWatcher != null && _tvInitialEnumerationCompleted && !App.IsShuttingDown)
                    QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ReadOnlyBaseline);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Write("Playnite TV connection check failed: " + ex.GetType().Name); }
        finally
        {
            if (ReferenceEquals(_tvConnectionProbe, ticket))
            {
                _tvConnectionProbe = null;
                _tvProbeMayLaunch = false;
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
            SettingsStore.Current.Changed -= OnTvConnectionSettingsChanged;
        _tvConnectionObserverStarted = false;
        _pendingStartupTvAbsence = null;
        _tvFailedSelectionKey = null;
        ReleasePlayniteTvConnectionWatcher();
    }

    private void ReleasePlayniteTvConnectionWatcher(bool stopNative = true)
    {
        _tvConnectionProbe?.Cancel();
        _tvConnectionProbe = null;
        _tvProbeMayLaunch = false;
        _tvInitialEnumerationCompleted = false;
        _initialWatcherAbsence = null;
        _tvConnectionSelectionKey = null;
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
