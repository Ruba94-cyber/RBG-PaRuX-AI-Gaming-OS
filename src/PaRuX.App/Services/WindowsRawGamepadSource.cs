using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using Windows.Gaming.Input;

namespace PaRuX.Services;

/// <summary>Read-only, on-demand Windows.Gaming.Input metadata; no persistent hardware scanner.</summary>
public sealed record RawGamepadDeviceInfo(string Id, string Name, ushort VendorId, ushort ProductId,
    int ButtonCount, int AxisCount, int SwitchCount);

/// <summary>
/// Real Windows reader for a specifically chosen RawGameController. Windows reports axes in 0..1;
/// the PaRuX virtual-pad mapper expects -1..1 for sticks. Analog triggers must therefore use
/// PadMapping.TriggerAxisIsSigned=true for this reader. Switch 0 is used as the hat when present.
/// This reader never starts a virtual pad and never changes device configuration.
/// </summary>
public sealed class WindowsRawGamepadSource : IRawGamepadSource
{
    private readonly RawGameController _device;
    private readonly bool[] _buttons;
    private readonly GameControllerSwitchPosition[] _switches;
    private readonly double[] _axes;

    private WindowsRawGamepadSource(RawGameController device)
    {
        _device = device;
        DeviceId = Canonical(device.NonRoamableId);
        _buttons = new bool[device.ButtonCount];
        _switches = new GameControllerSwitchPosition[device.SwitchCount];
        _axes = new double[device.AxisCount];
    }

    public string DeviceId { get; }

    // Diagnostics metadata from the same device/reading as the rendered samples.
    internal int AxisCount => _axes.Length;
    internal bool HasRawSwitch => _switches.Length > 0;
    internal int? FirstRawSwitchPosition
    {
        get
        {
            if (!HasRawSwitch) return null;
            var raw = _switches[0];
            if (raw == GameControllerSwitchPosition.Center) return -1;
            int position = Hat(raw);
            return position >= 0 ? position : null;
        }
    }

    /// <summary>One bounded metadata read from the same WinRT controller supplying raw samples. Never changes mappings.</summary>
    public IReadOnlyList<string?>? ReadButtonLabels(bool italian)
    {
        try
        {
            return ControllerLiveModel.LiveButtonLabels(_device.HardwareVendorId, _device.HardwareProductId,
                _buttons.Length, _axes.Length, _switches.Length, italian, index =>
                {
                    try { return _device.GetButtonLabel(index).ToString(); }
                    catch (Exception) { return null; }
                });
        }
        catch (Exception) { return null; }
    }

    /// <summary>True when Windows reports at least one force-feedback motor on this controller.</summary>
    public bool HasRumble
    {
        get { try { return _device.ForceFeedbackMotors.Count > 0; } catch (Exception) { return false; } }
    }

    private Windows.Gaming.Input.ForceFeedback.ConstantForceEffect? _rumble;
    private Windows.Gaming.Input.ForceFeedback.ForceFeedbackMotor? _motor;

    /// <summary>
    /// Vibrates the controller for about a quarter of a second at the strength of the stronger of the two XInput motors (a generic
    /// HID pad has one motor channel, so the two are merged). Strength 0 stops it. Best effort: a pad without a motor, or a failed
    /// effect load, simply does nothing; a game never fails because vibration did.
    /// </summary>
    public async System.Threading.Tasks.Task<bool> RumbleAsync(ushort low, ushort high)
    {
        try
        {
            _motor ??= _device.ForceFeedbackMotors.FirstOrDefault();
            if (_motor is null) return false;
            double strength = Math.Max(low, high) / 65535.0;
            if (strength <= 0)
            {
                _rumble?.Stop();
                return true;
            }
            _motor.MasterGain = Math.Clamp(strength, 0.0, 1.0);
            if (_rumble is null)
            {
                var effect = new Windows.Gaming.Input.ForceFeedback.ConstantForceEffect();
                effect.SetParameters(new System.Numerics.Vector3(1, 0, 0), TimeSpan.FromMilliseconds(250));
                var load = await _motor.LoadEffectAsync(effect);
                if (load != Windows.Gaming.Input.ForceFeedback.ForceFeedbackLoadEffectResult.Succeeded) return false;
                _rumble = effect;
            }
            _rumble.Start();
            return true;
        }
        catch (Exception) { return false; }
    }

    public static IReadOnlyList<RawGamepadDeviceInfo> ListDevices() => ReadSetupInventory().Devices;

