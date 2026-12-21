using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using Windows.Gaming.Input;

namespace PaRuX.Services;

/// <summary>
/// Windows host of <see cref="VirtualPadForwardingService"/>: wires the real reader (RawGameController), the optional
/// ViGEmBus driver, the Core's HidHide isolation endpoints and RawGameController hot-plug events. Nothing is created
/// until the owner starts it from the guided panel; the hot-plug subscription exists only while forwarding is armed.
/// STATUS: auto-tested logic (service), host wiring NOT RUN against a real pad or driver (needs physical HW).
/// </summary>
internal sealed class VirtualPadActivationController
{
    public static VirtualPadActivationController Current { get; } = new();

    private readonly object _gate = new();
    private HotplugVisit? _hotplug;
    private readonly ManualGamePadSessionTracker _manualPadSessions;
    private CancellationTokenSource? _playniteWatch;

    public VirtualPadForwardingService Service { get; }
    public GamePadProfileStore Profiles { get; }
    public event Action? Changed;

    private VirtualPadActivationController()
    {
        Profiles = new GamePadProfileStore(new RawPadMappingStore());
        Service = new VirtualPadForwardingService(
            new ViGEmBusClient(),
            id => WindowsRawGamepadSource.TryOpen(id),
            ViGEmBusClient.ProbeDriver,
            new CoreIsolation(),
            Profiles,
            feelResolver: ResolveFeelAsync);
        _manualPadSessions = new(GamingOrchestratorClient.Current.ObserveManualPadSessionAsync,
            () => Service.Status.Phase is VirtualPadPhase.Running or VirtualPadPhase.PausedRemoved,
            ApplyOwnedGameProfileAsync, RestoreDefaultProfileAsync, mayBegin: () => Service.CanTrackNewGameSession);
    }

    // Library title key of the game each pad-profile game id belongs to (the controller feel is stored per title).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _titleKeys = new(StringComparer.Ordinal);

