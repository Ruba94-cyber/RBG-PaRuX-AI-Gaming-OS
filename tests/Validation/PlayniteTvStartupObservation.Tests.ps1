# Direct fixture harness: this does not dot-source or run the native observer.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tools = Join-Path $PSScriptRoot '../../tools/validation-runs'
. (Join-Path $tools 'playnite-tv-startup-observation-policy.ps1')

$tokens = $null
$issues = $null
$observerAst = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $tools 'watch-playnite-tv-connection.ps1'), [ref]$tokens, [ref]$issues)
if ($issues.Count -gt 0) { throw ($issues -join '; ') }

function Assert-Result($Name, $Actual, $Expected) {
    if ($Actual -cne $Expected) { throw "$Name expected [$Expected], got [$Actual]" }
    Write-Output "PASS: $Name"
}

$aliasCheck = $observerAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.BinaryExpressionAst] -and
        $node.Operator -eq [System.Management.Automation.Language.TokenKind]::Inotmatch -and
        $node.Left.Extent.Text -ceq '$StartupDisplayDevice'
}, $true)
$aliasPattern = $aliasCheck.Right.SafeGetValue()
Assert-Result 'Exact Windows alias format accepted' ('\\.\DISPLAY2' -match $aliasPattern) $true
Assert-Result 'Friendly name cannot be a target alias' ('Living room TV' -match $aliasPattern) $false
Assert-Result 'Alias cannot contain embedded trailing text' ('\\.\DISPLAY2 extra' -match $aliasPattern) $false

function New-Sample {
    @{
        TopologyUnchanged = $true
        PaRuXCount = 1
        PaRuXIdentity = 'p1'
        PlayniteCount = 1
        IsFullscreen = $true
        PlayniteIdentity = 'f1'
        PlayniteStartedBeforePaRuX = $false
        WindowOnTarget = $true
        WindowIdentity = 44L
        Seconds = 1
    }
}

$s = New-PlayniteTvStartupObservation
$d = New-Sample
Assert-Result 'First matching placement does not yet pass' (Update-PlayniteTvStartupObservation -State $s @d) $null
foreach ($sample in @(1.75, 2.5, 3.25)) {
    $d.Seconds = $sample
    $null = Update-PlayniteTvStartupObservation -State $s @d
}
$d.Seconds = 3.99
Assert-Result 'Placement sustained less than three seconds does not pass' (Update-PlayniteTvStartupObservation -State $s @d) $null
$d.Seconds = 4
Assert-Result 'Same identities with stable placement require final recheck' (Update-PlayniteTvStartupObservation -State $s @d) 'CONFIRM STARTUP'

function New-FinalStartup {
    @{ Seconds = 4.25; TopologyUnchanged = $true; PaRuXIdentity = 'p1'; FullscreenIdentity = 'f1';
        WindowBefore = 44L; WindowAfter = 44L }
}
Assert-Result 'Only a fresh matching final observation can confirm startup placement' (
    Confirm-PlayniteTvStartupCandidate $s 44L 4 10 { New-FinalStartup }) 'PASS:one-fullscreen-window-on-target-after-parux-startup'
foreach ($variant in @(
    @{ Name = 'Exact cutoff'; Key = 'Seconds'; Value = 5.0; Reason = 'stale-or-outside-deadline' }
    @{ Name = 'Stalled final acquisition'; Key = 'Seconds'; Value = 5.5; Reason = 'stale-or-outside-deadline' }
    @{ Name = 'Regressed sample clock'; Key = 'Seconds'; Value = 3.9; Reason = 'stale-or-outside-deadline' }
    @{ Name = 'Changed topology'; Key = 'TopologyUnchanged'; Value = $false; Reason = 'changed-or-unconfirmed' }
    @{ Name = 'Replacement PaRuX'; Key = 'PaRuXIdentity'; Value = 'p2'; Reason = 'changed-or-unconfirmed' }
    @{ Name = 'Replacement fullscreen'; Key = 'FullscreenIdentity'; Value = 'f2'; Reason = 'changed-or-unconfirmed' }
    @{ Name = 'Window absent before inventory'; Key = 'WindowBefore'; Value = 0L; Reason = 'changed-or-unconfirmed' }
    @{ Name = 'Window changed after inventory'; Key = 'WindowAfter'; Value = 77L; Reason = 'changed-or-unconfirmed' }
)) {
    $observed = New-FinalStartup
    $observed[$variant.Key] = $variant.Value
    Assert-Result "Startup final guard: $($variant.Name)" (
        Confirm-PlayniteTvStartupCandidate $s 44L 4 5 { $observed }) ('NOT RUN:startup-placement-recheck-' + $variant.Reason)
}
Assert-Result 'An unavailable final acquisition is not a startup pass' (
    Confirm-PlayniteTvStartupCandidate $s 44L 4 10 { throw 'Synthetic inventory unavailable' }) 'NOT RUN:startup-placement-recheck-unavailable'
Assert-Result 'An unrelated window cannot request startup final acquisition' (
    Confirm-PlayniteTvStartupCandidate $s 77L 4 10 { throw 'Unexpected call' }) 'NOT RUN:startup-placement-recheck-unconfirmed'

# The native caller marks the cutoff inclusively. A viable uninterrupted
# dwell still cannot use the sample at that cutoff or after a polling overrun.
foreach ($cutoffSample in @(4, 4.25)) {
    $s = New-PlayniteTvStartupObservation
    $d = New-Sample
    foreach ($seconds in @(1, 1.75, 2.5, 3.5)) {
        $d.Seconds = $seconds
        $null = Update-PlayniteTvStartupObservation -State $s @d
    }
    $d.Seconds = $cutoffSample
    Assert-Result "Deadline sample at ${cutoffSample}s cannot complete placement" (
        Update-PlayniteTvStartupObservation -State $s @d -Deadline) 'FAIL:fullscreen-placement-not-confirmed-after-parux-startup'
    Assert-Result "Deadline sample at ${cutoffSample}s does not extend saved dwell" $s.placement.last 3.5
}

