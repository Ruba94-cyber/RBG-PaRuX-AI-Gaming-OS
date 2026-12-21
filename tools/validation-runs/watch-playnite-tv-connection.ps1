# Passive physical acceptance probe. It does not configure or launch any app.
[CmdletBinding()]
param(
    [ValidateRange(10, 180)]
    [int]$TimeoutSeconds = 45,
    [switch]$ConfiguredForTest,
    [ValidateSet('HotPlug', 'PaRuXStartup', 'ControllerSwitchReturn', 'NonTargetHotPlug')]
    [string]$Scenario = 'HotPlug',
    [Alias('TargetDisplayDevice')]
    [string]$StartupDisplayDevice,
    [string]$ExpectedRemovedDisplay,
    [string]$ExcludedSelectedDisplay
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

if ($Scenario -eq 'PaRuXStartup') {
    $report.schema = 2
    $report.scenario = 'selected-tv-parux-startup-observation'
    $report.Remove('newMonitorObserved')
    $report.Remove('visibleWindowOnNewMonitor')
    $report.Remove('controllerAndBootAcceptance')
    $report.automaticAttribution = 'requires-operator-to-start-only-parux'
    $report.targetDisplayPresentAtBaseline = $false
    $report.paRuXStartupObserved = $false
    $report.visibleWindowOnTarget = $false
    $report.windowsBootAndControllerAcceptance = 'NOT RUN'
}

if ($Scenario -eq 'NonTargetHotPlug') {
    $report = [ordered]@{
        schema = 1
        scenario = 'reviewed-non-target-display-hotplug-observation'
        status = 'NOT RUN'
        reason = 'native-windows-interactive-session-required'
        reviewedNonTargetAdditionObserved = $false
        playniteObservedDuringReviewedAddition = $false
        observationScope = 'bounded-sampled-process-absence-windows-display-aliases-only'
        requiredDwellSeconds = 15
    }
}

if ($Scenario -eq 'ControllerSwitchReturn') {
    $report = [ordered]@{
        schema = 1
        scenario = 'playnite-controller-switch-return-observation'
        status = 'NOT RUN'
        reason = 'native-windows-interactive-session-required'
        desktopExitObserved = $false
        fullscreenOnTargetConfirmed = $false
        fullscreenExitObserved = $false
        exactPaRuXForegroundReturnConfirmed = $false
        controllerAttribution = 'operator-driven-no-independent-input-proof'
    }
}

$expectsRemoval = $PSBoundParameters.ContainsKey('ExpectedRemovedDisplay')
if ($Scenario -eq 'HotPlug' -and $expectsRemoval) {
    $report.schema = 2
    $report.scenario = 'selected-tv-attachment-with-companion-removal-observation'
    $report.expectedRemovalObserved = $false
}

# For HotPlug the same target argument denotes the reviewed alias that is
# expected to appear after connection, rather than a baseline-connected display.
$expectsHotPlugTarget = $Scenario -eq 'HotPlug' -and $PSBoundParameters.ContainsKey('StartupDisplayDevice')
if ($expectsHotPlugTarget) {
    $report.schema = 3
    $report.scenario = 'reviewed-display-alias-hotplug-observation'
    $report.reviewedTargetAliasObserved = $false
    $report.targetIdentityScope = 'windows-display-alias-only-not-physical-identity'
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
if (($Scenario -ne 'HotPlug' -or $expectsHotPlugTarget) -and $StartupDisplayDevice -notmatch '^\\\\\.\\DISPLAY[1-9][0-9]{0,2}$') {
    if ($expectsHotPlugTarget) { Complete-Observation 'NOT RUN' 'exact-expected-hotplug-display-alias-required' 2 }
    Complete-Observation 'NOT RUN' 'exact-active-windows-display-alias-required' 2
}
if ($expectsRemoval -and ($Scenario -ne 'HotPlug' -or
    $ExpectedRemovedDisplay -notmatch '^\\\\\.\\DISPLAY[1-9][0-9]{0,2}$')) {
    Complete-Observation 'NOT RUN' 'expected-removal-requires-exact-hotplug-display-alias' 2
}
if ($Scenario -eq 'NonTargetHotPlug') {
    if ($ExcludedSelectedDisplay -notmatch '^\\\\\.\\DISPLAY[1-9][0-9]{0,2}$' -or
        $ExcludedSelectedDisplay -ieq $StartupDisplayDevice -or $TimeoutSeconds -le 15) {
        Complete-Observation 'NOT RUN' 'distinct-reviewed-non-target-and-excluded-aliases-and-post-add-time-required' 2
    }
} elseif ($PSBoundParameters.ContainsKey('ExcludedSelectedDisplay')) {
    Complete-Observation 'NOT RUN' 'excluded-selected-alias-requires-non-target-scenario' 2
}
if (-not $ConfiguredForTest) {
    if ($Scenario -eq 'ControllerSwitchReturn') {
        Write-Information 'Open PaRuX and one authorized Playnite Desktop instance. Configure the chosen connected TV and the controller Switch binding beforehand. Rerun with -ConfiguredForTest and -TargetDisplayDevice. Do not open apps, launch a game, or change display configuration during observation.' -InformationAction Continue
    } elseif ($Scenario -eq 'NonTargetHotPlug') {
        Write-Information 'Leave PaRuX running and Playnite closed with both reviewed displays absent. Use the existing selected-TV preference and connect only the distinct non-selected display after ARMED.' -InformationAction Continue
    } elseif ($Scenario -eq 'PaRuXStartup') {
        Write-Information 'Choose the connected TV in PaRuX and in Playnite, enable only the PaRuX startup-on-TV option, disable standalone Playnite autostart and quit PaRuX and Playnite. Rerun with -ConfiguredForTest. At ARMED, start only PaRuX normally, with no launcher arguments.' -InformationAction Continue
    } else {
        Write-Information 'Select the TV in PaRuX, enable the TV-connection option, choose the TV monitor in Playnite, close Playnite, and unplug the TV. Rerun with -ConfiguredForTest. Do not start Playnite manually or launch a game during observation.' -InformationAction Continue
    }
    Complete-Observation 'NOT RUN' 'operator-preconditions-not-acknowledged' 2
}

$processLease = [System.Collections.Generic.List[System.IDisposable]]::new()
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
    private static extern IntPtr GetForegroundWindow();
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

    public static string ForegroundMonitor(IntPtr hwnd, uint expectedProcess)
    {
        if (hwnd == IntPtr.Zero || GetForegroundWindow() != hwnd) return null;
        string device = WindowMonitor(hwnd, expectedProcess);
        return GetForegroundWindow() == hwnd ? device : null;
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

    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    if ($session -le 0) { Complete-Observation 'NOT RUN' 'native-windows-interactive-session-required' 2 }
    . (Join-Path $PSScriptRoot 'playnite-tv-startup-observation-policy.ps1')

    # Unlike a silenced Get-Process error, a successful empty object array
    # distinguishes absent processes from an unavailable enumeration.
    $readProcessesByName = { param([string]$Name) [Diagnostics.Process]::GetProcessesByName($Name) }
    function Get-ObservedPlaynite {
        Get-PlayniteObservationProcesses @('Playnite.FullscreenApp', 'Playnite.DesktopApp') $session $readProcessesByName $processLease
    }
    function Get-ObservedPaRuX {
        Get-PlayniteObservationProcesses @('PaRuX') $session $readProcessesByName $processLease
    }
    function Get-ObservedProcessIdentity($Process) {
        "$($Process.Id):$($Process.StartTime.ToUniversalTime().Ticks)"
    }
    function Get-ObservedForegroundWindow($Process, [string]$ExpectedIdentity, [string]$Target) {
        if ($Process.HasExited -or (Get-ObservedProcessIdentity $Process) -cne $ExpectedIdentity) { return 0L }
        $handle = $Process.MainWindowHandle
        $device = [ParuxPlayniteTvObservation]::ForegroundMonitor($handle, [uint32]$Process.Id)
        $Process.Refresh()
        if (-not $device -or ($Target -and $device -ne $Target) -or $Process.HasExited -or
            (Get-ObservedProcessIdentity $Process) -cne $ExpectedIdentity -or $Process.MainWindowHandle -ne $handle) {
            return 0L
        }
        return $handle.ToInt64()
    }

    function Get-ObservedStartupWindow($Process, [string]$ExpectedIdentity, [string]$Target) {
        $Process.Refresh()
        if ($Process.HasExited -or (Get-ObservedProcessIdentity $Process) -cne $ExpectedIdentity) { return 0L }
        $handle = $Process.MainWindowHandle
        $device = [ParuxPlayniteTvObservation]::WindowMonitor($handle, [uint32]$Process.Id)
        $Process.Refresh()
        if (-not $device -or $device -ne $Target -or $Process.HasExited -or
            (Get-ObservedProcessIdentity $Process) -cne $ExpectedIdentity -or $Process.MainWindowHandle -ne $handle) {
            return 0L
        }
        return $handle.ToInt64()
    }

    if ($Scenario -eq 'ControllerSwitchReturn') {
        $monitors = @([ParuxPlayniteTvObservation]::ActiveMonitors())
        $parux = @(Get-ObservedPaRuX)
        $playnite = @(Get-ObservedPlaynite)
        if ($StartupDisplayDevice -notin $monitors -or $parux.Count -ne 1 -or $playnite.Count -ne 1 -or
            $playnite[0].ProcessName -ne 'Playnite.DesktopApp' -or -not $playnite[0].Path -or
            -not [ParuxPlayniteTvObservation]::WindowMonitor($playnite[0].MainWindowHandle, [uint32]$playnite[0].Id)) {
            Complete-Observation 'NOT RUN' 'connected-target-one-parux-and-one-visible-playnite-desktop-required' 2
        }
        $paruxIdentity = Get-ObservedProcessIdentity $parux[0]
        $desktopIdentity = Get-ObservedProcessIdentity $playnite[0]
        $installation = [IO.Path]::GetDirectoryName($playnite[0].Path)
        Close-PlayniteObservationProcesses $processLease
        Start-Sleep -Milliseconds 250
        $parux = @(Get-ObservedPaRuX)
        $playnite = @(Get-ObservedPlaynite)
        if ($parux.Count -ne 1 -or $playnite.Count -ne 1 -or
            (Get-ObservedProcessIdentity $parux[0]) -cne $paruxIdentity -or
            (Get-ObservedProcessIdentity $playnite[0]) -cne $desktopIdentity -or
            @(Compare-Object $monitors @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -ne 0) {
            Complete-Observation 'NOT RUN' 'baseline-not-stable' 2
        }
        $state = New-PlayniteControllerSwitchObservation $paruxIdentity $desktopIdentity
        Write-Information 'ARMED. Use only the configured controller switch. Wait for CLOSE NOW before closing Playnite Fullscreen. Do not refocus PaRuX manually.' -InformationAction Continue
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            Close-PlayniteObservationProcesses $processLease
            Start-Sleep -Milliseconds 300
            $sameDisplays = @(Compare-Object $monitors @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -eq 0
            $parux = @(Get-ObservedPaRuX)
            $playnite = @(Get-ObservedPlaynite)
            $desktop = @($playnite | Where-Object ProcessName -EQ 'Playnite.DesktopApp')
            $fullscreen = @($playnite | Where-Object ProcessName -EQ 'Playnite.FullscreenApp')
            $desktopSample = @($desktop | ForEach-Object { Get-ObservedProcessIdentity $_ })
            $fullscreenSample = @($fullscreen | ForEach-Object { Get-ObservedProcessIdentity $_ })
            $sameInstallation = $false
            $fullscreenWindow = 0L
            $paruxWindow = 0L
            $paruxSample = ''
            if ($fullscreen.Count -eq 1) {
                $app = $fullscreen[0]
                $sameInstallation = -not [string]::IsNullOrEmpty($app.Path) -and
                    [IO.Path]::GetDirectoryName($app.Path) -eq $installation
                $fullscreenWindow = Get-ObservedForegroundWindow $app $fullscreenSample[0] $StartupDisplayDevice
            }
            if ($parux.Count -eq 1) {
                $paruxSample = Get-ObservedProcessIdentity $parux[0]
                $paruxWindow = Get-ObservedForegroundWindow $parux[0] $paruxSample ''
            }
            $elapsed = $clock.Elapsed.TotalSeconds
            $observation = @{
                State = $state; TopologyUnchanged = $sameDisplays; PaRuXIdentity = $paruxSample
                DesktopIdentities = $desktopSample; FullscreenIdentities = $fullscreenSample
                FullscreenMatchesInstallation = $sameInstallation; FullscreenForegroundOnTarget = $fullscreenWindow
                PaRuXForegroundWindow = $paruxWindow; Seconds = $elapsed; Deadline = $elapsed -ge $TimeoutSeconds
            }
            $verdict = Update-PlayniteControllerSwitchObservation @observation
            if ($verdict -eq 'CONFIRM RETURN') {
                $verdict = Confirm-PlayniteControllerReturnCandidate $state $paruxWindow $elapsed $TimeoutSeconds {
                    $sameApp = @(Get-ObservedPaRuX)
                    $identity = if ($sameApp.Count -eq 1) { Get-ObservedProcessIdentity $sameApp[0] } else { '' }
                    $before = if ($identity -ceq $paruxIdentity) {
                        Get-ObservedForegroundWindow $sameApp[0] $paruxIdentity ''
                    } else { 0L }
                    # Observe continued closure between two reads of the exact
                    # current foreground owner, rather than reusing the past inventory.
                    $playnitePresent = @(Get-ObservedPlaynite).Count -ne 0
                    $topologyUnchanged = @(Compare-Object $monitors @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -eq 0
                    $after = if ($before -ne 0) {
                        Get-ObservedForegroundWindow $sameApp[0] $paruxIdentity ''
                    } else { 0L }
                    @{
                        Seconds = $clock.Elapsed.TotalSeconds; TopologyUnchanged = $topologyUnchanged
                        PlaynitePresent = $playnitePresent; PaRuXIdentity = $identity
                        ForegroundBefore = $before; ForegroundAfter = $after
                    }
                }
            }
            $report.desktopExitObserved = $state.desktopExited
            $report.fullscreenOnTargetConfirmed = $state.placementConfirmed
            $report.fullscreenExitObserved = $state.closure
            if ($verdict -eq 'AWAIT CLOSE') {
                Write-Information 'CLOSE NOW. Close only Playnite Fullscreen normally. Do not focus PaRuX yourself.' -InformationAction Continue
                $clock.Restart()
            } elseif ($verdict) {
                $status, $reason = $verdict -split ':', 2
                $report.exactPaRuXForegroundReturnConfirmed = $status -eq 'PASS'
                $exitCodes = @{ 'PASS' = 0; 'FAIL' = 1; 'NOT RUN' = 2 }
                Complete-Observation $status $reason $exitCodes[$status]
            }
        }
    }
    if ($Scenario -eq 'PaRuXStartup') {
        $startupBaseline = @([ParuxPlayniteTvObservation]::ActiveMonitors())
        if ($StartupDisplayDevice -notin $startupBaseline -or @(Get-ObservedPaRuX).Count -ne 0 -or @(Get-ObservedPlaynite).Count -ne 0) {
            Complete-Observation 'NOT RUN' 'connected-target-and-no-existing-parux-or-playnite-required' 2
        }
        Close-PlayniteObservationProcesses $processLease
        Start-Sleep -Milliseconds 250
        if (@(Compare-Object $startupBaseline @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -ne 0 -or
            @(Get-ObservedPaRuX).Count -ne 0 -or @(Get-ObservedPlaynite).Count -ne 0) {
            Complete-Observation 'NOT RUN' 'baseline-not-stable' 2
        }
        $report.targetDisplayPresentAtBaseline = $true
        Write-Information 'ARMED. Start only PaRuX normally now. Do not launch Playnite or a game manually.' -InformationAction Continue
        $startupClock = [Diagnostics.Stopwatch]::StartNew()
        $startupState = New-PlayniteTvStartupObservation
        while ($true) {
            Close-PlayniteObservationProcesses $processLease
            Start-Sleep -Milliseconds 300
            $sameDisplays = @(Compare-Object $startupBaseline @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -eq 0
            $paruxApps = @(Get-ObservedPaRuX)
            $playniteApps = @(Get-ObservedPlaynite)
            $paruxIdentity = $null
            $playniteIdentity = $null
            $playniteEarlier = $false
            $fullscreen = $false
            $placed = $false
            $window = [IntPtr]::Zero
            if ($paruxApps.Count -eq 1) {
                $paruxStartTicks = $paruxApps[0].StartTime.ToUniversalTime().Ticks
                $paruxIdentity = "$($paruxApps[0].Id):$paruxStartTicks"
                if ($playniteApps.Count -eq 1) {
                    $playniteApp = $playniteApps[0]
                    $playniteStartTicks = $playniteApp.StartTime.ToUniversalTime().Ticks
                    $playniteEarlier = $playniteStartTicks -lt $paruxStartTicks
                    $playniteIdentity = "$($playniteApp.Id):$playniteStartTicks"
                    $fullscreen = $playniteApp.ProcessName -eq 'Playnite.FullscreenApp'
                    $window = $playniteApp.MainWindowHandle
                    $placed = $fullscreen -and $window -ne [IntPtr]::Zero -and
                        [ParuxPlayniteTvObservation]::WindowMonitor($window, [uint32]$playniteApp.Id) -eq $StartupDisplayDevice
                }
            }
            $elapsed = $startupClock.Elapsed.TotalSeconds
            $verdict = Update-PlayniteTvStartupObservation -State $startupState -TopologyUnchanged $sameDisplays `
                -PaRuXCount $paruxApps.Count -PaRuXIdentity $paruxIdentity -PlayniteCount $playniteApps.Count `
                -IsFullscreen $fullscreen -PlayniteIdentity $playniteIdentity -PlayniteStartedBeforePaRuX $playniteEarlier `
                -WindowOnTarget $placed -WindowIdentity ($window.ToInt64()) -Seconds $elapsed -Deadline:($elapsed -ge $TimeoutSeconds)
            if ($verdict -eq 'CONFIRM STARTUP') {
                $verdict = Confirm-PlayniteTvStartupCandidate $startupState ($window.ToInt64()) $elapsed $TimeoutSeconds {
                    $windowBefore = Get-ObservedStartupWindow $playniteApp $playniteIdentity $StartupDisplayDevice
                    $runningPaRuX = @(Get-ObservedPaRuX)
                    $runningPlaynite = @(Get-ObservedPlaynite)
                    $topologyUnchanged = @(Compare-Object $startupBaseline @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -eq 0
                    $appIdentity = if ($runningPaRuX.Count -eq 1) { Get-ObservedProcessIdentity $runningPaRuX[0] } else { '' }
                    $fullscreenIdentity = if ($runningPlaynite.Count -eq 1 -and $runningPlaynite[0].ProcessName -eq 'Playnite.FullscreenApp') {
                        Get-ObservedProcessIdentity $runningPlaynite[0]
                    } else { '' }
                    $windowAfter = if ($windowBefore -ne 0 -and $fullscreenIdentity -ceq $playniteIdentity) {
                        Get-ObservedStartupWindow $runningPlaynite[0] $playniteIdentity $StartupDisplayDevice
                    } else { 0L }
                    @{
                        Seconds = $startupClock.Elapsed.TotalSeconds; TopologyUnchanged = $topologyUnchanged
                        PaRuXIdentity = $appIdentity; FullscreenIdentity = $fullscreenIdentity
                        WindowBefore = $windowBefore; WindowAfter = $windowAfter
                    }
                }
            }
            $report.paRuXStartupObserved = $startupState.paRuXObserved
            $report.fullscreenProcessObserved = $startupState.fullscreenObserved
            $report.visibleWindowOnTarget = $startupState.visibleOnTarget
            if ($verdict) {
                $status, $reason = $verdict -split ':', 2
                $exitCodes = @{ 'PASS' = 0; 'FAIL' = 1; 'NOT RUN' = 2 }
                Complete-Observation $status $reason $exitCodes[$status]
            }
        }
    }

    $baselinePaRuX = @(Get-ObservedPaRuX)
    if ($baselinePaRuX.Count -ne 1) {
        Complete-Observation 'NOT RUN' 'one-parux-desktop-in-current-session-required' 2
    }
    $paruxIdentity = Get-ObservedProcessIdentity $baselinePaRuX[0]
    $monitors = @([ParuxPlayniteTvObservation]::ActiveMonitors())
    if ($Scenario -eq 'NonTargetHotPlug' -and ($StartupDisplayDevice -in $monitors -or $ExcludedSelectedDisplay -in $monitors)) {
        Complete-Observation 'NOT RUN' 'both-reviewed-display-aliases-must-be-absent-at-baseline' 2
    }
    $expectedHotPlugDisplay = if ($expectsHotPlugTarget) { $StartupDisplayDevice } else { '' }
    $targetBaselineFailure = Get-PlayniteHotPlugTargetBaselineIssue $monitors $expectedHotPlugDisplay $ExpectedRemovedDisplay
    if ($targetBaselineFailure) { Complete-Observation 'NOT RUN' $targetBaselineFailure 2 }
    if ($expectsRemoval -and $ExpectedRemovedDisplay -notin $monitors) {
        Complete-Observation 'NOT RUN' 'expected-removal-display-not-in-baseline' 2
    }
    if ($monitors.Count -eq 0 -or @(Get-ObservedPlaynite).Count -ne 0) {
        Complete-Observation 'NOT RUN' 'existing-monitor-and-no-running-playnite-required' 2
    }
    Close-PlayniteObservationProcesses $processLease
    Start-Sleep -Milliseconds 250
    $currentPaRuX = @(Get-ObservedPaRuX)
    if ($currentPaRuX.Count -ne 1 -or (Get-ObservedProcessIdentity $currentPaRuX[0]) -cne $paruxIdentity -or
        @(Compare-Object $monitors @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -ne 0 -or
        @(Get-ObservedPlaynite).Count -ne 0) {
        Complete-Observation 'NOT RUN' 'baseline-not-stable' 2
    }

    if ($Scenario -eq 'NonTargetHotPlug') {
        $state = @{ since = $null; last = $null; addedObserved = $false }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Write-Information 'ARMED. Connect only the reviewed non-selected display; keep the selected TV absent and do not open Playnite manually.' -InformationAction Continue
        while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
            Close-PlayniteObservationProcesses $processLease
            Start-Sleep -Milliseconds 300
            $started = $clock.Elapsed.TotalSeconds
            $before = @([ParuxPlayniteTvObservation]::ActiveMonitors())
            $firstApp = @(Get-ObservedPaRuX)
            $playnite = @(Get-ObservedPlaynite)
            $lastApp = @(Get-ObservedPaRuX)
            $after = @([ParuxPlayniteTvObservation]::ActiveMonitors())
            $sameApp = $firstApp.Count -eq 1 -and $lastApp.Count -eq 1 -and
                (Get-ObservedProcessIdentity $firstApp[0]) -ceq $paruxIdentity -and
                (Get-ObservedProcessIdentity $lastApp[0]) -ceq $paruxIdentity
            $verdict = Update-PlayniteNonTargetHotPlugObservation $state $monitors $StartupDisplayDevice $ExcludedSelectedDisplay `
                $before $after $sameApp $playnite.Count $started $clock.Elapsed.TotalSeconds $TimeoutSeconds
            $report.reviewedNonTargetAdditionObserved = $state.addedObserved
            if ($verdict) {
                $status, $reason = $verdict -split ':', 2
                $report.playniteObservedDuringReviewedAddition = $status -ceq 'FAIL'
                $exitCodes = @{ 'PASS' = 0; 'FAIL' = 1; 'NOT RUN' = 2 }
                Complete-Observation $status $reason $exitCodes[$status]
            }
        }
        Complete-Observation 'NOT RUN' 'reviewed-non-target-dwell-not-complete-within-deadline' 2
    }

    if ($expectsRemoval) {
        Write-Information 'ARMED. Connect the selected TV and disconnect only the reviewed companion display in the same burst. Do not open Playnite manually.' -InformationAction Continue
    } else {
        Write-Information 'ARMED. Connect or turn on the selected TV now. Do not open Playnite manually.' -InformationAction Continue
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $topology = New-PlayniteTvHotPlugTopology
    $sameProcess = $null
    $placement = New-PlayniteTvPlacementDwell
    while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        Close-PlayniteObservationProcesses $processLease
        Start-Sleep -Milliseconds 300
        $sampleStarted = $clock.Elapsed.TotalSeconds
        $samples = @([ParuxPlayniteTvObservation]::ActiveMonitors())
        $added = @($samples | Where-Object { $_ -notin $monitors })
        $removed = @($monitors | Where-Object { $_ -notin $samples })
        $processes = @(Get-ObservedPlaynite)
        $currentPaRuX = @(Get-ObservedPaRuX)
        if ($currentPaRuX.Count -ne 1 -or (Get-ObservedProcessIdentity $currentPaRuX[0]) -cne $paruxIdentity) {
            Complete-Observation 'NOT RUN' 'parux-hotplug-identity-changed' 2
        }
        $elapsed = $clock.Elapsed.TotalSeconds
        if ($elapsed -ge $TimeoutSeconds) { break }
        $topologyFailure = Update-PlayniteTvHotPlugTopology $topology $added $removed $ExpectedRemovedDisplay $elapsed $expectedHotPlugDisplay
        if ($topologyFailure) { Complete-Observation 'NOT RUN' $topologyFailure 2 }
        $tv = $topology.target
        $report.newMonitorObserved = $null -ne $tv
        if ($expectsHotPlugTarget) { $report.reviewedTargetAliasObserved = $null -ne $tv -and $tv -ieq $expectedHotPlugDisplay }
        if ($expectsRemoval) { $report.expectedRemovalObserved = $topology.expectedRemovalObserved }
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
        $window = $process.MainWindowHandle
        $where = [ParuxPlayniteTvObservation]::WindowMonitor($window, [uint32]$process.Id)
        $sampleCompleted = $clock.Elapsed.TotalSeconds
        if ($sampleCompleted -ge $TimeoutSeconds) { break }
        $report.visibleWindowOnNewMonitor = $window -ne [IntPtr]::Zero -and $where -eq $tv
        $matchesPlacement = -not (-not $report.visibleWindowOnNewMonitor -or
            ($expectsRemoval -and -not $topology.expectedRemovalObserved))
        if (Update-PlayniteHotPlugPlacementDwell $placement $matchesPlacement $sampleStarted $sampleCompleted ($window.ToInt64())) {
            $verdict = Confirm-PlayniteHotPlugPlacementCandidate $placement ($window.ToInt64()) $sampleCompleted `
                $TimeoutSeconds $paruxIdentity $identity {
                $windowBefore = Get-ObservedStartupWindow $process $identity $tv
                $runningPaRuX = @(Get-ObservedPaRuX)
                $runningPlaynite = @(Get-ObservedPlaynite)
                $topologyUnchanged = @(Compare-Object $samples @([ParuxPlayniteTvObservation]::ActiveMonitors())).Count -eq 0
                $appIdentity = if ($runningPaRuX.Count -eq 1) { Get-ObservedProcessIdentity $runningPaRuX[0] } else { '' }
                $fullscreenIdentity = if ($runningPlaynite.Count -eq 1 -and $runningPlaynite[0].ProcessName -eq 'Playnite.FullscreenApp') {
                    Get-ObservedProcessIdentity $runningPlaynite[0]
                } else { '' }
                $windowAfter = if ($windowBefore -ne 0 -and $fullscreenIdentity -ceq $identity) {
                    Get-ObservedStartupWindow $runningPlaynite[0] $identity $tv
                } else { 0L }
                @{
                    Seconds = $clock.Elapsed.TotalSeconds; TopologyUnchanged = $topologyUnchanged
                    PaRuXIdentity = $appIdentity; FullscreenIdentity = $fullscreenIdentity
                    WindowBefore = $windowBefore; WindowAfter = $windowAfter
                }
            }
            $status, $reason = $verdict -split ':', 2
            Complete-Observation $status $reason $(if ($status -ceq 'PASS') { 0 } else { 2 })
        }
    }

    if ($expectsHotPlugTarget -and -not $report.reviewedTargetAliasObserved) {
        Complete-Observation 'NOT RUN' 'reviewed-hotplug-display-alias-not-observed' 2
    }
    if (-not $report.newMonitorObserved) { Complete-Observation 'NOT RUN' 'no-new-monitor-was-observed' 2 }
    if ($expectsRemoval -and -not $topology.expectedRemovalObserved) {
        Complete-Observation 'NOT RUN' 'reviewed-companion-removal-not-observed' 2
    }
    if (-not $report.fullscreenProcessObserved) { Complete-Observation 'FAIL' 'no-fullscreen-process-within-time-limit' 1 }
    Complete-Observation 'FAIL' 'fullscreen-window-placement-not-confirmed' 1
}
catch {
    # Never include exception text: process/session messages can reveal the operator's installation details.
    Complete-Observation 'NOT RUN' 'native-observation-unavailable' 2
}

finally {
    # Release all process handles from the last sample, also on partial or
    # denied observations. They never serve as evidence in a later sample.
    if ($processLease.Count -gt 0) {
        Close-PlayniteObservationProcesses $processLease
    }
}
