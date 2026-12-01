using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

namespace PaRuX.Services;

/// <summary>
/// While the Desktop mouse is on, the sticks and the click buttons belong to the mouse: a Desktop-profile binding on the same
/// XInput control would otherwise fire an action AND click. Raw/HID bindings and other buttons are left untouched.
/// </summary>
public static class PadDesktopMouseReservations
{
    private static readonly (ushort Mask, string Name)[] ButtonNames =
    {
        (Xbox360Report.A, "A"), (Xbox360Report.B, "B"), (Xbox360Report.X, "X"), (Xbox360Report.Y, "Y"),
        (Xbox360Report.LeftShoulder, "LB"), (Xbox360Report.RightShoulder, "RB"),
        (Xbox360Report.LeftThumb, "L3"), (Xbox360Report.RightThumb, "R3"),
        (Xbox360Report.Back, "Back"), (Xbox360Report.Start, "Start"), (Xbox360Report.Guide, "Guide"),
        (Xbox360Report.DpadUp, "DUp"), (Xbox360Report.DpadDown, "DDown"), (Xbox360Report.DpadLeft, "DLeft"), (Xbox360Report.DpadRight, "DRight"),
    };

    private static readonly string[] StickDirections =
        { "LSUp", "LSDown", "LSLeft", "LSRight", "RSUp", "RSDown", "RSLeft", "RSRight" };

    /// <summary>XInput control ids ("x:A", "x:LSUp", ...) that the mouse uses with these settings.</summary>
    public static IReadOnlySet<string> ReservedControls(PadDesktopMouseSettings settings)
    {
        var reserved = new HashSet<string>(StickDirections.Select(PadControlId.Xbox), StringComparer.Ordinal);
        foreach (ushort mask in new[] { settings.LeftClickButton, settings.RightClickButton, settings.MiddleClickButton })
            foreach ((ushort m, string name) in ButtonNames)
                if (mask != 0 && (mask & m) == m) reserved.Add(PadControlId.Xbox(name));
        return reserved;
    }

    public static IReadOnlyList<PadButtonBinding> WithoutMouseControls(IReadOnlyList<PadButtonBinding> bindings, PadDesktopMouseSettings settings)
    {
        IReadOnlySet<string> reserved = ReservedControls(settings);
        return bindings.Where(b => !reserved.Contains(b.Control)).ToList();
    }
}

/// <summary>Whether the foreground window covers its whole monitor (a game or a full-screen video). Checked at most every 250 ms.</summary>
internal static class ForegroundWindowProbe
{
    private static long _nextCheck;
    private static bool _last;

    public static bool IsFullScreenForeground()
    {
        long now = Environment.TickCount64;
        if (now < _nextCheck) return _last;
        _nextCheck = now + 250;
        try { _last = Check(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { _last = false; }
        return _last;
    }

    private static bool Check()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        var cls = new System.Text.StringBuilder(64);
        if (GetClassName(hwnd, cls, cls.Capacity) > 0 && cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        if (!GetWindowRect(hwnd, out Rect wr)) return false;
        IntPtr mon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var mi = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi)) return false;
        return wr.Left <= mi.Monitor.Left && wr.Top <= mi.Monitor.Top && wr.Right >= mi.Monitor.Right && wr.Bottom >= mi.Monitor.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);
}
