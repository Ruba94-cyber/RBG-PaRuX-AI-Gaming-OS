using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

/// <summary>The physical pad the owner picked. Vendor/product and the number of connected pads with that identity feed
/// the fail-closed HID binding check; the device id is only used to open the reader and to look up mappings.</summary>
public sealed record PadDeviceIdentity(string DeviceId, string Name, ushort VendorId, ushort ProductId, int SameIdentityCount);

public sealed record PadIsolationOutcome(bool Success, string Message, string? InstancePath);

/// <summary>Double-input prevention, as the host provides it (the app talks to the Core's HidHide endpoints).</summary>
public interface IPadIsolation
{
    /// <summary>Hides the pad after PROVING the controller-to-HID binding. Must fail closed.</summary>
    Task<PadIsolationOutcome> IsolateAsync(PadDeviceIdentity device, CancellationToken ct);
    /// <summary>Live check that the pad is still hidden. Any failure must be reported as false.</summary>
    Task<bool> IsStillIsolatedAsync(string instancePath, CancellationToken ct);
}

public enum VirtualPadPhase { Idle, Starting, Running, PausedRemoved, Failed }

public sealed record VirtualPadServiceStatus(
    VirtualPadPhase Phase, string Message, bool CanRearm, string? GameId, PadMappingSource MappingSource,
    bool PhysicalPadHidden = true);

public sealed class VirtualPadServiceOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(8);
    public int MaxStartAttempts { get; init; } = 3;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(400);
    public TimeSpan IsolationRefresh { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>An isolation confirmation older than this no longer counts (fail closed if the checker stalls).</summary>
    public TimeSpan IsolationMaxAge { get; init; } = TimeSpan.FromSeconds(6);
    internal TimeProvider IsolationClock { get; init; } = TimeProvider.System;
}

/// <summary>
/// Owner-driven activation of one virtual Xbox pad for one physical pad. It never starts by itself: every start needs an
/// explicit call (the guided panel), the driver must be present, the pad must be isolated (hidden with consent and a
/// proven binding), and a mapping must exist. Stop and removal neutralise and unplug the virtual pad (through
/// <see cref="VirtualPadForwardingSession"/>); a returning pad only offers a re-arm. Game starts switch the mapping.
/// STATUS: logic fully auto-tested with fakes; NEEDS PHYSICAL HW (real pad, ViGEmBus, HidHide) for end-to-end proof.
/// </summary>
public sealed class VirtualPadForwardingService : IAsyncDisposable
{
    /// <summary>Appended to the running message when the physical pad is not hidden (the UI shows a localized equivalent).</summary>
    public const string UnhiddenWarning = " The physical pad is NOT hidden: some games may see both the physical and the virtual pad. Turning hiding on is recommended.";

    private readonly IVirtualControllerBackend _backend;
    private readonly Func<string, IRawGamepadSource?> _openSource;
    private readonly Func<(bool Present, string? Message)> _driverProbe;
    private readonly IPadIsolation _isolation;
    private readonly GamePadProfileStore _profiles;
    private readonly VirtualPadServiceOptions _options;
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly object _gate = new();

    private VirtualPadForwardingSession? _session;
    private IsolationMonitor? _monitor;
    private PadDeviceIdentity? _device;
    private string? _isolatedPath;
    private bool _unhidden;
    private string? _gameId;
    private string? _mappingFingerprint;
    private string _feelFingerprint = string.Empty;
    private readonly Func<string?, CancellationToken, Task<PaRuX.Contracts.GamingControllerProfile?>>? _feelResolver;
    private PadMappingSource _source = PadMappingSource.None;
    private VirtualPadPhase _phase = VirtualPadPhase.Idle;
    private string _message = "Not active.";
    private bool _rearmOffered;
    private bool _ownerStopPending;

    public VirtualPadForwardingService(IVirtualControllerBackend backend, Func<string, IRawGamepadSource?> openSource,
        Func<(bool Present, string? Message)> driverProbe, IPadIsolation isolation, GamePadProfileStore profiles,
        VirtualPadServiceOptions? options = null,
        Func<string?, CancellationToken, Task<PaRuX.Contracts.GamingControllerProfile?>>? feelResolver = null)
    {
        _feelResolver = feelResolver;
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _openSource = openSource ?? throw new ArgumentNullException(nameof(openSource));
        _driverProbe = driverProbe ?? throw new ArgumentNullException(nameof(driverProbe));
        _isolation = isolation ?? throw new ArgumentNullException(nameof(isolation));
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _options = options ?? new VirtualPadServiceOptions();
    }

