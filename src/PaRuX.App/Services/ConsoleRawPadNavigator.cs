using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Dispatching;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

namespace PaRuX.Services;

// One launcher/input surface as observed before dispatching an existing pad sample.
internal readonly record struct RawPadInteractionScope(object Launcher, int PageVisit, object WindowRoot,
    object FocusRoot, object? Popup)
{
    internal bool IsSame(RawPadInteractionScope other) => ReferenceEquals(Launcher, other.Launcher)
        && PageVisit == other.PageVisit && ReferenceEquals(WindowRoot, other.WindowRoot)
        && ReferenceEquals(FocusRoot, other.FocusRoot) && ReferenceEquals(Popup, other.Popup);
}

/// <summary>
/// Driverless navigation of Console/TV mode with a raw HID pad (for example a Stadia controller) that WinUI does not turn into
/// gamepad key events. Polls ONE connected non-XInput pad at about 60 Hz through <see cref="WindowsRawGamepadSource"/>, maps it
/// with the existing preset/mapper and raises <see cref="ConsoleNavigationAction"/> events. It never synthesises mouse or keyboard
/// input, never starts a virtual pad, never writes device configuration and never competes with a game: while Gaming mode or a
/// game is active it releases the pad and does not poll. Must be used on the UI thread.
/// </summary>
public sealed class ConsoleRawPadNavigator : IDisposable
{
    private const int ScanEveryTicks = 60;
    private const long RawReadRetryMilliseconds = 30_000;
    private const long RawUnavailableRetryMilliseconds = 1_000;
    // Match the existing Windows setup inventory bound, even for an injected source.
    private const int MaximumRawScanCandidates = 16;

    private readonly Func<bool> _gameActive;
    private readonly Func<IReadOnlyList<RawGamepadDeviceInfo>> _list;
    private readonly Func<string, IRawGamepadSource?> _open;
    private readonly Func<RawGamepadDeviceInfo, (PadMapping? Mapping, string Source)> _resolveMapping;
    private readonly Func<long> _clock;
    private readonly RawPadEdgeTranslator _translator = new();
    private DispatcherQueueTimer? _timer;
    private Func<bool>? _busy;
    private IRawGamepadSource? _source;
    private string? _sourceId;
    private readonly Dictionary<string, (long At, long RetryMs)> _rawReadFailures = new(StringComparer.Ordinal);
    private PadMapping? _mapping;
    private int _ticksToScan;
    private bool _suspendedLogged;
    // Every XInput slot is read independently (its own edge state), so any number of Xbox-class pads can navigate at once and a pad
    // plugged in after the window opened is picked up without waiting for the raw pad to disappear.
    private readonly bool[] _xinputConnected = new bool[4];
    private readonly RawPadEdgeTranslator[] _xinputTranslators = { new(), new(), new(), new() };
    private int _xinputScanTicks;
    private bool _winUiKeysSeen;
    private long _observationRevision;
    private readonly record struct PollVisit(DispatcherQueueTimer? Timer, long Revision);

    private PollVisit CurrentVisit() => new(_timer, _observationRevision);

    private bool IsCurrentVisit(PollVisit visit) =>
        ReferenceEquals(visit.Timer, _timer) && visit.Revision == _observationRevision;

