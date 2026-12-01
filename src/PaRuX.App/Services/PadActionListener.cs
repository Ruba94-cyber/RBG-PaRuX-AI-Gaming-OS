using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Dispatching;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

namespace PaRuX.Services;

/// <summary>
/// Hosts <see cref="PadActionPoller"/> on the UI dispatcher: reads the special buttons of connected pads without a driver, also while a
/// game runs (that is the point of the Guide button), at about 30 Hz while a needed pad is open and only about once a second while none
/// is. With no binding (or the setting off) and no Settings observer the timer is stopped: zero polling cost. Works from the raw device
/// even when PaRuX itself forwards the pad to a virtual Xbox pad. Never writes to a device and never injects input. UI thread only.
/// </summary>
public sealed class PadActionListener : IDisposable
{
    public static PadActionListener Current { get; } = new();

    private const int FastMs = 33;
    private const int SlowMs = 1000;

    private readonly PadActionPoller _poller;
    private DispatcherQueue? _queue;
    private DispatcherQueueTimer? _timer;
    private bool _fast;
    private bool _profileMonitoring;
    private PadControllerProfile _profile;
    private Func<PadControllerProfile>? _profileProvider;
    private DateTime _lastErrorUtc;
    // Desktop mouse (opt-in): one engine per settings snapshot, fed from the first connected XInput pad.
    private PadDesktopMouseEngine? _mouse;
    private PadDesktopMouseSettings? _mouseSettings;
    private readonly IPadMouseInjector _mouseInjector = new SendInputPadMouseInjector();
    private long _mouseLastTick;

    private PadActionListener()
    {
        _poller = new PadActionPoller(ListRaw, id => WindowsRawGamepadSource.TryOpen(id), ReadXInput, () => Environment.TickCount64);
        _poller.ActionFired += (binding, device) => ActionFired?.Invoke(binding, device);
    }

    /// <summary>Raised on the UI thread for each accepted press.</summary>
    public event Action<PadButtonBinding, string>? ActionFired;

    public bool IsRunning => _timer is not null;

    /// <summary>Changes the active action table without changing legacy settings.</summary>
    public void SetProfileProvider(Func<PadControllerProfile>? provider)
    {
        _profileProvider = provider;
        Reconfigure();
    }

    /// <summary>Settings > Controller buttons learn mode / live view. Setting it (or clearing it) restarts the polling as needed.</summary>
    public void SetObserver(Action<string, IReadOnlyCollection<string>>? observer)
    {
        _poller.Observer = observer;
        Reconfigure();
    }

    public void Start(DispatcherQueue queue)
    {
        _queue = queue;
        SettingsStore.Current.Changed -= OnSettingsChanged;
        SettingsStore.Current.Changed += OnSettingsChanged;
        Reconfigure();
    }

    public void Stop()
    {
        ReleaseMouse();
        _mouse = null;
        SettingsStore.Current.Changed -= OnSettingsChanged;
        StopTimer();
        _poller.CloseAll();
    }