    public VirtualPadServiceStatus Status
    {
        get
        {
            lock (_gate)
            {
                // A worker that ended by itself (pad unplugged, isolation lost, I/O fault) must not read as "running".
                if (!_ownerStopPending && _phase == VirtualPadPhase.Running && _session is { } s && !s.Status.Running)
                {
                    string end = s.Status.Message;
                    if (end.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
                    {
                        _phase = VirtualPadPhase.PausedRemoved;
                        _message = "Controller disconnected; the virtual pad was neutralised and removed. Reconnect it and re-arm.";
                    }
                    else
                    {
                        _phase = VirtualPadPhase.Failed;
                        _message = end;
                    }
                }
                string message = _ownerStopPending && _session?.Status.Running == false
                    ? "The worker exited. Press Stop again to confirm cleanup before starting forwarding."
                    : _message;
                return new(_phase, message,
                    !_ownerStopPending && _phase == VirtualPadPhase.PausedRemoved && _rearmOffered, _gameId, _source, !_unhidden);
            }
        }
    }

    public bool CanTrackNewGameSession
    {
        get { lock (_gate) return !_ownerStopPending; }
    }

    private void Set(VirtualPadPhase phase, string message)
    {
        lock (_gate) { _phase = phase; _message = message; }
    }

    // ------------------------------------------------------------------ start / stop

    /// <param name="consentToHide">Explicit owner consent to hide the physical pad (HidHide). Without it nothing starts,
    /// because forwarding next to a visible physical pad would double every input, unless <paramref name="allowUnhidden"/> is set.</param>
    /// <param name="allowUnhidden">The owner chose to forward WITHOUT hiding the physical pad (HidHide is not needed at all):
    /// nothing is hidden, and some games may see both the physical and the virtual pad. Ignored when consent to hide is given.</param>
    public async Task<VirtualPadServiceStatus> StartAsync(PadDeviceIdentity device, bool consentToHide, string? gameId,
        CancellationToken ct = default, bool allowUnhidden = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        // A cancelled request that never acquired the operation gate has not
        // acquired any ownership. Leave an existing session and its status intact.
        if (ct.IsCancellationRequested) return Status with { Message = "Start cancelled." };
        try { await _op.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { return Status with { Message = "Start cancelled." }; }
        try
        {
            if (ct.IsCancellationRequested) return Status with { Message = "Start cancelled." };
            lock (_gate)
                if (_ownerStopPending) return Status with { Message = "Confirm the previous Stop before starting forwarding." };
            if (Status.Phase is VirtualPadPhase.Running or VirtualPadPhase.Starting)
                return Status with { Message = "Stop the current forwarding first." };
            if (await TearDownAsync(ct).ConfigureAwait(false) is { Running: true } stuck)
            {
                Set(VirtualPadPhase.Failed, stuck.Message);
                return Status;
            }
            Set(VirtualPadPhase.Starting, "Starting.");

            var (present, driverMessage) = SafeProbe();
            if (!present)
            {
                Set(VirtualPadPhase.Failed, driverMessage ??
                    "The virtual controller driver (ViGEmBus) is not installed. PaRuX never installs it; get it from its official project page and install it yourself.");
                return Status;
            }

            ResolvedPadMapping resolved = _profiles.Resolve(device.DeviceId, gameId);
            if (resolved.Mapping is null)
            {
                Set(VirtualPadPhase.Failed, resolved.Error ?? "Save a mapping for this controller first.");
                return Status;
            }

            string? path = _isolatedPath is not null && SameDevice(_device, device) ? _isolatedPath : null;
            if (path is null || !await SafeIsolatedAsync(path, ct).ConfigureAwait(false))
            {
                path = null;
                if (!consentToHide && allowUnhidden)
                {
                    lock (_gate) { _device = device; _isolatedPath = null; _unhidden = true; _gameId = gameId; }
                    return await LaunchAsync(device, null, resolved, ct).ConfigureAwait(false);
                }
                if (!consentToHide)
                {
                    Set(VirtualPadPhase.Failed,
                        "The physical controller must be hidden from games first (otherwise every input is doubled). Consent to hide it, or use a setup that already ignores it.");
                    return Status;
                }
                PadIsolationOutcome outcome;
                try { outcome = await _isolation.IsolateAsync(device, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { outcome = new(false, "The isolation step failed unexpectedly.", null); }
                if (!outcome.Success || outcome.InstancePath is null)
                {
                    Set(VirtualPadPhase.Failed, outcome.Message);
                    return Status;
                }
                path = outcome.InstancePath;
            }

            lock (_gate) { _device = device; _isolatedPath = path; _unhidden = false; _gameId = gameId; }
            return await LaunchAsync(device, path, resolved, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TearDownAsync().ConfigureAwait(false);
            Set(VirtualPadPhase.Idle, "Start cancelled.");
            return Status;
        }
        finally { _op.Release(); }
    }

    private async Task<VirtualPadServiceStatus> LaunchAsync(PadDeviceIdentity device, string? isolatedPath,
        ResolvedPadMapping resolved, CancellationToken ct)
    {
        // Resolved before the source and monitor are opened, so a cancellation here has nothing to dispose.
        string? feelGame;
        lock (_gate) feelGame = _gameId;
        (_, PaRuX.Contracts.GamingControllerProfile? feel) = await ResolveFeelAsync(feelGame, ct).ConfigureAwait(false);
        return await LaunchWithFeelAsync(device, isolatedPath, resolved, feel, ct).ConfigureAwait(false);
    }

    private async Task<VirtualPadServiceStatus> LaunchWithFeelAsync(PadDeviceIdentity device, string? isolatedPath,
        ResolvedPadMapping resolved, PaRuX.Contracts.GamingControllerProfile? feel, CancellationToken ct,
        IRawGamepadSource? admittedSource = null)
    {
        IRawGamepadSource? source = admittedSource ?? SafeOpen(device.DeviceId);
        if (source is null)
        {
            Set(VirtualPadPhase.Failed, "The physical controller is not available.");
            return Status;
        }

        IsolationMonitor? monitor = null;
        try
        {
            // Hiding off: no monitor, the session's isolation gate is always open (nothing was hidden, so nothing can be lost).
            if (isolatedPath is not null)
            {
                monitor = new IsolationMonitor(_isolation, isolatedPath, _options);
                if (!await monitor.PrimeAsync(ct).ConfigureAwait(false))
                {
                    Set(VirtualPadPhase.Failed, "Physical input isolation was not confirmed.");
                    return Status;
                }
            }
            Func<bool> ready = monitor is null ? static () => true : monitor.IsReady;

            VirtualPadForwardingStatus started = new(false, "Not started.");
            VirtualPadForwardingSession? session = null;
            for (int attempt = 1; attempt <= Math.Max(1, _options.MaxStartAttempts); attempt++)
            {
                ct.ThrowIfCancellationRequested();
                session = new VirtualPadForwardingSession(_backend, source, ready);
                started = session.Start(resolved.Mapping!, _options.Interval, ct, feel);
                if (started.Running) break;
                await session.DisposeAsync().ConfigureAwait(false);
                session = null;
                if (!IsTransient(started.Message) || attempt == _options.MaxStartAttempts) break;
                await Task.Delay(_options.RetryDelay, ct).ConfigureAwait(false);
            }

            if (session is null)
            {
                Set(VirtualPadPhase.Failed, started.Message);
                return Status;
            }

            lock (_gate)
            {
                _session = session;
                _monitor = monitor;
                monitor = null; // Only the published session now owns the monitor.
                _mappingFingerprint = Fingerprint(resolved.Mapping!);
                _feelFingerprint = PadFeel.Fingerprint(feel);
                _rearmOffered = false;
                _phase = VirtualPadPhase.Running;
                DescribeRunningMappingLocked(resolved.Source, isolatedPath);
            }
            return Status;
        }
        finally
        {
            // Priming and retry delays can both be interrupted before the
            // service owns the monitor. Do not leave an orphan polling Windows.
            if (monitor is not null) await monitor.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Explicit owner stop. The virtual pad gets a neutral report and is unplugged by the session.</summary>
    public async Task<VirtualPadServiceStatus> StopAsync(CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            VirtualPadForwardingStatus? ended = await TearDownAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                _rearmOffered = false;
                _ownerStopPending = ended is { Running: true };
                if (_ownerStopPending)
                {
                    if (_phase != VirtualPadPhase.PausedRemoved) _phase = VirtualPadPhase.Running;
                    _message = ended!.Message;
                    // Report what this Stop confirmed, even if the worker completes
                    // just after the wait ended. A subsequent Stop can disarm it.
                    return new(_phase, _message, false, _gameId, _source, !_unhidden);
                }
            }
            Set(VirtualPadPhase.Idle, _unhidden
                    ? "Stopped. The virtual pad was neutralised and removed. Nothing was hidden, so there is nothing to restore."
                    : "Stopped. The virtual pad was neutralised and removed. The physical pad stays hidden until you restore visibility (after leaving Gaming).");
            return Status;
        }
        finally { _op.Release(); }
    }

    /// <returns>null or a stopped status when clean; a Running status when the worker did not stop in time (the session
    /// and its monitor are then KEPT so that no second pad is ever created next to a possibly live one).</returns>
    private async Task<VirtualPadForwardingStatus?> TearDownAsync(CancellationToken ct = default)
    {
        VirtualPadForwardingSession? session; IsolationMonitor? monitor;
        lock (_gate) { session = _session; monitor = _monitor; _session = null; _monitor = null; }
        VirtualPadForwardingStatus? ended = null;
        if (session is not null)
        {
            ended = await session.StopAsync(ct).ConfigureAwait(false);
            if (ended.Running)
            {
                lock (_gate) { _session = session; _monitor = monitor; }
                return ended;
            }
            await session.DisposeAsync().ConfigureAwait(false);
        }
        if (monitor is not null) await monitor.DisposeAsync().ConfigureAwait(false);
        return ended;
    }

    // ------------------------------------------------------------------ hot-plug

    /// <summary>Windows reported the pad as removed: neutralise, unplug the virtual pad, pause. Never keeps a ghost pad.</summary>
    public Task OnDeviceRemovedAsync(string deviceId) => OnDeviceRemovedAsync(deviceId, null);

    internal async Task OnDeviceRemovedAsync(string deviceId, Func<bool>? stillOwned)
    {
        await _op.WaitAsync().ConfigureAwait(false);
        try
        {
            if (stillOwned?.Invoke() == false || !IsActiveDevice(deviceId)) return;
            lock (_gate)
            {
                _rearmOffered = false;
                if (_ownerStopPending)
                {
                    _phase = VirtualPadPhase.PausedRemoved;
                    return; // A removal must neither replace nor restart a pending owner Stop.
                }
            }
            var ended = await TearDownAsync().ConfigureAwait(false);
            Set(VirtualPadPhase.PausedRemoved, ended is { Running: true }
                ? "Controller removed, but the virtual pad did not stop in time. Do not start another."
                : "Controller removed; the virtual pad was neutralised and removed. Reconnect it to re-arm.");
        }
        finally { _op.Release(); }
    }

    /// <summary>The pad came back: only OFFERS a re-arm; forwarding never resumes by itself.</summary>
    public Task OnDeviceAddedAsync(string deviceId) => OnDeviceAddedAsync(deviceId, null);

    internal async Task OnDeviceAddedAsync(string deviceId, Func<bool>? stillOwned)
    {
        // A fast reconnect can arrive while the removal path is neutralizing
        // the previous virtual pad. Wait for that transition before offering
        // manual re-arm; never create another pad from an Added event.
        await _op.WaitAsync().ConfigureAwait(false);
        try
        {
            if (stillOwned?.Invoke() == false) return;
            lock (_gate)
            {
                _ = Status; // lets a worker that already ended on its own become "paused" first
                if (_ownerStopPending || _phase != VirtualPadPhase.PausedRemoved || _device is null ||
                    !string.Equals(_device.DeviceId, deviceId, StringComparison.Ordinal)
                    || _session?.Status.Running == true) return;
                _rearmOffered = true;
                _message = "Controller is back. Press Re-arm to resume forwarding.";
            }
        }
        finally { _op.Release(); }
    }

    /// <summary>Explicit owner re-arm after a removal. Re-uses the earlier hiding only if it is still in place; it never
    /// hides anything by itself (no consent is assumed).</summary>
    public async Task<VirtualPadServiceStatus> RearmAsync(CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PadDeviceIdentity? device; string? path; string? game;
            lock (_gate)
            {
                _ = Status;
                if (_ownerStopPending || _phase != VirtualPadPhase.PausedRemoved || !_rearmOffered || _device is null || (_isolatedPath is null && !_unhidden))
                    return Status with { Message = "Nothing to re-arm." };
                device = _device; path = _isolatedPath; game = _gameId;
            }
            if (await TearDownAsync(ct).ConfigureAwait(false) is { Running: true } stuck)
            { Set(VirtualPadPhase.Failed, stuck.Message); return Status; }
            Set(VirtualPadPhase.Starting, "Re-arming.");
            var (present, driverMessage) = SafeProbe();
            if (!present) { Set(VirtualPadPhase.Failed, driverMessage ?? "The virtual controller driver is not available."); return Status; }
            if (path is not null && !await SafeIsolatedAsync(path, ct).ConfigureAwait(false))
            {
                Set(VirtualPadPhase.Failed, "The pad is no longer hidden from games. Start again from the guided steps and consent to hide it.");
                return Status;
            }
            ResolvedPadMapping resolved = _profiles.Resolve(device.DeviceId, game);
            if (resolved.Mapping is null) { Set(VirtualPadPhase.Failed, resolved.Error ?? "No mapping is saved for this controller."); return Status; }
            return await LaunchAsync(device, path, resolved, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TearDownAsync().ConfigureAwait(false);
            Set(VirtualPadPhase.PausedRemoved, "Re-arm cancelled.");
            return Status;
        }
        finally { _op.Release(); }
    }

    // ------------------------------------------------------------------ per-game profiles

    /// <summary>A game started: remember it and, if forwarding is active, switch to that game's profile (or the device
    /// mapping when it has none). Does nothing unless the owner already armed forwarding.</summary>
    public Task<VirtualPadServiceStatus> OnGameStartedAsync(string gameId, CancellationToken ct = default) =>
        SwitchGameAsync(string.IsNullOrWhiteSpace(gameId) ? null : gameId, ct);

    public Task<VirtualPadServiceStatus> OnGameStoppedAsync(CancellationToken ct = default) => SwitchGameAsync(null, ct);

    private async Task<VirtualPadServiceStatus> SwitchGameAsync(string? gameId, CancellationToken ct)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PadDeviceIdentity? device; string? path; VirtualPadPhase phase;
            lock (_gate)
            {
                if (_ownerStopPending) return Status;
                _gameId = gameId;
                device = _device; path = _isolatedPath; phase = _phase;
            }
            if (device is null || (path is null && !_unhidden)) return Status;
            ResolvedPadMapping resolved = _profiles.Resolve(device.DeviceId, gameId);
            if (phase == VirtualPadPhase.Running && Status.Phase == VirtualPadPhase.Running)
            {
                if (resolved.Mapping is null) return Status; // keep the working mapping rather than dropping input
                bool changed;
                (bool feelKnown, PaRuX.Contracts.GamingControllerProfile? feel) = await ResolveFeelAsync(gameId, ct).ConfigureAwait(false);
                // A failed lookup says nothing about the settings. Keep the
                // working pad even if the requested raw mapping differs.
                lock (_gate)
                {
                    if (_phase != VirtualPadPhase.Running) return Status;
                    if (!feelKnown)
                    {
                        _message = "The game settings could not be verified. Forwarding kept the current mapping." +
                            (path is null ? UnhiddenWarning : string.Empty);
                        return Status;
                    }
                    changed = Fingerprint(resolved.Mapping) != _mappingFingerprint ||
                        PadFeel.Fingerprint(feel) != _feelFingerprint;
                    // The selected mapping source may change even if the
                    // forwarded inputs do not. Don't reconnect a working pad.
                    if (!changed)
                        DescribeRunningMappingLocked(resolved.Source, path);
                }
                if (!changed) return Status;
                ct.ThrowIfCancellationRequested();
                // Do not unplug the working pad before its next source has been admitted.
                // This opens only the owner's exact existing raw controller; there is no auto-rearm.
                IRawGamepadSource? nextSource = SafeOpen(device.DeviceId);
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (_phase != VirtualPadPhase.Running) return Status;
                    if (nextSource is null || !string.Equals(nextSource.DeviceId, device.DeviceId, StringComparison.Ordinal))
                    {
                        _message = "The physical controller could not be reopened. Forwarding kept the current mapping."
                            + (path is null ? UnhiddenWarning : string.Empty);
                        return Status;
                    }
                }
                if (await TearDownAsync(ct).ConfigureAwait(false) is { Running: true } stuck)
                { Set(VirtualPadPhase.Failed, stuck.Message); return Status; }
                // Do not reopen the source or fetch a different profile after dropping the working pad.
                return await LaunchWithFeelAsync(device, path, resolved, feel, ct, nextSource).ConfigureAwait(false);
            }
            return Status;
        }
        finally { _op.Release(); }
    }

    // ------------------------------------------------------------------ helpers

    private void DescribeRunningMappingLocked(PadMappingSource source, string? isolatedPath)
    {
        _source = source;
        _message = source == PadMappingSource.GameProfile
            ? "Forwarding with the game profile."
            : "Forwarding with the controller mapping.";
        if (isolatedPath is null)
            _message += UnhiddenWarning;
    }

    private bool IsActiveDevice(string deviceId)
    {
        lock (_gate)
            return _device is not null && string.Equals(_device.DeviceId, deviceId, StringComparison.Ordinal) &&
                   _phase is VirtualPadPhase.Running or VirtualPadPhase.Starting or VirtualPadPhase.PausedRemoved or VirtualPadPhase.Failed;
    }

    private static bool SameDevice(PadDeviceIdentity? a, PadDeviceIdentity b) =>
        a is not null && string.Equals(a.DeviceId, b.DeviceId, StringComparison.Ordinal);

    private (bool Present, string? Message) SafeProbe()
    {
        try { return _driverProbe(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException
            or System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException)
        { return (false, "The virtual controller driver could not be checked."); }
    }

    private IRawGamepadSource? SafeOpen(string deviceId)
    {
        try { return _openSource(deviceId); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException
            or ObjectDisposedException or UnauthorizedAccessException) { return null; }
    }

    private async Task<bool> SafeIsolatedAsync(string path, CancellationToken ct)
    {
        try { return await _isolation.IsStillIsolatedAsync(path, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    /// <summary>Transient driver conditions worth a bounded retry; everything else (driver absent, isolation,
    /// unreadable pad, invalid mapping) is final.</summary>
    internal static bool IsTransient(string message) =>
        message.Contains("free slot", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("another program", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Stop the previous", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("could not be used", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the game's own verified feel, a known plain mapping, or unknown on read failure/expiry.</summary>
    private async Task<(bool Known, PaRuX.Contracts.GamingControllerProfile? Profile)> ResolveFeelAsync(string? gameId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_feelResolver is null || string.IsNullOrWhiteSpace(gameId)) return (true, null);
        try
        {
            // Ask a slow Core read to stop, and do not accept success from a
            // resolver that ignored cancellation and returned after the deadline.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            var feel = await _feelResolver(gameId, limit.Token).ConfigureAwait(false);
            limit.Token.ThrowIfCancellationRequested();
            return (true, feel);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // A cancellation-aware transport may report IO failure instead of
            // throwing OperationCanceledException. Caller cancellation still wins.
            ct.ThrowIfCancellationRequested();
            return (false, null);
        }
    }

    private static string Fingerprint(PadMapping mapping) => JsonSerializer.Serialize(mapping);

    public async ValueTask DisposeAsync()
    {
        await _op.WaitAsync().ConfigureAwait(false);
        try { await TearDownAsync().ConfigureAwait(false); }
        finally { _op.Release(); }
    }

    /// <summary>Keeps a fresh "isolated" confirmation for the session's synchronous gate; stale or failed means NOT ready.</summary>
    private sealed class IsolationMonitor : IAsyncDisposable
    {
        private readonly IPadIsolation _isolation;
        private readonly string _path;
        private readonly VirtualPadServiceOptions _options;
        private readonly CancellationTokenSource _cts = new();
        private long _okAtTicks = long.MinValue;
        private volatile bool _ok;
        private Task? _loop;

        public IsolationMonitor(IPadIsolation isolation, string path, VirtualPadServiceOptions options)
        { _isolation = isolation; _path = path; _options = options; }

        public bool IsReady()
        {
            if (!_ok) return false;
            TimeSpan age = _options.IsolationClock.GetElapsedTime(Interlocked.Read(ref _okAtTicks));
            return age >= TimeSpan.Zero && age < _options.IsolationMaxAge;
        }

        public async Task<bool> PrimeAsync(CancellationToken ct)
        {
            if (!await CheckAsync(ct).ConfigureAwait(false)) return false;
            _loop = Task.Run(RunAsync);
            return true;
        }

        private async Task<bool> CheckAsync(CancellationToken ct)
        {
            bool ok;
            try { ok = await _isolation.IsStillIsolatedAsync(_path, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { ok = false; }
            if (ok) Interlocked.Exchange(ref _okAtTicks, _options.IsolationClock.GetTimestamp());
            _ok = ok;
            return ok;
        }

        private async Task RunAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(_options.IsolationRefresh, _cts.Token).ConfigureAwait(false);
                    await CheckAsync(_cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _ok = false;
            _cts.Cancel();
            if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch (Exception) { } }
            _cts.Dispose();
        }
    }
}