$s = New-PlayniteTvStartupObservation
$d = New-Sample
$null = Update-PlayniteTvStartupObservation -State $s @d
$d.Seconds = 5
Assert-Result 'A delayed sample cannot bridge an unobserved placement gap' (Update-PlayniteTvStartupObservation -State $s @d) $null
foreach ($sample in @(5.75, 6.5, 7.25)) {
    $d.Seconds = $sample
    $null = Update-PlayniteTvStartupObservation -State $s @d
}
$d.Seconds = 8
Assert-Result 'Fresh uninterrupted dwell can request final recheck after a sample gap' (Update-PlayniteTvStartupObservation -State $s @d) 'CONFIRM STARTUP'

$placement = New-PlayniteTvPlacementDwell
$null = Update-PlayniteTvPlacementDwell $placement $true 1 44L
$null = Update-PlayniteTvPlacementDwell $placement $true 2 44L
Assert-Result 'Stale or repeated sample restarts shared placement dwell' (Update-PlayniteTvPlacementDwell $placement $true 2 44L) $false
$null = Update-PlayniteTvPlacementDwell $placement $true 3 44L
Assert-Result 'Invalid clock resets shared placement dwell' (Update-PlayniteTvPlacementDwell $placement $true ([double]::NaN) 44L) $false
Assert-Result 'No accumulated dwell after invalid clock' (Update-PlayniteTvPlacementDwell $placement $true 4 44L) $false

$s = New-PlayniteTvStartupObservation
$d = New-Sample
$null = Update-PlayniteTvStartupObservation -State $s @d
$d.WindowOnTarget = $false
$d.Seconds = 2
$null = Update-PlayniteTvStartupObservation -State $s @d
$d.WindowOnTarget = $true
$d.Seconds = 4
Assert-Result 'Wrong monitor breaks the placement dwell' (Update-PlayniteTvStartupObservation -State $s @d) $null
$d.WindowOnTarget = $false
Assert-Result 'Visible placement not confirmed at deadline' (Update-PlayniteTvStartupObservation -State $s @d -Deadline) 'FAIL:fullscreen-placement-not-confirmed-after-parux-startup'

function Check-Variant($Name, $Expected, [hashtable]$Overrides, [switch]$Deadline, [switch]$AfterObservation) {
    $s = New-PlayniteTvStartupObservation
    $d = New-Sample
    if ($AfterObservation) { $null = Update-PlayniteTvStartupObservation -State $s @d }
    foreach ($key in $Overrides.Keys) { $d[$key] = $Overrides[$key] }
    Assert-Result $Name (Update-PlayniteTvStartupObservation -State $s @d -Deadline:$Deadline) $Expected
}

Check-Variant 'Topology change' 'NOT RUN:target-display-topology-changed' @{ TopologyUnchanged = $false } -AfterObservation
Check-Variant 'Competing PaRuX instance' 'NOT RUN:ambiguous-parux-startup' @{ PaRuXCount = 2 }
Check-Variant 'PaRuX instance changes' 'NOT RUN:parux-startup-identity-changed' @{ PaRuXIdentity = 'p2' } -AfterObservation
Check-Variant 'PaRuX exits before confirmation' 'FAIL:parux-exited-before-placement-confirmation' @{ PaRuXCount = 0 } -AfterObservation
Check-Variant 'Playnite without PaRuX startup' 'NOT RUN:playnite-observed-before-parux' @{ PaRuXCount = 0 }
Check-Variant 'Playnite start timestamp predates PaRuX' 'NOT RUN:playnite-observed-before-parux' @{ PlayniteStartedBeforePaRuX = $true }
Check-Variant 'Neither process started by deadline' 'NOT RUN:no-parux-startup-observed' @{ PaRuXCount = 0; PlayniteCount = 0 } -Deadline
Check-Variant 'Playnite absent after PaRuX startup' 'FAIL:no-fullscreen-process-after-parux-startup' @{ PlayniteCount = 0 } -Deadline
Check-Variant 'Playnite starts in desktop mode' 'FAIL:unexpected-playnite-mode-or-duplicate' @{ IsFullscreen = $false }
Check-Variant 'Competing Playnite instance' 'FAIL:unexpected-playnite-mode-or-duplicate' @{ PlayniteCount = 2 }
Check-Variant 'Playnite restarts before confirmation' 'FAIL:fullscreen-process-changed-during-observation' @{ PlayniteIdentity = 'f2' } -AfterObservation
Check-Variant 'Playnite exits before confirmation' 'FAIL:fullscreen-exited-before-placement-confirmation' @{ PlayniteCount = 0 } -AfterObservation

