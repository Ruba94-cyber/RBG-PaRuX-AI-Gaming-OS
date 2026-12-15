using System.Runtime.InteropServices;
using Xunit;

namespace PaRuX.UITests.Infrastructure;

/// <summary>Opt-in evidence for the actual owned PaRuX top-level HWND; never changes display scaling.</summary>
internal static class NativeDpiAcceptance
{
    internal const string ScaleVariable = "PARUX_BIC06_EXPECTED_DPI_SCALE";

    internal static uint? GetExpectedDpi() => ParseExpectedDpi(Environment.GetEnvironmentVariable(ScaleVariable));

    internal static uint? ParseExpectedDpi(string? configured) => configured switch
    {
        null => null,
        "100" => 96,
        "125" => 120,
        "150" => 144,
        _ => throw new InvalidOperationException($"BLOCKED: {ScaleVariable} must be 100, 125 or 150 (without %).")
    };

    internal sealed class Cell
    {
        private nint _window, _monitor;

        internal bool TryObserve(nint window, nint monitorBefore, nint monitorAfter)
        {
            if (window == 0 || monitorBefore == 0 || monitorBefore != monitorAfter) return false;
            if (_window != 0) return _window == window && _monitor == monitorBefore;
            _window = window;
            _monitor = monitorBefore;
            return true;
        }
    }

    internal static string RequireOwnedWindow(Cell cell, nint hwnd, int ownedProcessId, uint expectedDpi, int width, int height)
    {
        Assert.True(OperatingSystem.IsWindows(), "BLOCKED: actual Windows monitor and HWND are required.");
        Assert.True(hwnd != 0 && ownedProcessId > 0
            && GetWindowThreadProcessId(hwnd, out uint windowProcessId) != 0
            && windowProcessId == (uint)ownedProcessId && GetAncestor(hwnd, 2 /* GA_ROOT */) == hwnd,
            "BLOCKED: the app window is not the top-level HWND of the isolated test process.");

        nint context = GetWindowDpiAwarenessContext(hwnd);
        Assert.True(context != 0 && AreDpiAwarenessContextsEqual(context, new nint(-4)),
            "BLOCKED: Windows did not report Per-Monitor V2 DPI awareness for the owned window.");

        nint monitorBefore = MonitorFromWindow(hwnd, 0 /* MONITOR_DEFAULTTONULL */);
        uint observedDpi = GetDpiForWindow(hwnd);
        Assert.True(observedDpi == expectedDpi,
            $"BLOCKED: expected {expectedDpi} DPI but the owned window reported {observedDpi} DPI. "
            + "Run on a monitor already configured for the requested scale.");

        bool read = GetWindowRect(hwnd, out WindowRect bounds);
        int observedWidth = bounds.Right - bounds.Left, observedHeight = bounds.Bottom - bounds.Top;
        Assert.True(read && observedWidth == width && observedHeight == height,
            $"BLOCKED: requested {width}x{height} test-host bounds but got {observedWidth}x{observedHeight}. "
            + "A clamped or otherwise resized window does not count for this matrix cell.");
        nint monitorAfter = MonitorFromWindow(hwnd, 0 /* MONITOR_DEFAULTTONULL */);
        Assert.True(cell.TryObserve(hwnd, monitorBefore, monitorAfter),
            "BLOCKED: the phase did not confirm the same owned window and monitor. "
            + "Keep the window on one monitor throughout this case.");
        // GetWindowRect uses Windows coordinates for the calling test host's awareness, not WinUI DIPs.
        return $"owned Per-Monitor V2 window; DPI={observedDpi}; test-host bounds={observedWidth}x{observedHeight}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindowDpiAwarenessContext(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out WindowRect rect);
}
