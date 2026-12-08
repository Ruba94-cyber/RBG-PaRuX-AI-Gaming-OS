# Passive physical acceptance probe. It does not configure or launch any app.
[CmdletBinding()]
param(
    [ValidateRange(10, 180)]
    [int]$TimeoutSeconds = 45,
    [switch]$ConfiguredForTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$report = [ordered]@{
    schema = 1
    scenario = 'selected-tv-attachment-observation'
    status = 'NOT RUN'
    reason = 'native-windows-interactive-session-required'
    newMonitorObserved = $false
    fullscreenProcessObserved = $false
    visibleWindowOnNewMonitor = $false
    automaticAttribution = 'requires-operator-to-avoid-manual-launch'
    controllerAndBootAcceptance = 'NOT RUN'
}

function Complete-Observation([string]$Status, [string]$Reason, [int]$ExitCode) {
    $report.status = $Status
    $report.reason = $Reason
    $report | ConvertTo-Json -Compress
    exit $ExitCode
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or -not [Environment]::UserInteractive) {
    Complete-Observation 'NOT RUN' 'native-windows-interactive-session-required' 2
}
if (-not $ConfiguredForTest) {
    Write-Information 'Select the TV in PaRuX, enable the TV-connection option, choose the TV monitor in Playnite, close Playnite, and unplug the TV. Rerun with -ConfiguredForTest. Do not start Playnite manually or launch a game during observation.' -InformationAction Continue
    Complete-Observation 'NOT RUN' 'operator-preconditions-not-acknowledged' 2
}

try {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class ParuxPlayniteTvObservation
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Bounds, Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    private delegate bool EnumCallback(IntPtr monitor, IntPtr dc, IntPtr bounds, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, EnumCallback callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint defaultMode);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    private static string DeviceName(IntPtr monitor)
    {
        if (monitor == IntPtr.Zero) return null;
        MonitorInfo info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        return GetMonitorInfoW(monitor, ref info) ? info.Device : null;
    }

    public static string[] ActiveMonitors()
    {
        var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool readFailed = false;
        int count = 0;
        bool enumerated = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, dc, bounds, data) =>
        {
            string id = DeviceName(monitor);
            if (++count > 32 || String.IsNullOrWhiteSpace(id) || !devices.Add(id))
            {
                readFailed = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        if (!enumerated || readFailed) throw new InvalidOperationException("The monitor observation is ambiguous.");
        var result = new string[devices.Count];
        devices.CopyTo(result);
        return result;
    }

    public static string WindowMonitor(IntPtr hwnd, uint expectedProcess)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd)
            || GetWindowThreadProcessId(hwnd, out uint owner) == 0 || owner != expectedProcess) return null;
        string id = DeviceName(MonitorFromWindow(hwnd, 0));
        return GetWindowThreadProcessId(hwnd, out owner) != 0 && owner == expectedProcess ? id : null;
    }
}
'@ -ErrorAction Stop

    function Get-ObservedPlaynite {
        @(Get-Process -Name 'Playnite.FullscreenApp', 'Playnite.DesktopApp' -ErrorAction SilentlyContinue) |
            Where-Object { $_.SessionId -eq $session }
    }

    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    if ($session -le 0) { Complete-Observation 'NOT RUN' 'native-windows-interactive-session-required' 2 }
    if (@(Get-Process -Name 'PaRuX' -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $session }).Count -ne 1) {
        Complete-Observation 'NOT RUN' 'one-parux-desktop-in-current-session-required' 2
    }
    $monitors = @([ParuxPlayniteTvObservation]::ActiveMonitors())
    if ($monitors.Count -eq 0 -or @(Get-ObservedPlaynite).Count -ne 0) {
        Complete-Observation 'NOT RUN' 'existing-monitor-and-no-running-playnite-required' 2
    }
    Start-Sleep -Milliseconds 250
    if (@(Compare-Object $monitors @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -ne 0 -or
        @(Get-ObservedPlaynite).Count -ne 0) {
        Complete-Observation 'NOT RUN' 'baseline-not-stable' 2
    }

    Write-Information 'ARMED. Connect or turn on the selected TV now. Do not open Playnite manually.' -InformationAction Continue
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $tv = $null
    $sameProcess = $null
    $matchSince = $null
    while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        Start-Sleep -Milliseconds 300
        $samples = @([ParuxPlayniteTvObservation]::ActiveMonitors())
        $added = @($samples | Where-Object { $_ -notin $monitors })
        $removed = @($monitors | Where-Object { $_ -notin $samples })
        $processes = @(Get-ObservedPlaynite)
        if ($added.Count -gt 1 -or $removed.Count -gt 0 -or ($null -ne $tv -and ($added.Count -ne 1 -or $added[0] -ne $tv))) {
            Complete-Observation 'NOT RUN' 'target-display-observation-ambiguous' 2
        }
        if ($added.Count -eq 1) {
            $tv = $added[0]
            $report.newMonitorObserved = $true
        }
        if ($processes.Count -gt 0 -and $null -eq $tv) {
            Complete-Observation 'NOT RUN' 'playnite-appeared-before-new-monitor-observation' 2
        }
        if ($processes.Count -gt 1 -or ($processes.Count -eq 1 -and $processes[0].ProcessName -ne 'Playnite.FullscreenApp')) {
            Complete-Observation 'FAIL' 'unexpected-playnite-mode-or-duplicate' 1
        }
        if ($processes.Count -ne 1) {
            if ($null -ne $sameProcess) { Complete-Observation 'FAIL' 'fullscreen-exited-before-placement-confirmation' 1 }
            continue
        }

        $report.fullscreenProcessObserved = $true
        $process = $processes[0]
        $identity = "$($process.Id):$($process.StartTime.ToUniversalTime().Ticks)"
        if ($null -ne $sameProcess -and $identity -ne $sameProcess) {
            Complete-Observation 'FAIL' 'fullscreen-process-changed-during-observation' 1
        }
        $sameProcess = $identity
        $where = [ParuxPlayniteTvObservation]::WindowMonitor($process.MainWindowHandle, [uint32]$process.Id)
        $report.visibleWindowOnNewMonitor = $where -eq $tv
        if (-not $report.visibleWindowOnNewMonitor) { $matchSince = $null; continue }
        if ($null -eq $matchSince) { $matchSince = $clock.Elapsed.TotalSeconds }
        if ($clock.Elapsed.TotalSeconds - $matchSince -ge 3) {
            Complete-Observation 'PASS' 'one-fullscreen-process-with-visible-window-on-new-monitor' 0
        }
    }

    if (-not $report.newMonitorObserved) { Complete-Observation 'NOT RUN' 'no-new-monitor-was-observed' 2 }
    if (-not $report.fullscreenProcessObserved) { Complete-Observation 'FAIL' 'no-fullscreen-process-within-time-limit' 1 }
    Complete-Observation 'FAIL' 'fullscreen-window-placement-not-confirmed' 1
}
catch {
    # Never include exception text: process/session messages can reveal the operator's installation details.
    Complete-Observation 'NOT RUN' 'native-observation-unavailable' 2
}