$companion = '\\.\DISPLAY5'
$target = '\\.\DISPLAY6'
$wrong = '\\.\DISPLAY7'
$topology = New-PlayniteTvHotPlugTopology
Assert-Result 'A removal without an explicit companion remains ambiguous' (Update-PlayniteTvHotPlugTopology $topology @($target) @($companion) '' 1) 'target-display-observation-ambiguous'
$topology = New-PlayniteTvHotPlugTopology
Assert-Result 'Companion removal can arrive first' (Update-PlayniteTvHotPlugTopology $topology @() @($companion) $companion 1) $null
Assert-Result 'Companion removal does not invent a target' $topology.target $null
Assert-Result 'Exact same-burst boundary accepts the TV addition' (Update-PlayniteTvHotPlugTopology $topology @($target) @($companion) $companion 4) $null
Assert-Result 'Both topology observations are recorded' ($topology.expectedRemovalObserved -and $topology.target -ceq $target) $true
Assert-Result 'Companion returning retires the run' (Update-PlayniteTvHotPlugTopology $topology @($target) @() $companion 5) 'target-display-observation-ambiguous'
$topology = New-PlayniteTvHotPlugTopology
Assert-Result 'TV addition can arrive first' (Update-PlayniteTvHotPlugTopology $topology @($target) @() $companion 1) $null
Assert-Result 'Addition alone is not compound topology evidence' $topology.expectedRemovalObserved $false
Assert-Result 'Late companion removal cannot qualify' (Update-PlayniteTvHotPlugTopology $topology @($target) @($companion) $companion 5) 'reviewed-display-transitions-not-in-same-burst'
$topology = New-PlayniteTvHotPlugTopology
Assert-Result 'Other removed monitors are ambiguous' (Update-PlayniteTvHotPlugTopology $topology @($target) @($wrong) $companion 1) 'target-display-observation-ambiguous'
Assert-Result 'Extra TV additions are ambiguous' (Update-PlayniteTvHotPlugTopology $topology @($target,$wrong) @($companion) $companion 1) 'target-display-observation-ambiguous'
$topology = New-PlayniteTvHotPlugTopology
Assert-Result 'A different single added display cannot satisfy explicitly reviewed TV HotPlug' (
    Update-PlayniteTvHotPlugTopology $topology @($wrong) @() '' 1 $target) 'unexpected-hotplug-display-alias'
Assert-Result 'The wrong addition never arms placement' $topology.target $null
Assert-Result 'The reviewed alias can arrive after no topology change' (
    Update-PlayniteTvHotPlugTopology $topology @($target.ToLowerInvariant()) @() '' 2 $target) $null
Assert-Result 'The expected HotPlug display is observed using Windows alias equality' ($topology.target -ieq $target) $true
Assert-Result 'A replacement alias after expected placement remains ambiguous' (
    Update-PlayniteTvHotPlugTopology $topology @($wrong) @() '' 3 $target) 'target-display-observation-ambiguous'

$topology = New-PlayniteTvHotPlugTopology
Assert-Result 'The optional companion still may depart first with a reviewed target' (
    Update-PlayniteTvHotPlugTopology $topology @() @($companion) $companion 1 $target) $null
Assert-Result 'Asserting a companion does not allow an unreviewed new alias' (
    Update-PlayniteTvHotPlugTopology $topology @($wrong) @($companion) $companion 2 $target) 'unexpected-hotplug-display-alias'
Assert-Result 'HotPlug cannot arm while the reviewed target alias is already present' (
    Get-PlayniteHotPlugTargetBaselineIssue @($companion, $target.ToLowerInvariant()) $target $companion) 'reviewed-hotplug-display-alias-already-active'
Assert-Result 'HotPlug cannot review the same alias for addition and removal' (
    Get-PlayniteHotPlugTargetBaselineIssue @($companion) $target $target.ToLowerInvariant()) 'reviewed-hotplug-addition-and-removal-alias-must-differ'
Assert-Result 'A disconnected reviewed alias does not invalidate a stable baseline' (
    Get-PlayniteHotPlugTargetBaselineIssue @($companion) $target $companion) $null

$source = $observerAst.Extent.Text
Assert-Result 'Native HotPlug binds the reviewed alias before arming and forwards it into the exact topology policy' (
    $source.IndexOf('Get-PlayniteHotPlugTargetBaselineIssue $monitors $expectedHotPlugDisplay', [StringComparison]::Ordinal) -gt 0 -and
    $source.IndexOf('Get-PlayniteHotPlugTargetBaselineIssue $monitors $expectedHotPlugDisplay', [StringComparison]::Ordinal) -lt
        $source.IndexOf('ARMED. Connect', [StringComparison]::Ordinal) -and
    $source.Contains('Update-PlayniteTvHotPlugTopology $topology $added $removed $ExpectedRemovedDisplay $elapsed $expectedHotPlugDisplay')) $true
Assert-Result 'A distinct HotPlug report marks evidence as alias-only and refuses a missing target at deadline' (
    $source.Contains("reviewed-display-alias-hotplug-observation") -and
    $source.Contains("windows-display-alias-only-not-physical-identity") -and
    $source.Contains("reviewed-hotplug-display-alias-not-observed")) $true
Assert-Result 'Expected companion removal uses the same exact Windows alias constraint' (
    $source.Contains('$ExpectedRemovedDisplay -notmatch ' + "'" + $aliasPattern + "'")) $true
Assert-Result 'HotPlug requires the original PaRuX instance throughout observation' (
    $source.Contains("Get-ObservedProcessIdentity " + '$currentPaRuX[0]') -and $source.Contains('parux-hotplug-identity-changed')) $true
Assert-Result 'Window dwell requires the expected companion observation' (
    $source.Contains('($expectsRemoval -and -not $topology.expectedRemovalObserved))') -and
    $source.Contains('Update-PlayniteHotPlugPlacementDwell $placement $matchesPlacement $sampleStarted $sampleCompleted')) $true

$placement = New-PlayniteTvPlacementDwell
foreach ($seconds in @(1, 2, 3)) {
    $null = Update-PlayniteTvPlacementDwell $placement $true $seconds 11L
}
Assert-Result 'Same process handoff cannot carry dwell to another window' (Update-PlayniteTvPlacementDwell $placement $true 4 22L) $false
foreach ($seconds in @(5, 6)) {
    $null = Update-PlayniteTvPlacementDwell $placement $true $seconds 22L
}
Assert-Result 'Replacement window can establish its own full new dwell' (Update-PlayniteTvPlacementDwell $placement $true 7 22L) $true

