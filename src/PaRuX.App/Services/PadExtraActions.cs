using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace PaRuX.Services;

/// <summary>
/// Helpers behind the controller actions "on-screen keyboard", "send hotkey", "run program" and "close foreground window".
/// Pure parsing and validation live here with no UI dependency so the test project can link this file; the Win32 calls are
/// thin wrappers. Nothing is launched through a shell string: programs start with a validated path and no arguments.
/// </summary>
public static class PadExtraActions
{
    public const int MaxArgumentLength = 260;
    public const int MaxHotkeyKeys = 4;

    private const ushort VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkLWin = 0x5B;
    private const uint KeyEventKeyUp = 0x0002, KeyEventExtendedKey = 0x0001;
    private const uint WmClose = 0x0010;

    private static readonly Dictionary<string, ushort> KeyNames = BuildKeyNames();

    private static Dictionary<string, ushort> BuildKeyNames()
    {
        var map = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["Ctrl"] = VkControl, ["Control"] = VkControl,
            ["Alt"] = VkMenu,
            ["Shift"] = VkShift,
            ["Win"] = VkLWin, ["Windows"] = VkLWin,
            ["Tab"] = 0x09, ["Enter"] = 0x0D, ["Return"] = 0x0D, ["Esc"] = 0x1B, ["Escape"] = 0x1B,
            ["Space"] = 0x20, ["Backspace"] = 0x08, ["Delete"] = 0x2E, ["Del"] = 0x2E,
            ["Insert"] = 0x2D, ["Ins"] = 0x2D, ["Home"] = 0x24, ["End"] = 0x23,
            ["PageUp"] = 0x21, ["PgUp"] = 0x21, ["PageDown"] = 0x22, ["PgDn"] = 0x22,
            ["Left"] = 0x25, ["Up"] = 0x26, ["Right"] = 0x27, ["Down"] = 0x28,
            ["PrintScreen"] = 0x2C, ["PrtSc"] = 0x2C, ["Pause"] = 0x13,
        };
        for (char c = 'A'; c <= 'Z'; c++) map[c.ToString()] = c;      // VK_A..VK_Z equal the ASCII upper-case letter
        for (char c = '0'; c <= '9'; c++) map[c.ToString()] = c;      // VK_0..VK_9 equal the ASCII digit
        for (int f = 1; f <= 24; f++) map["F" + f.ToString(System.Globalization.CultureInfo.InvariantCulture)] = (ushort)(0x70 + f - 1);
        return map;
    }

    /// <summary>Parses "Ctrl+Alt+Tab", "Win+D", "Alt+F4" (case-insensitive, spaces around tokens allowed) into virtual-key codes.
    /// Rejects unknown tokens, empty tokens, a repeated key, more than <see cref="MaxHotkeyKeys"/> keys and modifier-only combos.</summary>
    public static bool TryParseHotkey(string? text, out ushort[] vks)
    {
        vks = Array.Empty<ushort>();
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxArgumentLength) return false;
        var list = new List<ushort>();
        foreach (string raw in text.Split('+'))
        {
            string token = raw.Trim();
            if (token.Length == 0 || !KeyNames.TryGetValue(token, out ushort vk)) return false;
            if (list.Contains(vk)) return false;
            list.Add(vk);
        }
        if (list.Count == 0 || list.Count > MaxHotkeyKeys) return false;
        if (list.All(IsModifier)) return false;
        vks = list.ToArray();
        return true;
    }

    private static bool IsModifier(ushort vk) => vk is VkShift or VkControl or VkMenu or VkLWin;

    private static bool IsExtendedKey(ushort vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or VkLWin;

    /// <summary>Presses the keys in order and releases them in reverse. Returns false when SendInput did not accept every event.</summary>
    public static bool SendHotkey(ushort[] vks)
    {
        if (vks is null || vks.Length == 0 || vks.Length > MaxHotkeyKeys) return false;
        if (!Environment.Is64BitProcess) return false;   // the INPUT layout below is the x64 layout (the app ships x64 only)
        var inputs = new INPUT[vks.Length * 2];
        for (int i = 0; i < vks.Length; i++) inputs[i] = KeyInput(vks[i], keyUp: false);
        for (int i = 0; i < vks.Length; i++) inputs[vks.Length + i] = KeyInput(vks[vks.Length - 1 - i], keyUp: true);
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    private static INPUT KeyInput(ushort vk, bool keyUp)
    {
        uint flags = (keyUp ? KeyEventKeyUp : 0u) | (IsExtendedKey(vk) ? KeyEventExtendedKey : 0u);
        return new INPUT { type = 1 /* INPUT_KEYBOARD */, ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = flags, time = 0, dwExtraInfo = IntPtr.Zero } };
    }

    /// <summary>Opens the on-screen keyboard: osk.exe from System32, else TabTip when installed. Fixed path, no arguments.</summary>
    public static bool ShowOnScreenKeyboard()
    {
        string osk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "osk.exe");
        string tabTip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Common Files", "microsoft shared", "ink", "TabTip.exe");
        string? target = File.Exists(osk) ? osk : File.Exists(tabTip) ? tabTip : null;
        if (target is null) return false;
        try
        {
            using Process? started = Process.Start(OnScreenKeyboardStartInfo(target));
            return started is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    /// <summary>osk.exe and TabTip.exe carry a uiAccess="true" manifest: CreateProcess (UseShellExecute=false) from a non-elevated
    /// process fails with ERROR_ELEVATION_REQUIRED (740), so they must go through ShellExecute. The path is fixed by the caller and no
    /// argument string is ever passed.</summary>
    public static ProcessStartInfo OnScreenKeyboardStartInfo(string target) =>
        new() { FileName = target, UseShellExecute = true };

    /// <summary>Syntax only: a fully qualified path to a .exe or .lnk, no invalid characters, at most <see cref="MaxArgumentLength"/> characters.
    /// It does not touch the disk, so relative, wrong-extension and malformed paths are refused without any I/O.</summary>
    public static bool IsRunPathSyntaxValid(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxArgumentLength) return false;
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.Contains('"')) return false;
        if (!Path.IsPathFullyQualified(path)) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return false; // no network (UNC) or device paths
        string ext = Path.GetExtension(path);
        return string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Syntax check plus existence (<paramref name="exists"/> defaults to File.Exists) at the moment of the press.</summary>
    public static bool IsRunPathUsable(string? path, Func<string, bool>? exists = null) =>
        IsRunPathSyntaxValid(path) && (exists ?? File.Exists)(path!);

    /// <summary>Starts a validated .exe or .lnk through the shell with no argument string (UseShellExecute, path only).</summary>
    public static bool RunProgram(string? path)
    {
        if (!IsRunPathUsable(path)) return false;
        try
        {
            using Process? started = Process.Start(new ProcessStartInfo { FileName = path!, UseShellExecute = true });
            return started is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    /// <summary>Argument rules for one binding, applied when a row is loaded: hotkeys need a parseable combo, programs need a path that is
    /// syntax-valid today (existence is checked when pressed), other actions ignore the argument but it must stay bounded.</summary>
    public static bool IsArgumentValid(string action, string? argument)
    {
        if (argument is not null && argument.Length > MaxArgumentLength) return false;
        return action switch
        {
            "hotkey" => TryParseHotkey(argument, out _),
            "run" => IsRunPathSyntaxValid(argument),
            _ => true,
        };
    }

    // ---- close foreground window ----------------------------------------------------------------------------------------------
    public enum CloseRefusal { None, NoWindow, OwnWindow, Shell }

    private static readonly string[] ShellClasses = { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow" };

    /// <summary>Pure rule set for the close target: never PaRuX's own process, never the desktop or taskbar shell windows.</summary>
    public static CloseRefusal CheckCloseTarget(bool hasWindow, uint targetProcessId, uint ownProcessId, string className)
    {
        if (!hasWindow) return CloseRefusal.NoWindow;
        if (targetProcessId == ownProcessId) return CloseRefusal.OwnWindow;
        if (ShellClasses.Contains(className, StringComparer.Ordinal)) return CloseRefusal.Shell;
        return CloseRefusal.None;
    }

    /// <summary>Checks the current foreground window and returns why it must not be closed (or None).</summary>
    public static CloseRefusal CheckForegroundForClose(out IntPtr hwnd, out string title)
    {
        hwnd = GetForegroundWindow();
        title = hwnd == IntPtr.Zero ? string.Empty : ReadWindowText(hwnd);
        if (hwnd == IntPtr.Zero) return CloseRefusal.NoWindow;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return CheckCloseTarget(true, pid, (uint)Environment.ProcessId, ReadClassName(hwnd));
    }

    /// <summary>Asks the window to close (WM_CLOSE, posted, never a kill). Returns false when the post failed.</summary>
    public static bool PostCloseRequest(IntPtr hwnd) => hwnd != IntPtr.Zero && PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);

    private static string ReadWindowText(IntPtr hwnd)
    {
        var sb = new StringBuilder(260);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ReadClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int n = GetClassNameW(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : string.Empty;
    }

    // ---- two-press confirmation -----------------------------------------------------------------------------------------------
    /// <summary>Result of a press on a destructive action: the first press arms, a second press on the same target within the window confirms.</summary>
    public enum ConfirmResult { Armed, Confirmed }

    /// <summary>Arm/expire/confirm state for "press again to close". The clock is injected (milliseconds) so tests need no sleeping.</summary>
    public sealed class ConfirmWindow
    {
        public const long WindowMs = 3000;

        private readonly Func<long> _clock;
        private bool _armed;
        private long _target;
        private long _armedAt;

        public ConfirmWindow(Func<long>? clockMs = null) => _clock = clockMs ?? (() => Environment.TickCount64);

        /// <summary>Registers a press for <paramref name="target"/>. Confirms only when the same target was armed less than <see cref="WindowMs"/> ago;
        /// a confirmed press disarms, and an expired or different-target press re-arms.</summary>
        public ConfirmResult Press(long target)
        {
            long now = _clock();
            if (_armed && _target == target && now - _armedAt >= 0 && now - _armedAt < WindowMs)
            {
                _armed = false;
                return ConfirmResult.Confirmed;
            }
            _armed = true;
            _target = target;
            _armedAt = now;
            return ConfirmResult.Armed;
        }

        public void Disarm() => _armed = false;
    }

    // ---- Win32 ----------------------------------------------------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // x64 layout: the union starts at offset 8 and is as large as MOUSEINPUT (32 bytes), so sizeof(INPUT) is 40 as SendInput requires.
    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
        [FieldOffset(8)] public MOUSEINPUT mi;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder className, int maxCount);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