    public void Dispose() => Stop();

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        try
        {
            if (_queue is { } q && !q.HasThreadAccess) q.TryEnqueue(Reconfigure); else Reconfigure();
        }
        catch (Exception) { }
    }

    /// <summary>Re-reads the saved bindings and starts or stops the timer accordingly.</summary>
    public void Reconfigure()
    {
        if (_queue is null) return;
        try
        {
            _profile = _profileProvider?.Invoke() ?? PadControllerProfile.Desktop;
            PadActionSettings pad = SettingsStore.Current.Data.PadActions;
            PadDesktopMouseSettings mouse = (pad.DesktopMouse ?? new PadDesktopMouseSettings()).Normalized();
            bool mouseOn = pad.Enabled && mouse.Enabled && _profile == PadControllerProfile.Desktop;
            // A profile or settings change releases anything the mouse engine still holds and re-arms it, so a button held
            // during the switch neither clicks nor stays pressed.
            ReleaseMouse();
            _mouseSettings = mouseOn ? mouse : null;
            _mouse = mouseOn ? new PadDesktopMouseEngine(mouse) : null;
            _mouseLastTick = Environment.TickCount64;
            IReadOnlyList<PadButtonBinding> bindings = pad.EffectiveBindingsFor(_profile);
            if (mouseOn) bindings = PadDesktopMouseReservations.WithoutMouseControls(bindings, mouse);
            _poller.SetBindings(bindings, pad.EffectiveHoldMs);
            _profileMonitoring = _profileProvider is not null
                && PadControllerProfileResolver.NeedsModeMonitoring(SettingsStore.Current.Data.PadActions);
            if (_poller.WantsToRun || _profileMonitoring || _mouse is not null) StartTimer(); else StopTimer();
        }
        catch (Exception ex) { Log.Write("PadActions: reconfigure failed: " + ex.GetType().Name + ": " + ex.Message); }
    }

    private void StartTimer()
    {
        if (_timer is null && _queue is not null)
        {
            _timer = _queue.CreateTimer();
            _timer.IsRepeating = true;
            _timer.Tick += OnTick;
            _fast = false;
            _timer.Interval = TimeSpan.FromMilliseconds(SlowMs);
            _timer.Start();
        }
    }

    private void StopTimer()
    {
        if (_timer is { } t)
        {
            t.Stop();
            t.Tick -= OnTick;
            _timer = null;
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            PadControllerProfile profile = _profileProvider?.Invoke() ?? PadControllerProfile.Desktop;
            if (profile != _profile)
            {
                // Reconfigure closes engines and establishes a baseline. Do not sample the
                // currently-held button in the same tick, or a mode transition could synthesize
                // an action from a button that was already down.
                Reconfigure();
                return;
            }
            _poller.Poll();
            bool mouseActive = StepMouse();
            if (!_poller.WantsToRun && !_profileMonitoring && _mouse is null) { StopTimer(); return; }
            bool fast = _poller.WantsFastTick || mouseActive;
            if (fast != _fast && _timer is not null)
            {
                _fast = fast;
                _timer.Interval = TimeSpan.FromMilliseconds(fast ? FastMs : SlowMs);
            }
        }
        catch (Exception ex)
        {
            if (DateTime.UtcNow - _lastErrorUtc > TimeSpan.FromSeconds(30))
            {
                _lastErrorUtc = DateTime.UtcNow;
                Log.Write("PadActions: poll failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    /// <summary>Moves/clicks/scrolls from the first connected XInput pad while the Desktop mouse is on. Paused (and every
    /// held button released) while a full-screen window is in front, so a game started outside PaRuX never gets a stray cursor.
    /// Returns true while a pad is driving the mouse, so the timer runs at the fast rate.</summary>
    private bool StepMouse()
    {
        if (_mouse is null) return false;
        long now = Environment.TickCount64;
        double elapsed = now - _mouseLastTick;
        _mouseLastTick = now;
        if (ForegroundWindowProbe.IsFullScreenForeground()) { ReleaseMouse(); return false; }
        Xbox360Report? report = null;
        for (int slot = 0; slot < 4 && report is null; slot++) report = ReadXInput(slot);
        if (report is not { } r) { ReleaseMouse(); return false; }
        IReadOnlyList<PadMouseOutput> outputs = _mouse.Step(r, elapsed);
        if (outputs.Count > 0) _mouseInjector.Apply(outputs);
        return true;
    }

    private void ReleaseMouse()
    {
        if (_mouse is null) return;
        try
        {
            IReadOnlyList<PadMouseOutput> release = _mouse.Rearm();
            if (release.Count > 0) _mouseInjector.Apply(release);
        }
        catch (Exception ex) { Log.Write("PadActions: mouse release failed: " + ex.GetType().Name); }
    }

    private static IReadOnlyList<PadDeviceInfo> ListRaw() =>
        WindowsRawGamepadSource.ListDevices().Select(d => new PadDeviceInfo(d.Id, d.Name, d.VendorId, d.ProductId)).ToList();

    // ---- XInput (named Xbox controls; the Guide button needs the undocumented XInputGetStateEx, ordinal 100) ----------------------
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct XInputGamepad { public ushort Buttons; public byte LeftTrigger, RightTrigger; public short LeftX, LeftY, RightX, RightY; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct XInputState { public uint PacketNumber; public XInputGamepad Gamepad; }

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "#100")]
    private static extern uint XInputGetStateEx(uint userIndex, out XInputState state);

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(uint userIndex, out XInputState state);

    private static bool _noStateEx;

    private static Xbox360Report? ReadXInput(int slot)
    {
        try
        {
            XInputState st;
            uint rc;
            if (_noStateEx) rc = XInputGetState((uint)slot, out st);
            else
            {
                try { rc = XInputGetStateEx((uint)slot, out st); }
                catch (EntryPointNotFoundException) { _noStateEx = true; rc = XInputGetState((uint)slot, out st); }
            }
            if (rc != 0) return null;
            XInputGamepad g = st.Gamepad;
            return new Xbox360Report(g.Buttons, g.LeftTrigger, g.RightTrigger, g.LeftX, g.LeftY, g.RightX, g.RightY);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
}
