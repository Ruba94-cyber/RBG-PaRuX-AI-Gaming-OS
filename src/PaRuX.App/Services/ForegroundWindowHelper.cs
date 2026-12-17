using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// The documented way to bring a window forward when Windows' foreground lock would otherwise only flash the taskbar: restore or
    /// show it, grant foreground rights (AllowSetForegroundWindow), join the input queue of the current foreground window for the
    /// duration of SetForegroundWindow, then raise it. It never minimizes, moves or closes any other window, and callers must decide
    /// first whether taking the focus is allowed (never over a running game).
    /// </summary>
    internal static class ForegroundWindowHelper
    {
        private const int SW_SHOW = 5, SW_RESTORE = 9;
        private const uint ASFW_ANY = 0xFFFFFFFF;

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint dwProcessId);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

        /// <summary>True when the window is the foreground window afterwards.</summary>
        public static bool BringToForeground(IntPtr hwnd) => BringToForeground(hwnd, null, null);

        private static bool BringToForeground(IntPtr hwnd, Func<bool>? stillOwnsWindow, uint? ownerPid)
        {
            bool MayFocus() => stillOwnsWindow?.Invoke() != false;
            if (hwnd == IntPtr.Zero || !MayFocus() || !IsWindow(hwnd)) return false;
            try
            {
                if (!MayFocus()) return false;
                ShowWindow(hwnd, IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
                if (GetForegroundWindow() == hwnd) return MayFocus();
                if (!MayFocus()) return false;
                try { AllowSetForegroundWindow(ownerPid ?? ASFW_ANY); } catch { /* best effort */ }
                IntPtr fg = GetForegroundWindow();
                uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
                uint me = GetCurrentThreadId();
                if (!MayFocus()) return false;
                bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
                try
                {
                    if (!MayFocus()) return false;
                    SetForegroundWindow(hwnd);
                    if (!MayFocus()) return false;
                    BringWindowToTop(hwnd);
                }
                finally { if (attached) AttachThreadInput(me, fgThread, false); }
                return GetForegroundWindow() == hwnd && MayFocus();
            }
            catch (Exception ex) { Log.Write("Foreground request failed: " + ex.GetType().Name); return false; }
        }

        /// <summary>Wait for the exact newly started Playnite generation. No fallback to a process name.</summary>
        public static async Task<bool> BringOwnedFullscreenForwardAsync(PlayniteOwnedFullscreenFocus expected,
            Func<bool> mayTakeFocus, TimeSpan timeout, CancellationToken ct = default)
        {
            long started = Stopwatch.GetTimestamp();
            if (ct.IsCancellationRequested || !mayTakeFocus()) return false;
            try
            {
                using Process process = Process.GetProcessById(expected.Pid);
                while (Stopwatch.GetElapsedTime(started) < timeout && !ct.IsCancellationRequested && mayTakeFocus())
                {
                    process.Refresh();
                    if (process.HasExited || process.StartTime.ToUniversalTime() != expected.StartedUtc) return false;
                    IntPtr window = process.MainWindowHandle;
                    if (window != IntPtr.Zero)
                    {
                        string? path = process.MainModule?.FileName;
                        if (GetWindowThreadProcessId(window, out uint owner) == 0 ||
                            !PlayniteFullscreenFocusPolicy.Matches(expected, process.Id,
                                process.StartTime.ToUniversalTime(), path, owner)) return false;

                        bool StillOwnsWindow() => !ct.IsCancellationRequested && mayTakeFocus() && !process.HasExited
                            && process.StartTime.ToUniversalTime() == expected.StartedUtc
                            && GetWindowThreadProcessId(window, out uint liveOwner) != 0 && liveOwner == (uint)expected.Pid;
                        if (BringToForeground(window, StillOwnsWindow, (uint)expected.Pid)) return true;
                    }
                    await Task.Delay(400, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception or NotSupportedException or OperationCanceledException) { }
            return false;
        }
    }
}