$placement = New-PlayniteTvPlacementDwell
foreach ($seconds in @(1, 2, 3)) {
    $null = Update-PlayniteTvPlacementDwell $placement $true $seconds 11L
}
Assert-Result 'Unknown zero window is not positive placement evidence' (Update-PlayniteTvPlacementDwell $placement $true 4 0L) $false
Assert-Result 'Reappearing prior handle has no retained dwell credit' (Update-PlayniteTvPlacementDwell $placement $true 5 11L) $false

$s = New-PlayniteTvStartupObservation
$d = New-Sample
foreach ($seconds in @(1, 2, 3)) {
    $d.Seconds = $seconds
    $null = Update-PlayniteTvStartupObservation -State $s @d
}
$d.Seconds = 4
$d.WindowIdentity = 55L
Assert-Result 'Startup cannot finish on a replacement window' (Update-PlayniteTvStartupObservation -State $s @d) $null
$d.Seconds = 5
$d.WindowIdentity = 0L
Assert-Result 'Absent startup window cannot be marked visible' (Update-PlayniteTvStartupObservation -State $s @d) $null
Assert-Result 'Startup receipt does not mark zero window visible' $s.visibleOnTarget $false
Assert-Result 'Startup monitor query and dwell consume the same captured handle' (
    $source.Contains('$window = $playniteApp.MainWindowHandle') -and
    $source.Contains('::WindowMonitor($window, [uint32]$playniteApp.Id)') -and
    $source.Contains('-WindowIdentity ($window.ToInt64())')) $true
$startupFinal = $source.Substring($source.IndexOf('Confirm-PlayniteTvStartupCandidate $startupState', [StringComparison]::Ordinal))
$startupFinal = $startupFinal.Substring(0, $startupFinal.IndexOf('$report.paRuXStartupObserved', [StringComparison]::Ordinal))
$startupWindowBefore = $startupFinal.IndexOf('$windowBefore = Get-ObservedStartupWindow', [StringComparison]::Ordinal)
$startupFreshPaRuX = $startupFinal.IndexOf('$runningPaRuX = @(Get-ObservedPaRuX)', [StringComparison]::Ordinal)
$startupFreshPlaynite = $startupFinal.IndexOf('$runningPlaynite = @(Get-ObservedPlaynite)', [StringComparison]::Ordinal)
$startupFreshTopology = $startupFinal.IndexOf('ActiveMonitors()', [StringComparison]::Ordinal)
$startupWindowAfter = $startupFinal.IndexOf('Get-ObservedStartupWindow $runningPlaynite[0]', [StringComparison]::Ordinal)
Assert-Result 'Native final startup evidence brackets fresh inventories with the exact startup window' (
    $startupWindowBefore -ge 0 -and $startupWindowBefore -lt $startupFreshPaRuX -and
    $startupFreshPaRuX -lt $startupFreshPlaynite -and $startupFreshPlaynite -lt $startupFreshTopology -and
    $startupFreshTopology -lt $startupWindowAfter) $true

Assert-Result 'HotPlug monitor query and dwell consume the same captured handle' (
    $source.Contains('$window = $process.MainWindowHandle') -and
    $source.Contains('::WindowMonitor($window, [uint32]$process.Id)') -and
    $source.Contains('Update-PlayniteHotPlugPlacementDwell $placement $matchesPlacement $sampleStarted $sampleCompleted ($window.ToInt64())')) $true

# Extract the exact passive loop to enforce observation time wiring without
# starting the observer or executing Windows APIs.
$hotPlugLoop = $observerAst.Find({param($node)
    $node -is [System.Management.Automation.Language.WhileStatementAst] -and
        $node.Extent.Text.Contains('$placement $matchesPlacement') -and
        $node.Extent.Text.Contains('WindowMonitor($window, [uint32]$process.Id)')
}, $true).Extent.Text
$startMark = $hotPlugLoop.IndexOf('$sampleStarted = $clock.Elapsed.TotalSeconds', [StringComparison]::Ordinal)
$topologyMark = $hotPlugLoop.IndexOf('$samples = @([ParuxPlayniteTvObservation]::ActiveMonitors())', [StringComparison]::Ordinal)
$windowMark = $hotPlugLoop.IndexOf('::WindowMonitor($window, [uint32]$process.Id)', [StringComparison]::Ordinal)
$finishMark = $hotPlugLoop.IndexOf('$sampleCompleted = $clock.Elapsed.TotalSeconds', [StringComparison]::Ordinal)
$deadlineMark = $hotPlugLoop.IndexOf('if ($sampleCompleted -ge $TimeoutSeconds) { break }', [StringComparison]::Ordinal)
$decisionMark = $hotPlugLoop.IndexOf('Update-PlayniteHotPlugPlacementDwell', [StringComparison]::Ordinal)
Assert-Result 'HotPlug bounds the whole topology-to-window acquisition' (
    0 -le $startMark -and $startMark -lt $topologyMark -and
    $topologyMark -lt $windowMark -and $windowMark -lt $finishMark) $true
Assert-Result 'HotPlug refuses an exact or overshot deadline after the native window read' (
    0 -le $finishMark -and $finishMark -lt $deadlineMark -and $deadlineMark -lt $decisionMark) $true

$placement = New-PlayniteTvPlacementDwell
foreach ($seconds in @(1, 2, 3)) {
    $null = Update-PlayniteHotPlugPlacementDwell $placement $true ($seconds - 0.1) $seconds 11L
}
Assert-Result 'A delayed acquisition cannot bridge the dwell even if its completion looks timely' (
    Update-PlayniteHotPlugPlacementDwell $placement $true 2.8 4 11L) $false
Assert-Result 'Delayed acquisition clears prior dwell' $placement.last $null
foreach ($seconds in @(5, 6, 7)) {
    $null = Update-PlayniteHotPlugPlacementDwell $placement $true ($seconds - 0.1) $seconds 11L
}
Assert-Result 'A complete fresh interval can still confirm HotPlug placement' (
    Update-PlayniteHotPlugPlacementDwell $placement $true 7.9 8 11L) $true