    /// <summary>
    /// Called by the window when WinUI itself delivers a gamepad navigation key (an Xbox-class pad it handles natively). From then on
    /// this navigator stays quiet for the current launcher visit, so a press never moves the focus twice.
    /// </summary>
    public void NoteWinUiGamepadKeysSeen()
    {
        if (_winUiKeysSeen) return;
        _winUiKeysSeen = true;
        _observationRevision++;
        Release();
        Log.Write("ConsoleRawPad: WinUI delivers gamepad keys itself; direct pad reading stays off for this launcher visit.");
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct XInputGamepad { public ushort Buttons; public byte LeftTrigger, RightTrigger; public short LeftX, LeftY, RightX, RightY; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct XInputState { public uint PacketNumber; public XInputGamepad Gamepad; }

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(uint userIndex, out XInputState state);

    /// <summary>True while a dialog, flyout, drop-down or the on-screen keyboard is open: B and the directions then stay available.</summary>
    public Func<bool>? OverlayOpen { get; set; }

    private bool OverlayOpenNow()
    {
        try { return OverlayOpen?.Invoke() ?? false; } catch (Exception) { return false; }
    }

    public event Action<ConsoleNavigationAction>? ActionRaised;
    public event Action? AcceptRequested;
    /// <summary>A gamepad virtual key meant for the open on-screen keyboard (X, Y, Start, shoulders, triggers).</summary>
    public event Action<int>? PadKeyRaised;

    public ConsoleRawPadNavigator() : this(null, null, null, null, null) { }

    /// <summary>Everything is injectable: the mapping resolver in particular, because the Stadia preset is unverified on hardware.</summary>
    public ConsoleRawPadNavigator(
        Func<bool>? gameActive,
        Func<IReadOnlyList<RawGamepadDeviceInfo>>? list,
        Func<string, IRawGamepadSource?>? open,
        Func<RawGamepadDeviceInfo, (PadMapping? Mapping, string Source)>? resolveMapping,
        Func<long>? clock)
    {
        _gameActive = gameActive ?? DefaultGameActive;
        _list = list ?? WindowsRawGamepadSource.ListDevices;
        _open = open ?? (id => WindowsRawGamepadSource.TryOpen(id));
        _resolveMapping = resolveMapping ?? DefaultResolve;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    public bool IsRunning => _timer is not null;
    public bool HasPad => _source is not null;

    /// <summary>
    /// Begins polling on <paramref name="queue"/>. <paramref name="isBusyOrGameActive"/> returns true while a command or dialog is
    /// active (only Accept and directional moves then pass, per <see cref="ConsoleNavigationPolicy"/>). A running game is detected
    /// independently and suspends polling entirely.
    /// </summary>
    public void Start(DispatcherQueue queue, Func<bool> isBusyOrGameActive)
    {
        if (_timer is not null) return;
        // MainWindow retains the navigator, not the previous launcher's input arbitration.
        _winUiKeysSeen = false;
        _rawReadFailures.Clear();
        _busy = isBusyOrGameActive;
        _ticksToScan = 0;
        _timer = queue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.IsRepeating = true;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    private void ResetXInput()
    {
        for (int i = 0; i < 4; i++) { _xinputConnected[i] = false; _xinputTranslators[i].Reset(); }
        _xinputScanTicks = 0;
    }

    /// <summary>Foreground ownership is supplied by the exact launcher window.</summary>
    public Func<bool>? LauncherIsForeground { private get; set; }
    internal Func<RawPadInteractionScope?>? LauncherInteractionScope { private get; set; }

    private bool OwnsForeground()
    {
        try { return LauncherIsForeground?.Invoke() ?? false; }
        catch (Exception) { return false; }
    }

    /// <summary>End any observed hold before a different desktop surface can consume the pad.</summary>
    public void SuspendObservation()
    {
        _observationRevision++;
        ResetXInput();
        Release();
        _ticksToScan = 0;
    }

    public void Stop()
    {
        _observationRevision++;
        ResetXInput();
        if (_timer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnTick;
            _timer = null;
        }
        Release();
        _busy = null;
    }

    public void Dispose() => Stop();

    private DateTime _lastTickErrorUtc, _lastHandlerErrorUtc;

    /// <summary>Raises one event; a failing handler (UI code) is logged (at most every 10 s) and never stops the polling loop.</summary>
    private void Dispatch(RawPadNavigationEvent e)
    {
        try
        {
            if (e.PadKey != 0) PadKeyRaised?.Invoke(e.PadKey);
            else if (e.IsAccept) AcceptRequested?.Invoke();
            else ActionRaised?.Invoke(e.Action);
        }
        catch (Exception ex)
        {
            if (DateTime.UtcNow - _lastHandlerErrorUtc > TimeSpan.FromSeconds(10))
            {
                _lastHandlerErrorUtc = DateTime.UtcNow;
                Log.Write("ConsoleRawPad: handling " + (e.IsAccept ? "Accept" : e.Action.ToString()) + " failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (!ReferenceEquals(sender, _timer)) return;
        PollVisit visit = CurrentVisit();
        try { Poll(); }
        catch (Exception ex)
        {
            if (!IsCurrentVisit(visit)) return;
            // One misbehaving device must never stop navigation (or the timer): drop the raw pad, keep reading the others.
            if (DateTime.UtcNow - _lastTickErrorUtc > TimeSpan.FromSeconds(30))
            {
                _lastTickErrorUtc = DateTime.UtcNow;
                Log.Write("ConsoleRawPad: poll failed and the raw pad was released: " + ex.GetType().Name + ": " + ex.Message);
            }
            Release();
            _ticksToScan = ScanEveryTicks * 30;   // a pad that throws on read (seen with a Bluetooth 8BitDo) is retried every ~30 s, not every second
        }
    }

    /// <summary>One poll step (internal so a test can drive it without a dispatcher).</summary>
    internal void Poll()
    {
        PollVisit visit = CurrentVisit();
        bool foreground = OwnsForeground();
        if (!IsCurrentVisit(visit)) return;
        if (!foreground)
        {
            SuspendObservation();
            return;
        }
        bool gameActive = SafeGameActive();
        if (!IsCurrentVisit(visit)) return;
        if (gameActive)
        {
            if (!_suspendedLogged) { Log.Write("ConsoleRawPad: suspended, a game or Gaming mode is active."); _suspendedLogged = true; }
            Release();
            ResetXInput();
            return;
        }
        _suspendedLogged = false;
        if (_winUiKeysSeen) return;

        // Any pad Windows exposes as an XInput gamepad (a real Xbox pad, DS4Windows/Steam Input output, or a pad forwarded to a virtual
        // Xbox pad) is read directly: a WinUI 3 desktop window does not turn it into navigation keys on its own. Connected slots are
        // read every tick; disconnected slots are probed about once a second (probing an empty slot every frame is slow).
        if (!PollXInputSlots(visit)) return;

        // A pad Windows already exposes as XInput (including a Stadia/other pad forwarded to a virtual Xbox pad) is THE navigation pad:
        // the physical raw device it comes from stays unread, otherwise one press would move the focus twice.
        if (_xinputConnected.Any(c => c))
        {
            if (_source is not null) Release();
            return;
        }

        if (_source is null)
        {
            if (_ticksToScan-- > 0) return;
            _ticksToScan = ScanEveryTicks;
            TryConnect(visit);
            return;
        }

        IRawGamepadSource source = _source;
        PadMapping? mapping = _mapping;
        bool read, threw = false;
        RawGamepadState? state;
        try { read = source.TryRead(out state); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            read = false;
            state = null;
            threw = true;
        }
        if (!IsCurrentVisit(visit) || !ReferenceEquals(_source, source) || !ReferenceEquals(_mapping, mapping)) return;
        if (!read || state is null || mapping is null)
        {
            long failedAt = _clock();
            if (!IsCurrentVisit(visit) || !ReferenceEquals(_source, source) || !ReferenceEquals(_mapping, mapping)) return;
            if (_sourceId is { } id)
            {
                if (_rawReadFailures.Count >= MaximumRawScanCandidates)
                    _rawReadFailures.Remove(_rawReadFailures.MinBy(item => item.Value.At).Key);
                // WinRT reports missing or failed reads through false; keep its
                // ordinary reconnection delay short. The longer backoff applies
                // only to a reader that actually throws.
                _rawReadFailures[id] = (failedAt, threw ? RawReadRetryMilliseconds : RawUnavailableRetryMilliseconds);
            }
            Release();
            _ticksToScan = 0; // Check healthy siblings on the next tick.
            if (DateTime.UtcNow - _lastTickErrorUtc > TimeSpan.FromSeconds(30))
            {
                _lastTickErrorUtc = DateTime.UtcNow;
                Log.Write("ConsoleRawPad: the raw reader could not be sampled; other controllers remain eligible.");
            }
            return;
        }

        // WinRT axes are already normalized to -1..1. Discard the shared
        // raw-zero sleep sentinel, not a centered stick or a negative direction.
        if (PadFrameControls.IsAsleepFrame(state))
        {
            _translator.Reset();
            return;
        }

        bool busy;
        try { busy = _busy?.Invoke() ?? false; } catch (Exception) { busy = true; }
        Xbox360Report report = GenericPadMapper.Map(state, mapping);
        long now = _clock();
        bool overlay = OverlayOpenNow();
        if (!IsCurrentVisit(visit) || !ReferenceEquals(_source, source) || !ReferenceEquals(_mapping, mapping)) return;
        DispatchOwned(visit, _translator.Feed(report, now, busy, overlay));
    }

    private void TryConnect(PollVisit visit)
    {
        bool OwnsScan() => OwnsPoll(visit) && _source is null && !_xinputConnected.Any(c => c);
        if (!OwnsScan())
            return;

        RawGamepadDeviceInfo[] snapshot;
        try { snapshot = _list().Take(MaximumRawScanCandidates).ToArray(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return; }
        long now = _clock();
        if (!OwnsScan()) return;
        foreach (var failure in _rawReadFailures.Where(item =>
            now >= item.Value.At && now - item.Value.At >= item.Value.RetryMs).ToArray())
            _rawReadFailures.Remove(failure.Key);

        var identities = new HashSet<string>(StringComparer.Ordinal);
        var duplicate = new HashSet<string>(StringComparer.Ordinal);
        foreach (RawGamepadDeviceInfo device in snapshot)
            if (device is not null && !string.IsNullOrWhiteSpace(device.Id) && !identities.Add(device.Id))
                duplicate.Add(device.Id);

        bool mappedCandidate = false, refusedMapping = false, readFault = false;
        foreach (RawGamepadDeviceInfo pick in snapshot)
        {
            // Read only one raw device, but do not let an unmapped, busy,
            // or disconnected sibling starve an otherwise eligible one.
            if (pick is null || string.IsNullOrWhiteSpace(pick.Id) || duplicate.Contains(pick.Id)
                || _rawReadFailures.ContainsKey(pick.Id)
                || PadMappingPresets.IsXInputFamily(pick.VendorId, pick.ProductId))
                continue;
            if (!OwnsScan()) return;

            PadMapping? mapping;
            string source;
            IRawGamepadSource? opened;
            try
            {
                (mapping, source) = _resolveMapping(pick);
                if (!OwnsScan()) return;
                if (mapping is null || mapping.Validate() is not null)
                {
                    refusedMapping = true;
                    continue;
                }

                mappedCandidate = true;
                if (!OwnsScan()) return;
                opened = _open(pick.Id);
                if (opened is null || !string.Equals(opened.DeviceId, pick.Id, StringComparison.Ordinal)) continue;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Do not starve a healthy sibling; if nobody can be opened,
                // preserve the existing backoff for a throwing reader.
                readFault = true;
                continue;
            }

            if (!OwnsScan()) return;
            _mapping = mapping;
            _sourceId = pick.Id;
            _source = opened;
            _translator.Reset();
            Log.Write($"ConsoleRawPad: navigating with {Describe(pick)}; mapping source: {source}.");
            return;
        }

        if (!OwnsScan()) return;
        if (readFault)
        {
            _ticksToScan = ScanEveryTicks * 30;
        }
        else if (refusedMapping && !mappedCandidate)
        {
            Log.Write("ConsoleRawPad: no usable mapping in the observed raw controller list.");
            _ticksToScan = ScanEveryTicks * 10; // retain the unmapped-list backoff
        }
    }

    private bool PollXInputSlots(PollVisit visit)
    {
        bool probe = _xinputScanTicks-- <= 0;
        if (probe) _xinputScanTicks = ScanEveryTicks;
        bool busy;
        try { busy = _busy?.Invoke() ?? false; } catch (Exception) { busy = true; }
        for (int slot = 0; slot < 4; slot++)
        {
            if (!IsCurrentVisit(visit) || _winUiKeysSeen) return false;
            if (!_xinputConnected[slot] && !probe) continue;
            if (!OwnsForeground() || !IsCurrentVisit(visit)) return false;
            bool read = TryReadXInput(slot, out Xbox360Report report);
            if (!IsCurrentVisit(visit)) return false;
            if (!read)
            {
                if (_xinputConnected[slot])
                {
                    _xinputConnected[slot] = false;
                    _xinputTranslators[slot].Reset();
                    Log.Write("ConsoleRawPad: XInput pad in slot " + slot + " disappeared.");
                }
                continue;
            }
            if (!_xinputConnected[slot])
            {
                _xinputConnected[slot] = true;
                _xinputTranslators[slot].Reset();   // the first frame after connecting is only a baseline
                Log.Write("ConsoleRawPad: navigating with the XInput (Xbox-class) pad in slot " + slot + ".");
            }
            long now = _clock();
            bool overlay = OverlayOpenNow();
            if (!IsCurrentVisit(visit)) return false;
            if (!DispatchOwned(visit, _xinputTranslators[slot].Feed(report, now, busy, overlay))) return false;
        }
        return true;
    }

    private bool OwnsPoll(PollVisit visit) =>
        IsCurrentVisit(visit) && !_winUiKeysSeen && !SafeGameActive() && OwnsForeground() && IsCurrentVisit(visit);

    private bool DispatchOwned(PollVisit visit, IReadOnlyList<RawPadNavigationEvent> events)
    {
        if (events.Count == 0) return true;
        // A single sample is scoped to the interaction surface as well as
        // the launcher window. A can open another page or overlay before the
        // same sample's trailing B/direction is dispatched.
        var readScope = LauncherInteractionScope;
        RawPadInteractionScope? before = ReadScope();
        if (readScope is not null && before is null) return RetireBatch();
        foreach (RawPadNavigationEvent @event in events)
        {
            if (!OwnsPoll(visit)) return false;
            if (!OwnsSurface()) return RetireBatch();
            Dispatch(@event);
            if (!OwnsSurface()) return RetireBatch();
        }
        return OwnsPoll(visit);

        RawPadInteractionScope? ReadScope()
        {
            try { return readScope?.Invoke(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }

        bool OwnsSurface()
        {
            if (!IsCurrentVisit(visit) || !ReferenceEquals(readScope, LauncherInteractionScope)) return false;
            if (readScope is null) return true;
            return before is { } held && ReadScope() is { } current && held.IsSame(current)
                && IsCurrentVisit(visit) && ReferenceEquals(readScope, LauncherInteractionScope);
        }

        bool RetireBatch()
        {
            // An obsolete poll must not touch the state of a successor.
            // Keep the observed devices and their existing polling cadence,
            // but prime the next sample so held buttons cannot act again.
            if (IsCurrentVisit(visit))
            {
                _translator.Reset();
                foreach (var translator in _xinputTranslators) translator.Reset();
            }
            return false;
        }
    }

    // A user-triggered diagnostic samples only native return codes; it does not
    // use navigation edge state or interpret/dispatch the sampled button values.
    internal static string ObserveControllerConnections(Func<string, string, string> t)
    {
        if (!OperatingSystem.IsWindows())
            return PlayniteLauncherControllerObservation.DescribeBoth(null, null, t);
        return PlayniteLauncherControllerObservation.DescribeBoth(slot => XInputGetState((uint)slot, out _),
            () =>
            {
                var inventory = WindowsRawGamepadSource.ReadSetupInventory();
                return (inventory.Devices.Count, inventory.Complete);
            }, t);
    }

    // Setup already has the exact raw inventory used for its device list.
    // Reuse it instead of observing a second, possibly different snapshot.
    internal static string ObserveControllerConnections((int Count, bool Complete) raw,
        Func<string, string, string> t) =>
        PlayniteLauncherControllerObservation.DescribeBoth(
            OperatingSystem.IsWindows() ? slot => XInputGetState((uint)slot, out _) : null,
            () => raw, t);

    private static bool TryReadXInput(int slot, out Xbox360Report report)
    {
        report = default;
        try
        {
            if (XInputGetState((uint)slot, out XInputState st) != 0) return false;
            XInputGamepad g = st.Gamepad;
            report = new Xbox360Report(g.Buttons, g.LeftTrigger, g.RightTrigger, g.LeftX, g.LeftY, g.RightX, g.RightY);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    private void Release()
    {
        _source = null;
        _sourceId = null;
        _mapping = null;
        _translator.Reset();
    }

    private bool SafeGameActive()
    {
        try { return _gameActive(); } catch (Exception) { return true; }
    }

    private static bool DefaultGameActive() =>
        GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive();

    private static string Describe(RawGamepadDeviceInfo d) =>
        $"\"{d.Name}\" VID {d.VendorId:X4} PID {d.ProductId:X4} ({d.ButtonCount} buttons, {d.AxisCount} axes, {d.SwitchCount} hat)";

    private static (PadMapping? Mapping, string Source) DefaultResolve(RawGamepadDeviceInfo device)
    {
        // The owner's saved mapping for this exact device (read-only) wins; otherwise the built-in preset by VID/PID.
        try
        {
            PadMapping? saved = new RawPadMappingStore().Load(device.Id, out _);
            if (saved is not null) return (saved, "saved device mapping");
        }
        catch (Exception) { }
        PadMappingPreset? preset = PadMappingPresets.Find(device.VendorId, device.ProductId);
        if (preset is not null)
            return (preset.Mapping.Clone(), $"built-in preset '{preset.Id}' ({(preset.Verified ? "verified" : "UNVERIFIED on hardware")})");
        // Last resort: a conservative generic HID layout (UNVERIFIED), only for devices that look like a gamepad.
        if (GenericRawPadMapping.TryBuild(device.ButtonCount, device.AxisCount, device.SwitchCount, out PadMapping? generic, out string why) && generic is not null)
            return (generic, "generic fallback (UNVERIFIED for this model)");
        return (null, $"no saved mapping, no preset, and the generic fallback refused it: {why}");
    }
}