    /// <summary>Retains verified positive observations without treating a stopped, bounded read as complete.</summary>
    internal static (IReadOnlyList<RawGamepadDeviceInfo> Devices, bool Complete) ReadSetupInventory()
    {
        var list = new List<RawGamepadDeviceInfo>();
        bool complete = true;
        try
        {
            foreach (RawGameController device in RawGameController.RawGameControllers)
            {
                if (list.Count >= 16) return (list, false);
                if (!Valid(device, out bool readFailed))
                {
                    complete &= !readFailed;
                    continue;
                }
                list.Add(new RawGamepadDeviceInfo(
                    Canonical(device.NonRoamableId), device.DisplayName, device.HardwareVendorId,
                    device.HardwareProductId, device.ButtonCount, device.AxisCount, device.SwitchCount));
            }
        }
        catch (Exception) { return (list, false); }
        return (list, complete);
    }

    /// <summary>One on-demand, complete RawGameControllers identity snapshot for
    /// HID isolation. The visible device selector deliberately displays at
    /// most 16 cards; that UI limit must NOT cap the safety check.</summary>
    public static int CountMatchingLiveIdentity(RawGamepadDeviceInfo selected)
    {
        try
        {
            return PadBindingVerifier.CountMatchingRawControllers(
                selected.Id, selected.VendorId, selected.ProductId,
                RawGameController.RawGameControllers
                    .Where(Valid)
                    .Select(d => new RawPadIdentitySnapshot(
                        Canonical(d.NonRoamableId), d.HardwareVendorId, d.HardwareProductId)));
        }
        catch (Exception)
        {
            // No live proof -> never ask HidHide to hide a possibly different pad.
            return 0;
        }
    }

    public static WindowsRawGamepadSource? TryOpen(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            foreach (RawGameController device in RawGameController.RawGameControllers)
                if (Valid(device) && string.Equals(Canonical(device.NonRoamableId), id, StringComparison.Ordinal))
                    return new WindowsRawGamepadSource(device);
        }
        catch (Exception) { }
        return null;
    }

    public bool TryRead(out RawGamepadState? state) => TryReadCore(out state, forLearning: false);

    // Keep unavailable samples distinguishable from measured neutral values for the wizard only.
    internal bool TryReadForLearning(out RawGamepadState? state) => TryReadCore(out state, forLearning: true);

    private bool TryReadCore(out RawGamepadState? state, bool forLearning)
    {
        state = null;
        try
        {
            // A removed gamepad can leave a stale WinRT object alive. Require its
            // exact non-roamable identity to remain in the active system snapshot.
            if (!RawGameController.RawGameControllers.Any(d =>
                    string.Equals(Canonical(d.NonRoamableId), DeviceId, StringComparison.Ordinal)))
                return false;
            _device.GetCurrentReading(_buttons, _switches, _axes);
            double[] normalized = new double[_axes.Length];
            for (int i = 0; i < _axes.Length; i++)
                normalized[i] = double.IsFinite(_axes[i])
                    ? Math.Clamp(_axes[i] * 2.0 - 1.0, -1.0, 1.0)
                    : forLearning ? double.NaN : 0;
            int hat = _switches.Length > 0 ? Hat(_switches[0]) : -1;
            if (forLearning && hat == -1 && _switches.Length > 0
                && _switches[0] != GameControllerSwitchPosition.Center)
                hat = -2; // An unknown switch position is not observed center.
            state = new RawGamepadState((bool[])_buttons.Clone(), normalized, hat);
            return true;
        }
        catch (Exception) { return false; }
    }

    // The documented WinRT values are Center=0, Up=1 ... UpLeft=8.
    internal static int Hat(GameControllerSwitchPosition position) => position switch
    {
        GameControllerSwitchPosition.Up => 0,
        GameControllerSwitchPosition.UpRight => 1,
        GameControllerSwitchPosition.Right => 2,
        GameControllerSwitchPosition.DownRight => 3,
        GameControllerSwitchPosition.Down => 4,
        GameControllerSwitchPosition.DownLeft => 5,
        GameControllerSwitchPosition.Left => 6,
        GameControllerSwitchPosition.UpLeft => 7,
        _ => -1
    };

    /// <summary>
    /// Windows can return a NonRoamableId containing control characters, which the mapping store (rightly) refuses as an
    /// identity. Every id that leaves this class, and every comparison against one, uses this single printable form.
    /// </summary>
    internal static string Canonical(string? id)
    {
        if (string.IsNullOrEmpty(id)) return string.Empty;
        return id.Any(char.IsControl) ? new string(id.Select(c => char.IsControl(c) ? '_' : c).ToArray()) : id;
    }

    private static bool Valid(RawGameController device) => Valid(device, out _);

    private static bool Valid(RawGameController device, out bool readFailed)
    {
        readFailed = false;
        try
        {
            return !string.IsNullOrWhiteSpace(device.NonRoamableId) &&
                device.NonRoamableId.Length <= 300 &&
                device.ButtonCount is >= 0 and <= 64 &&
                device.AxisCount is >= 0 and <= 64 &&
                device.SwitchCount is >= 0 and <= 8;
        }
        catch (Exception) { readFailed = true; return false; }
    }
}