function New-SwitchSample {
    @{
        TopologyUnchanged = $true; PaRuXIdentity = 'p1'
        DesktopIdentities = @(); FullscreenIdentities = @('f1')
        FullscreenMatchesInstallation = $true; FullscreenForegroundOnTarget = 44L
        PaRuXForegroundWindow = 0L; Seconds = 1
    }
}
function Confirm-Switch($State, $Sample) {
    $result = $null
    foreach ($t in 1..4) {
        $Sample.Seconds = $t
        $result = Update-PlayniteControllerSwitchObservation -State $State @Sample
    }
    $result
}
$s = New-PlayniteControllerSwitchObservation 'p1' 'd1'
$d = New-SwitchSample
Assert-Result 'New switch observes its own target dwell before requesting close' (Confirm-Switch $s $d) 'AWAIT CLOSE'
$d.FullscreenIdentities = @()
$d.FullscreenForegroundOnTarget = 0L
$d.PaRuXForegroundWindow = 77L
foreach ($t in 1..3) {
    $d.Seconds = $t
    Assert-Result "No foreground PASS at return sample $t" (Update-PlayniteControllerSwitchObservation -State $s @d) $null
}
$d.Seconds = 4
Assert-Result 'Stable PaRuX focus after closure is still only a return candidate' (
    Update-PlayniteControllerSwitchObservation -State $s @d) 'CONFIRM RETURN'

function New-FinalReturn {
    @{
        Seconds = 4.25; TopologyUnchanged = $true; PlaynitePresent = $false
        PaRuXIdentity = 'p1'; ForegroundBefore = 77L; ForegroundAfter = 77L
    }
}
Assert-Result 'Fresh empty inventory bracketed by the same PaRuX focus can qualify' (
    Confirm-PlayniteControllerReturnCandidate $s 77L 4 10 { New-FinalReturn }
    ) 'PASS:fullscreen-switch-target-and-parux-foreground-return-observed'
foreach ($variant in @(
    @{ Name = 'Playnite reappears after the last normal poll'; Key = 'PlaynitePresent'; Value = $true; Reason = 'playnite-reappeared-at-foreground-return' },
    @{ Name = 'New display appears during final read'; Key = 'TopologyUnchanged'; Value = $false; Reason = 'target-display-topology-changed' },
    @{ Name = 'Replacement PaRuX process cannot attest focus'; Key = 'PaRuXIdentity'; Value = 'p2'; Reason = 'foreground-return-recheck-unconfirmed' },
    @{ Name = 'Another window before inventory cannot qualify'; Key = 'ForegroundBefore'; Value = 88L; Reason = 'foreground-return-recheck-unconfirmed' },
    @{ Name = 'Foreground changed after inventory'; Key = 'ForegroundAfter'; Value = 88L; Reason = 'foreground-return-recheck-unconfirmed' },
    @{ Name = 'Final read finished after the deadline'; Key = 'Seconds'; Value = 10.1; Reason = 'foreground-return-recheck-outside-observation-window' },
    @{ Name = 'Final read took too long to represent the candidate'; Key = 'Seconds'; Value = 5.5; Reason = 'foreground-return-recheck-outside-observation-window' },
    @{ Name = 'Final clock regressed before candidate'; Key = 'Seconds'; Value = 3.9; Reason = 'foreground-return-recheck-outside-observation-window' },
    @{ Name = 'Incomplete focus result cannot look like success'; Key = 'ForegroundAfter'; Value = $null; Reason = 'foreground-return-recheck-unavailable' })) {
    $observed = New-FinalReturn
    $observed[$variant.Key] = $variant.Value
    Assert-Result $variant.Name (Confirm-PlayniteControllerReturnCandidate $s 77L 4 10 { $observed }) ('NOT RUN:' + $variant.Reason)
}
Assert-Result 'Failed exact return query cannot certify a previously sampled closure' (
    Confirm-PlayniteControllerReturnCandidate $s 77L 4 10 { throw 'Synthetic inventory unavailable' }
    ) 'NOT RUN:foreground-return-recheck-unavailable'
Assert-Result 'Another window cannot be substituted for the candidate witness' (
    Confirm-PlayniteControllerReturnCandidate $s 88L 4 10 { throw 'The recheck must not be run' }
    ) 'NOT RUN:foreground-return-recheck-unconfirmed'

$s = New-PlayniteControllerSwitchObservation 'p1' 'd1'
$d = New-SwitchSample
$d.DesktopIdentities = @('d1')
Assert-Result 'Concurrent original Desktop does not accrue fullscreen placement dwell' (Confirm-Switch $s $d) $null
Assert-Result 'Fullscreen does not certify a switch when Desktop never exits' (
    Update-PlayniteControllerSwitchObservation -State $s @d -Deadline) 'FAIL:desktop-did-not-exit'
$d.FullscreenIdentities = @()
$s = New-PlayniteControllerSwitchObservation 'p1' 'd1'
Assert-Result 'No observed switch does not claim a controller failure' (
    Update-PlayniteControllerSwitchObservation -State $s @d -Deadline) 'NOT RUN:no-switch-observed'

function Check-SwitchVariant($Name, $Expected, [hashtable]$Overrides, [switch]$AfterFirst, [switch]$AfterPlaced, [switch]$Deadline) {
    $s = New-PlayniteControllerSwitchObservation 'p1' 'd1'
    $d = New-SwitchSample
    if ($AfterFirst) { $null = Update-PlayniteControllerSwitchObservation -State $s @d }
    if ($AfterPlaced) { $null = Confirm-Switch $s $d }
    foreach ($key in $Overrides.Keys) { $d[$key] = $Overrides[$key] }
    Assert-Result $Name (Update-PlayniteControllerSwitchObservation -State $s @d -Deadline:$Deadline) $Expected
}

