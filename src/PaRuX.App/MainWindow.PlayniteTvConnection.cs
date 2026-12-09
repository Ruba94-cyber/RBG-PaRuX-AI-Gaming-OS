using System;
using System.Linq;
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

    internal void StartPlayniteTvConnectionObserver()
    {
        if (_tvConnectionObserverStarted || App.IsShuttingDown || CorporateMode.IsActive) return;
        _tvConnectionObserverStarted = true;
        SettingsStore.Current.Changed += OnTvConnectionSettingsChanged;
        ReconcilePlayniteTvConnectionObserver();
    }

    private void OnTvConnectionSettingsChanged(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(ReconcilePlayniteTvConnectionObserver);

    private void ReconcilePlayniteTvConnectionObserver()
    {
        if (!_tvConnectionObserverStarted || App.IsShuttingDown || CorporateMode.IsActive
            || !SettingsStore.Current.Data.ConsoleStartOnTvConnection)
        {
            ReleasePlayniteTvConnectionWatcher();
            return;
        }
        string[] selected = ConsoleTvRegistry.Sanitize(SettingsStore.Current.Data.ConsoleTvs)
            .Where(t => t.Selected && PlayniteTvConnectionGate.IsStrongDisplayId(t.StableId))
            .Select(t => t.StableId.ToUpperInvariant()).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        if (selected.Length == 0) { ReleasePlayniteTvConnectionWatcher(); return; }
        string key = string.Join('|', selected);
        if (_tvConnectionWatcher != null && string.Equals(key, _tvConnectionSelectionKey, StringComparison.Ordinal)) return;
        ReleasePlayniteTvConnectionWatcher();
        try
        {
            _tvConnectionSelectionKey = key;
            DisplayAreaWatcher watcher = DisplayArea.CreateWatcher();
            _tvConnectionWatcher = watcher;
            watcher.EnumerationCompleted += OnTvInitialEnumerationCompleted;
            watcher.Added += OnTvDisplayAdded;
            watcher.Removed += OnTvDisplayRemoved;
            watcher.Updated += OnTvDisplayAdded;
            watcher.Start();
        }
        catch (Exception ex)
        {
            ReleasePlayniteTvConnectionWatcher();
            Log.Write("Playnite TV connection watcher could not start: " + ex.GetType().Name);
        }
    }

    private void OnTvInitialEnumerationCompleted(DisplayAreaWatcher sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_tvConnectionWatcher != sender) return;
            _tvInitialEnumerationCompleted = true;
            QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ReadOnlyBaseline);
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

    private void QueuePlayniteTvProbe(PlayniteTvProbeTrigger trigger)
    {
        // Fullscreen itself can raise another display-change event. Do not cancel
        // or duplicate an already admitted automatic start because of that event.
        if (_tvAutomaticDispatchActive) return;
        var previous = _tvConnectionProbe;
        bool allowLaunch = PlayniteTvConnectionGate.CoalesceLaunchIntent(trigger,
            previous is { IsCancellationRequested: false } && _tvProbeMayLaunch);
        var ticket = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _tvConnectionProbe = ticket;
        _tvProbeMayLaunch = allowLaunch;
        previous?.Cancel();
        _ = ProbePlayniteTvConnectionAsync(ticket, allowLaunch);
    }

    private async Task ProbePlayniteTvConnectionAsync(CancellationTokenSource ticket, bool allowLaunch)
    {
        try
        {
            CancellationToken ct = ticket.Token;
            await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
            if (!TvProbeCurrent(ticket)) return;
            GamingDisplaySnapshotDto? first = await GamingCoreTopologyProvider.Provider.ReadAsync(ct);
            if (!TvProbeCurrent(ticket)) return;
            PlayniteConnectedTvLaunchRequest? request = _tvConnectionGate.Observe(true,
                SettingsStore.Current.Data.ConsoleTvs, first, allowLaunch && CanLaunchForTvConnection());
            if (first is not { Supported: true }) return;

            await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
            if (!TvProbeCurrent(ticket)) return;
            GamingDisplaySnapshotDto? second = await GamingCoreTopologyProvider.Provider.ReadAsync(ct);
            if (!TvProbeCurrent(ticket)) return;
            PlayniteConnectedTvLaunchRequest? confirmation = _tvConnectionGate.Observe(true,
                SettingsStore.Current.Data.ConsoleTvs, second, allowLaunch && CanLaunchForTvConnection());
            // The read-only baseline/removal pass may confirm absence, but never launches.
            if (!allowLaunch) return;
            request ??= confirmation;
            if (request == null || !CanLaunchForTvConnection() || !PlayniteTvConnectionGate.Matches(second, request)) return;

            _consoleRoutingInProgress = true;
            _tvAutomaticDispatchActive = true;
            try
            {
                // The normal handoff handles return, without a legacy launch fallback.
                await TryStartPlayniteConsoleAsync(automaticTv: request, cancellationToken: ct);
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

    private bool TvProbeCurrent(CancellationTokenSource ticket) => ReferenceEquals(_tvConnectionProbe, ticket)
        && !ticket.IsCancellationRequested && SettingsStore.Current.Data.ConsoleStartOnTvConnection
        && !App.IsShuttingDown && !CorporateMode.IsActive;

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
        ReleasePlayniteTvConnectionWatcher();
    }

    private void ReleasePlayniteTvConnectionWatcher()
    {
        _tvConnectionProbe?.Cancel();
        _tvConnectionProbe = null;
        _tvProbeMayLaunch = false;
        _tvInitialEnumerationCompleted = false;
        _tvConnectionSelectionKey = null;
        _tvConnectionGate.Reset();
        if (_tvConnectionWatcher is not { } watcher) return;
        _tvConnectionWatcher = null;
        watcher.EnumerationCompleted -= OnTvInitialEnumerationCompleted;
        watcher.Added -= OnTvDisplayAdded;
        watcher.Removed -= OnTvDisplayRemoved;
        watcher.Updated -= OnTvDisplayAdded;
        try { watcher.Stop(); }
        catch (Exception ex) { Log.Write("Playnite TV connection watcher could not stop: " + ex.GetType().Name); }
    }
}