    /// <summary>Only a game's OWN controller settings are applied to forwarded input; games on the shared profile keep the mapping as saved.</summary>
    private async Task<GamingControllerProfile?> ResolveFeelAsync(string? gameId, CancellationToken ct)
    {
        if (gameId is null || !_titleKeys.TryGetValue(gameId, out string? titleKey)) return null;
        var result = await GamingOrchestratorClient.Current.ObserveGameControllerProfileAsync(titleKey, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The selected game's controller profile is temporarily unavailable.");
        return result.Source == "game" ? result.Profile : null;
    }

    public static (bool Present, string? Message) ProbeDriver() => ViGEmBusClient.ProbeDriver();

    public static PadDeviceIdentity IdentityFor(RawGamepadDeviceInfo info) => new(
        info.Id, info.Name, info.VendorId, info.ProductId,
        WindowsRawGamepadSource.CountMatchingLiveIdentity(info));

    /// <param name="allowUnhidden">The owner chose to forward with hiding OFF (HidHide is not needed then).</param>
    public async Task<VirtualPadServiceStatus> StartAsync(RawGamepadDeviceInfo device, bool consentToHide, string? gameId, bool allowUnhidden = false)
    {
        try
        {
            return await _manualPadSessions.RunOwnerActionAsync(async () =>
            {
                // A Start queued behind a successful Stop must subscribe after
                // that Stop retires its own listeners, not before.
                Subscribe(renewVisit: Service.CanTrackNewGameSession &&
                    Service.Status.Phase is not (VirtualPadPhase.Running or VirtualPadPhase.Starting));
                try
                {
                    return await Service.StartAsync(IdentityFor(device), consentToHide, gameId, default, allowUnhidden)
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (Service.Status.Phase is not (VirtualPadPhase.Running or VirtualPadPhase.PausedRemoved))
                        Unsubscribe();
                }
            }, () => Service.CanTrackNewGameSession
                && Service.Status.Phase is not (VirtualPadPhase.Running or VirtualPadPhase.Starting))
                .ConfigureAwait(false);
        }
        finally { Changed?.Invoke(); }
    }

    public async Task<VirtualPadServiceStatus> StopAsync()
    {
        try
        {
            return await _manualPadSessions.RunOwnerActionAsync(async () =>
            {
                VirtualPadServiceStatus result = await Service.StopAsync().ConfigureAwait(false);
                // Keep both the hot-plug listeners and Playnite observation
                // until this exact owner Stop confirms it disarmed the pad.
                if (result.Phase == VirtualPadPhase.Idle) Unsubscribe();
                return result;
            }, discardWatchAfter: result => result.Phase == VirtualPadPhase.Idle).ConfigureAwait(false);
        }
        finally { Changed?.Invoke(); }
    }

    public async Task<VirtualPadServiceStatus> RearmAsync()
    {
        VirtualPadServiceStatus status = await _manualPadSessions.RunOwnerActionAsync(() => Service.RearmAsync()).ConfigureAwait(false);
        Changed?.Invoke();
        return status;
    }

    /// <summary>Only a Core-owned verified manual session can switch an owner-armed mapping.</summary>
    public async Task NotifyGameStartedAsync(ManualGamePadSessionReceipt receipt)
    {
        try { await _manualPadSessions.BeginAsync(receipt).ConfigureAwait(false); }
        catch (Exception) { /* a profile switch must never break launching a game */ }
    }

    private async Task ApplyOwnedGameProfileAsync(ManualGamePadSessionReceipt receipt)
    {
        string id = receipt.Identity.GameId;
        if (_titleKeys.Count < 2000 || _titleKeys.ContainsKey(id)) _titleKeys[id] = receipt.TitleKey;
        await Service.OnGameStartedAsync(id).ConfigureAwait(false);
        Changed?.Invoke();
    }

    private async Task RestoreDefaultProfileAsync()
    {
        await Service.OnGameStoppedAsync().ConfigureAwait(false);
        Changed?.Invoke();
    }

    private void Subscribe(bool renewVisit)
    {
        lock (_gate)
        {
            if (_hotplug is { } previous)
            {
                if (!renewVisit) return;
                RetireHotplugLocked(previous);
            }
            var visit = new HotplugVisit(this);
            Volatile.Write(ref _hotplug, visit);
            RawGameController.RawGameControllerAdded += visit.OnAdded;
            RawGameController.RawGameControllerRemoved += visit.OnRemoved;
            if (_playniteWatch is null)
            {
                _playniteWatch = new CancellationTokenSource();
                _ = WatchPlayniteAsync(_playniteWatch);
            }
        }
    }

    private void Unsubscribe()
    {
        lock (_gate)
        {
            if (_hotplug is { } visit) RetireHotplugLocked(visit);
            var previous = _playniteWatch;
            _playniteWatch = null;
            previous?.Cancel();
        }
    }

    private void RetireHotplugLocked(HotplugVisit visit)
    {
        // WinRT can still invoke an already captured delegate after removal.
        Volatile.Write(ref _hotplug, null);
        RawGameController.RawGameControllerAdded -= visit.OnAdded;
        RawGameController.RawGameControllerRemoved -= visit.OnRemoved;
    }

    private async Task WatchPlayniteAsync(CancellationTokenSource watch)
    {
        try
        {
            await PlayniteArmedPadObserver.RunAsync(
                () => Service.Status.Phase is VirtualPadPhase.Running or VirtualPadPhase.PausedRemoved,
                async ct => (await PlayniteClient.Current.ObserveControllerSessionAsync(ct).ConfigureAwait(false))?.Session,
                _manualPadSessions.BeginAsync, watch.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_playniteWatch, watch)) _playniteWatch = null;
            }
            watch.Dispose();
        }
    }

    private sealed class HotplugVisit(VirtualPadActivationController owner)
    {
        private bool IsCurrent() => ReferenceEquals(Volatile.Read(ref owner._hotplug), this);

        internal async void OnAdded(object? sender, RawGameController controller)
        {
            try
            {
                if (!IsCurrent()) return;
                await owner.Service.OnDeviceAddedAsync(controller.NonRoamableId, IsCurrent).ConfigureAwait(false);
                NotifyIfCurrent();
            }
            catch (Exception) { }
        }

        internal async void OnRemoved(object? sender, RawGameController controller)
        {
            try
            {
                if (!IsCurrent()) return;
                await owner.Service.OnDeviceRemovedAsync(controller.NonRoamableId, IsCurrent).ConfigureAwait(false);
                NotifyIfCurrent();
            }
            catch (Exception) { /* the worker also ends by itself when the reader reports the pad gone */ }
        }

        private void NotifyIfCurrent()
        {
            lock (owner._gate)
                if (IsCurrent()) owner.Changed?.Invoke();
        }
    }

    private sealed class CoreIsolation : IPadIsolation
    {
        public async Task<PadIsolationOutcome> IsolateAsync(PadDeviceIdentity device, CancellationToken ct)
        {
            var result = await GamingOrchestratorClient.Current.IsolateVirtualPadAsync(new VirtualPadIsolateRequest(
                device.VendorId, device.ProductId, device.SameIdentityCount, true,
                Environment.ProcessPath ?? string.Empty), ct).ConfigureAwait(false);
            if (!result.Succeeded || result.Value is not { Success: true, InstancePath: { } path })
                return new(false, result.Error ?? result.Value?.Message ?? "The controller could not be hidden. Nothing was hidden.", null);
            return new(true, result.Value.Message, path);
        }

        public async Task<bool> IsStillIsolatedAsync(string instancePath, CancellationToken ct)
        {
            var result = await GamingOrchestratorClient.Current.GetVirtualPadIsolationAsync(instancePath, ct).ConfigureAwait(false);
            return result.Succeeded && result.Value is { Isolated: true };
        }
    }
}