Check-SwitchVariant 'Changing topology invalidates the switch sample' 'NOT RUN:target-display-topology-changed' @{ TopologyUnchanged = $false } -AfterFirst
Check-SwitchVariant 'Another PaRuX cannot supply the return focus' 'NOT RUN:parux-identity-changed-or-ambiguous' @{ PaRuXIdentity = 'p2' } -AfterPlaced
Check-SwitchVariant 'Ambiguous instances do not establish fullscreen' 'NOT RUN:ambiguous-playnite-processes' @{ FullscreenIdentities = @('f1','f2') }
Check-SwitchVariant 'Different installation is not the eligible fullscreen' 'NOT RUN:fullscreen-installation-or-identity-not-correlated' @{ FullscreenMatchesInstallation = $false }
Check-SwitchVariant 'An unrelated Desktop cannot replace the baseline' 'NOT RUN:desktop-reappeared-or-changed' @{ DesktopIdentities = @('d2') }
Check-SwitchVariant 'The exited Desktop cannot reappear during return' 'NOT RUN:desktop-reappeared-or-changed' @{ DesktopIdentities = @('d1') } -AfterPlaced
Check-SwitchVariant 'A recycled Fullscreen identity cannot extend placement' 'NOT RUN:fullscreen-reappeared-or-changed' @{ FullscreenIdentities = @('f2') } -AfterFirst
Check-SwitchVariant 'Fullscreen exit before target dwell cannot qualify' 'FAIL:fullscreen-exited-before-target-placement' @{ FullscreenIdentities = @() } -AfterFirst
Check-SwitchVariant 'A wrong monitor or background window cannot pass' 'FAIL:fullscreen-foreground-on-target-not-confirmed' @{ FullscreenForegroundOnTarget = 0 } -Deadline
Check-SwitchVariant 'No observed closure is not proof of a return failure' 'NOT RUN:no-fullscreen-closure-observed' @{} -AfterPlaced -Deadline
Check-SwitchVariant 'Observed closure without PaRuX focus fails' 'FAIL:parux-foreground-return-not-confirmed' @{ FullscreenIdentities = @() } -AfterPlaced -Deadline

$s = New-PlayniteControllerSwitchObservation 'p1' 'd1'
$d = New-SwitchSample
$null = Confirm-Switch $s $d
$d.FullscreenIdentities = @()
$d.PaRuXForegroundWindow = 88L
foreach ($t in 1..3) {
    $d.Seconds = $t
    $null = Update-PlayniteControllerSwitchObservation -State $s @d
}
$d.Seconds = 4
$d.PaRuXForegroundWindow = 99L
Assert-Result 'A different foreground window cannot inherit return dwell' (
    Update-PlayniteControllerSwitchObservation -State $s @d) $null
$d.FullscreenIdentities = @('f1')
Assert-Result 'A reappearing fullscreen after closure retires the run' (
    Update-PlayniteControllerSwitchObservation -State $s @d) 'NOT RUN:fullscreen-reappeared-or-changed'

# Compile only the read-only Windows observer declaration; no P/Invoke is called.
$native = $observerAst.Find({param($node)
    $node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
        $node.Value -like '*public static class ParuxPlayniteTvObservation*'
}, $true)
if (-not $native) { throw 'Native observation declaration not found.' }
Add-Type -TypeDefinition $native.Value -ErrorAction Stop
Assert-Result 'Observer native declarations compile without invoking Windows' ($null -ne ('ParuxPlayniteTvObservation' -as [type])) $true
Assert-Result 'Both phases use the read-only identity-bound foreground observer' (
    $source.Contains('Get-ObservedForegroundWindow $app $fullscreenSample[0] $StartupDisplayDevice') -and
    $source.Contains("Get-ObservedForegroundWindow " + '$parux[0] $paruxSample') -and
    $source.Contains('$Process.MainWindowHandle -ne $handle')) $true
$confirm = $source.IndexOf('Confirm-PlayniteControllerReturnCandidate $state $paruxWindow $elapsed $TimeoutSeconds', [StringComparison]::Ordinal)
$inventory = $source.IndexOf('$playnitePresent = @(Get-ObservedPlaynite).Count -ne 0', $confirm, [StringComparison]::Ordinal)
$observer = $source.IndexOf('$after = if ($before -ne 0)', $confirm, [StringComparison]::Ordinal)
$reportReturn = $source.IndexOf('$report.exactPaRuXForegroundReturnConfirmed =', $confirm, [StringComparison]::Ordinal)
Assert-Result 'Native terminal controller witness uses a fresh inventory bracket before reporting focus' (
    $confirm -ge 0 -and $inventory -gt $confirm -and $observer -gt $inventory -and $reportReturn -gt $observer -and
    $source.Substring($confirm, $inventory - $confirm).Contains('Get-ObservedForegroundWindow $sameApp[0] $paruxIdentity')) $true
Assert-Result 'Observer does not inject input, start an app, or take focus' (
    $source -notmatch '(?i)\b(?:SendInput|SendKeys|Start-Process|SetForegroundWindow|SwitchToThisWindow)\b') $true

# The native observer never consumes a partial process sample as a closure.
$empty = @(Get-PlayniteObservationProcesses @('Playnite.FullscreenApp', 'Playnite.DesktopApp') 12 { })
Assert-Result 'Successful empty inventory remains genuine absence' $empty.Count 0
$sameSessionOnly = @(Get-PlayniteObservationProcesses @('Playnite.FullscreenApp', 'Playnite.DesktopApp') 12 {
    param($Name)
    [pscustomobject]@{ SessionId = 0; Name = 'different session' }
    if ($Name -eq 'Playnite.FullscreenApp') { [pscustomobject]@{ SessionId = 12; Name = 'same session' } }
})
Assert-Result 'Only same-session executable observations are emitted' $sameSessionOnly.Count 1
Assert-Result 'Observed process identity object is retained' $sameSessionOnly[0].Name 'same session'
foreach ($failure in @('query', 'session', 'nonterminating')) {
    $emitted = [System.Collections.Generic.List[object]]::new()
    $caught = $false
    try {
        Get-PlayniteObservationProcesses @('Playnite.FullscreenApp', 'Playnite.DesktopApp') 12 {
            param($Name)
            if ($Name -eq 'Playnite.FullscreenApp') { return [pscustomobject]@{ SessionId = 12 } }
            switch ($failure) {
                'query' { throw 'synthetic absent-versus-unknown query' }
                'session' { [pscustomobject]@{ SessionId = $null } }
                'nonterminating' { Write-Error 'synthetic command error' }
            }
        } | ForEach-Object { $emitted.Add($_) }
    } catch { $caught = $true }
    Assert-Result "$failure input is not treated as no processes" $caught $true
    Assert-Result "$failure input never publishes partial scan rows" $emitted.Count 0
}
$observerText = $observerAst.Extent.Text
Assert-Result 'All process sample wrappers use successful named queries rather than suppressed errors' (
    $observerText.Contains('[Diagnostics.Process]::GetProcessesByName($Name)') -and
    $observerText.Contains("Get-PlayniteObservationProcesses @('Playnite.FullscreenApp', 'Playnite.DesktopApp')") -and
    $observerText.Contains("Get-PlayniteObservationProcesses @('PaRuX')") -and
    $observerText.Contains("Complete-Observation 'NOT RUN' 'native-observation-unavailable' 2") -and
    -not $observerText.Contains('Get-Process -Name')) $true

class FakeDisposableProcess : System.IDisposable {
    [object]$SessionId
    [bool]$Disposed
    FakeDisposableProcess([object]$session) { $this.SessionId = $session }
    [void] Dispose() { $this.Disposed = $true }
}
$lease = [System.Collections.Generic.List[System.IDisposable]]::new()
$foreign = [FakeDisposableProcess]::new(1)
$denied = [FakeDisposableProcess]::new($null)
$valid = [FakeDisposableProcess]::new(12)
try {
    Get-PlayniteObservationProcesses @('Playnite.FullscreenApp', 'Playnite.DesktopApp') 12 {
        param($Name)
        if ($Name -eq 'Playnite.FullscreenApp') { return $foreign }
        return @($denied, $valid)
    } $lease
    throw 'Invalid sample must not return.'
} catch {
    Assert-Result 'Every returned process remains held for disposal after an invalid session read' $lease.Count 3
} finally {
    Close-PlayniteObservationProcesses $lease
}
Assert-Result 'Foreign, bad and not yet inspected process objects were all disposed' (
    $foreign.Disposed -and $denied.Disposed -and $valid.Disposed -and $lease.Count -eq 0) $true

# A complete dwell is not a PASS if this final topology or window has changed.
$placement = @{ since = 1.0; last = 4.0; windowIdentity = 42L }
$stable = @{
    Seconds = 4.25; TopologyUnchanged = $true; PaRuXIdentity = 'app'; FullscreenIdentity = 'full'
    WindowBefore = 42L; WindowAfter = 42L
}
$pass = 'PASS:one-fullscreen-process-with-visible-window-on-new-monitor'
$changed = 'NOT RUN:hotplug-placement-recheck-changed-or-unconfirmed'
$unavailable = 'NOT RUN:hotplug-placement-recheck-unavailable'
$late = 'NOT RUN:hotplug-placement-recheck-outside-observation-window'
foreach ($case in @(
    @{ name = 'stable'; key = ''; value = ''; expected = $pass },
    @{ name = 'topology changed'; key = 'TopologyUnchanged'; value = $false; expected = $changed },
    @{ name = 'untyped topology'; key = 'TopologyUnchanged'; value = 'false'; expected = $unavailable },
    @{ name = 'replacement PaRuX'; key = 'PaRuXIdentity'; value = 'app2'; expected = $changed },
    @{ name = 'replacement Fullscreen'; key = 'FullscreenIdentity'; value = 'full2'; expected = $changed },
    @{ name = 'wrong starting window'; key = 'WindowBefore'; value = 0L; expected = $changed },
    @{ name = 'wrong ending window'; key = 'WindowAfter'; value = 43L; expected = $changed },
    @{ name = 'deadline'; key = 'Seconds'; value = 5.0; expected = $late },
    @{ name = 'clock regressed'; key = 'Seconds'; value = 3.9; expected = $late }
)) {
    $observed = $stable.Clone()
    if ($case.key) { $observed[$case.key] = $case.value }
    Assert-Result "HotPlug final check: $($case.name)" (
        Confirm-PlayniteHotPlugPlacementCandidate $placement 42L 4.0 5.0 'app' 'full' { $observed }) $case.expected
}
Assert-Result 'HotPlug final read failure cannot confirm placement' (
    Confirm-PlayniteHotPlugPlacementCandidate $placement 42L 4.0 5.0 'app' 'full' { throw 'Synthetic failure' }) $unavailable
Assert-Result 'HotPlug live PASS runs only through the final same-window confirmation' (
    $source.Contains('Confirm-PlayniteHotPlugPlacementCandidate $placement ($window.ToInt64()) $sampleCompleted') -and
    $source.Contains('Get-ObservedStartupWindow $process $identity $tv') -and
    $source.Contains('Get-ObservedStartupWindow $runningPlaynite[0] $identity $tv') -and
    -not $source.Contains("Complete-Observation 'PASS' 'one-fullscreen-process-with-visible-window-on-new-monitor'")) $true

# Direct passive non-target playback, never start the native observer.
$selectedAliasCheck = $observerAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.BinaryExpressionAst] -and
        $node.Operator -eq [System.Management.Automation.Language.TokenKind]::Inotmatch -and
        $node.Left.Extent.Text -ceq '$ExcludedSelectedDisplay'
}, $true)
Assert-Result 'Explicit excluded alias uses the same canonical Windows alias syntax' (
    $null -ne $selectedAliasCheck -and $selectedAliasCheck.Right.SafeGetValue() -ceq $aliasPattern) $true

function New-NonTargetFixtureState { @{ since = $null; last = $null; addedObserved = $false } }
function Read-NonTargetFixture {
    param([hashtable]$State, [string[]]$Before = @('base','added'), [string[]]$After = @('base','added'),
        [double]$Started = 1, [double]$Completed = 1.1, [int]$Processes = 0,
        [bool]$SamePaRuX = $true, [double]$Deadline = 45,
        [string[]]$Baseline = @('base'))
    Update-PlayniteNonTargetHotPlugObservation $State $Baseline 'added' 'excluded' $Before $After `
        $SamePaRuX $Processes $Started $Completed $Deadline
}
$initialNegative = New-NonTargetFixtureState
Assert-Result 'Non-target absence with no observed addition does not count' (
    Read-NonTargetFixture $initialNegative -Before @('base') -After @('base')) $null
Assert-Result 'Coherent in-flight reviewed addition earns no dwell' (
    Read-NonTargetFixture $initialNegative -Before @('base') -After @('base','added') -Started 1.3 -Completed 1.4) $null
Assert-Result 'In-flight addition was not confirmed' $initialNegative.addedObserved $false
Assert-Result 'A complete same-scope sample starts the clock' (
    Read-NonTargetFixture $initialNegative -Started 1.6 -Completed 1.7) $null
Assert-Result 'Only the reviewed non-target addition was observed' $initialNegative.addedObserved $true
for ($i = 1; $i -lt 30; $i++) {
    Assert-Result "Non-target half-second sample $i cannot pass early" (
        Read-NonTargetFixture $initialNegative -Started (1.6 + $i / 2.0) -Completed (1.7 + $i / 2.0)) $null
}
Assert-Result '15 seconds of coherent samples qualifies only bounded absence' (
    Read-NonTargetFixture $initialNegative -Started 16.6 -Completed 16.7) 'PASS:no-playnite-observed-in-bounded-non-target-dwell'
Assert-Result 'A confirmed process on the exact wrong-target scope contradicts the observation' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -Processes 1) 'FAIL:playnite-observed-with-only-the-reviewed-non-target-added'
Assert-Result 'A process before the wrong-target addition is ambiguous' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -Before @('base') -After @('base') -Processes 1) 'NOT RUN:playnite-observed-before-non-target-addition'
Assert-Result 'A selected alias even in just the second bracket invalidates attribution' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -After @('base','added','excluded') -Processes 1) 'NOT RUN:reviewed-excluded-alias-appeared'
Assert-Result 'A different new alias cannot supply this observation' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -Before @('base','other') -After @('base','other')) 'NOT RUN:non-target-topology-unconfirmed-or-changed'
Assert-Result 'A removed companion disqualifies this one-addition lane' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -Before @('added') -After @('added')) 'NOT RUN:non-target-topology-unconfirmed-or-changed'
Assert-Result 'A reviewed alias already in the baseline is disqualified' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -Baseline @('base','added')) 'NOT RUN:non-target-baseline-unavailable'
Assert-Result 'Process observation by a replaced PaRuX instance cannot pass or fail' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -SamePaRuX $false -Processes 1) 'NOT RUN:parux-hotplug-identity-changed'
Assert-Result 'An overlong sample cannot count even with matching alias brackets' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -Completed 2.1) 'NOT RUN:non-target-continuous-sampling-unavailable'
Assert-Result 'A reached deadline cannot confirm' (
    Read-NonTargetFixture (New-NonTargetFixtureState) -Deadline 1.1) 'NOT RUN:non-target-continuous-sampling-unavailable'
Assert-Result 'A post-add unobserved gap is not credited' (
    Read-NonTargetFixture @{ since = 1.1; last = 1.1; addedObserved = $true } -Started 2.5 -Completed 2.6) 'NOT RUN:non-target-continuous-sampling-unavailable'
Assert-Result 'A replaced topology cannot merely restart a positive witness' (
    Read-NonTargetFixture @{ since = 1.1; last = 1.1; addedObserved = $true } -Started 1.3 -Completed 1.4 -Before @('base') -After @('base')) 'NOT RUN:non-target-topology-unconfirmed-or-changed'
Assert-Result 'A backward clock cannot complete a dwell' (
    Read-NonTargetFixture @{ since = 1.1; last = 2; addedObserved = $true } -Started 1.8 -Completed 1.9) 'NOT RUN:non-target-continuous-sampling-unavailable'

$productionScope = $source.Substring($source.IndexOf('$state = @{ since = $null; last = $null; addedObserved = $false }'))
$productionScope = $productionScope.Substring(0,$productionScope.IndexOf('if ($expectsRemoval)'))
$readBefore = $productionScope.IndexOf('$before = @([ParuxPlayniteTvObservation]::ActiveMonitors())')
$processRead = $productionScope.IndexOf('$playnite = @(Get-ObservedPlaynite)')
$readAfter = $productionScope.IndexOf('$after = @([ParuxPlayniteTvObservation]::ActiveMonitors())')
$verdictRead = $productionScope.IndexOf('Update-PlayniteNonTargetHotPlugObservation $state $monitors')
Assert-Result 'Live non-target lane brackets the process inventory and uses exactly the tested policy' (
    $readBefore -ge 0 -and $processRead -gt $readBefore -and $readAfter -gt $processRead -and $verdictRead -gt $readAfter -and
    -not $productionScope.Contains("Complete-Observation 'PASS'")) $true
