#requires -Version 7.4
# Load production helpers only. Do not query hardware, reach Core, or run the watcher.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tokens = $null; $errors = $null
$path = Join-Path $PSScriptRoot 'watch-media-assistant-idle.ps1'
. (Join-Path $PSScriptRoot 'reviewed-local-observation.ps1')
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "Watcher syntax error: $errors" }
foreach ($name in @('Get-IdleStampTicks', 'Test-ExactIdleStamp', 'Test-IdleStampAfter', 'Get-SharedIdleTiming', 'Select-NvidiaAdapterSample', 'Test-SameIdleCycle', 'Test-ImageIdleCycle', 'Test-SecondImageCycle', 'Get-ObservedBusyPeak', 'Get-ExplicitIdleStartTransition', 'Test-QuiescentBaselinePair', 'Test-PostReleaseVramSample', 'Test-AssistantRoot', 'Test-SameAssistantRoot', 'Test-ConfirmedNativeAssistantExit')) {
    $definition = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if (-not $definition) { throw "Missing production helper $name" }
    . ([scriptblock]::Create($definition.Extent.Text))
}
$core = '8890ff32-1345-4bdd-8b42-093468e75074'
$restart = 'c5b01477-45a3-4f90-bd7a-287a14dd8d86'
$fixtureRoot = @{ processId = 431; startUtcTicks = 639000000000000000L }
function State([string]$name, $stamp = $null, $cycle = 12, $scope = $core) {
    if ($name -ceq 'idle') { $cycle = $null }
    $row = @{ state = $name; atUtc = $stamp; cycle = $cycle; observationScope = $scope; imageCycle = $(if ($name -cne 'idle') { $true }); assistantUnloaded = $null; cachedModelsReleased = $null }
    if ($name -ceq 'busy') { $row.observedAssistant = $fixtureRoot.Clone() }
    return $row
}
$count = 0
function Check([string]$label, [int]$expected, [int]$actual) {
    if ($expected -ne $actual) { throw "${label}: expected $expected; got $actual." }
    Write-Output "PASS: $label"
    $script:count++
}
$stamp = '2026-01-01T10:00:00.1234001Z'
$later = '2026-01-01T10:00:00.1234002Z'
$busy = State busy $stamp
$idle = State idle
$armed = State armed $later
$released = State released $later
$base = 900
$high = 1600
Check 'pre-busy spike' $base (Get-ObservedBusyPeak $base $high $stamp $idle $idle $fixtureRoot)
Check 'later armed spike' $base (Get-ObservedBusyPeak $base $high $stamp $armed $armed $fixtureRoot)
Check 'terminal spike' $base (Get-ObservedBusyPeak $base $high $stamp $released $released $fixtureRoot)
Check 'begin boundary' $base (Get-ObservedBusyPeak $base $high $stamp $idle $busy $fixtureRoot)
Check 'end boundary' $base (Get-ObservedBusyPeak $base $high $stamp $busy $armed $fixtureRoot)
Check 'missing bracket' $base (Get-ObservedBusyPeak $base $high $stamp $busy $null $fixtureRoot)
Check 'missing stamps' $base (Get-ObservedBusyPeak $base $high $null (State busy) (State busy) $fixtureRoot)
Check 'whitespace stamps' $base (Get-ObservedBusyPeak $base $high ' ' (State busy ' ') (State busy ' ') $fixtureRoot)
Check 'invalid date stamps' $base (Get-ObservedBusyPeak $base $high '2026-02-31T10:00:00Z' (State busy '2026-02-31T10:00:00Z') (State busy '2026-02-31T10:00:00Z') $fixtureRoot)
Check 'busy replaced inside bracket' $base (Get-ObservedBusyPeak $base $high $stamp $busy (State busy $later) $fixtureRoot)
Check 'busy replaced before bracket' $base (Get-ObservedBusyPeak $base $high $stamp (State busy $later) (State busy $later) $fixtureRoot)
Check 'genuine busy spike' $high (Get-ObservedBusyPeak $base $high $stamp $busy $busy $fixtureRoot)
Check 'flat busy bracket' $base (Get-ObservedBusyPeak $base 800 $stamp $busy $busy $fixtureRoot)
$video = State busy $stamp
$video.imageCycle = $false
$unknown = State busy $stamp
$unknown.imageCycle = $null
$truthy = State busy $stamp
$truthy.imageCycle = 'true'
Check 'non-image job cannot establish image peak' $base (Get-ObservedBusyPeak $base $high $stamp $video $video $fixtureRoot)
Check 'absent job evidence cannot establish image peak' $base (Get-ObservedBusyPeak $base $high $stamp $unknown $busy $fixtureRoot)
Check 'non-boolean job evidence cannot establish image peak' $base (Get-ObservedBusyPeak $base $high $stamp $truthy $busy $fixtureRoot)
Check 'classification must remain exact around the sample' $base (Get-ObservedBusyPeak $base $high $stamp $busy $video $fixtureRoot)
Check 'post-job sample cannot supersede proven peak' $high (Get-ObservedBusyPeak $high 2400 $stamp $released $released $fixtureRoot)
$dt = [datetime]::Parse($stamp, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
Check 'parsed UTC busy stamp' $high (Get-ObservedBusyPeak $base $high $dt (State busy $dt) (State busy $dt) $fixtureRoot)
Check 'sub-millisecond busy replacement' $base (Get-ObservedBusyPeak $base $high $dt (State busy $dt) (State busy ($dt.AddTicks(1))) $fixtureRoot)
Check 'timestamp representation changed' $base (Get-ObservedBusyPeak $base $high $dt (State busy $dt) $busy $fixtureRoot)
$noResident = State busy $stamp
$noResident.Remove('observedAssistant')
$otherResident = State busy $stamp
$otherResident.observedAssistant.startUtcTicks++
$invalidResident = State busy $stamp
$invalidResident.observedAssistant.startUtcTicks = [string]$invalidResident.observedAssistant.startUtcTicks
Check 'unknown retained assistant cannot qualify an otherwise genuine peak' $base (Get-ObservedBusyPeak $base $high $stamp $busy $busy $null)
Check 'absent assistant before the sample cannot bracket a peak' $base (Get-ObservedBusyPeak $base $high $stamp $noResident $busy $fixtureRoot)
Check 'absent assistant after the sample cannot bracket a peak' $base (Get-ObservedBusyPeak $base $high $stamp $busy $noResident $fixtureRoot)
Check 'assistant first seen after busy does not qualify the earlier peak' $base (Get-ObservedBusyPeak $base $high $stamp $noResident $noResident $fixtureRoot)
Check 'the same PID with new start evidence cannot qualify a peak' $base (Get-ObservedBusyPeak $base $high $stamp $busy $otherResident $fixtureRoot)
Check 'a different but internally consistent assistant cannot qualify a peak' $base (Get-ObservedBusyPeak $base $high $stamp $otherResident $otherResident $fixtureRoot)
Check 'a string timestamp does not substitute for the exact root receipt' $base (Get-ObservedBusyPeak $base $high $stamp $busy $invalidResident $fixtureRoot)
Check 'a later incomplete bracket leaves an earlier exact peak unchanged' $high (Get-ObservedBusyPeak $high 2400 $stamp $busy $noResident $fixtureRoot)
# A terminal state cannot settle the observed interval without its own strictly later UTC stamp.
Check 'missing armed stamp' 0 ([int](Test-IdleStampAfter $null $stamp))
Check 'same timestamp' 0 ([int](Test-IdleStampAfter $stamp $stamp))
Check 'older terminal state' 0 ([int](Test-IdleStampAfter $stamp $later))
Check 'non-UTC release revision' 0 ([int](Test-IdleStampAfter '2026-01-01T10:00:01' $stamp))
Check 'invalid release revision' 0 ([int](Test-IdleStampAfter '2026-02-31T10:00:01Z' $stamp))
Check 'future ticks in same exact format' 1 ([int](Test-IdleStampAfter $later $stamp))
Check 'future ticks in parsed dates' 1 ([int](Test-IdleStampAfter ($dt.AddTicks(1)) $dt))
Check 'representation switch' 0 ([int](Test-IdleStampAfter $later $dt))
Check 'malformed identical release stamps' 0 ([int](Test-ExactIdleStamp 'bad' 'bad'))
Check 'exact repeated valid release' 1 ([int](Test-ExactIdleStamp $later $later))
$gpu = @{ identity = 'test-adapter'; total = 16000; used = 900 }
function Release($utc, $cache = $true, $assistant = $true, $cycle = 12, $scope = $core) {
    @{ state = 'released'; atUtc = $utc; cachedModelsReleased = $cache; assistantUnloaded = $assistant
        cycle = $cycle; observationScope = $scope; imageCycle = $true }
}
$terminal = Release $later
function Check-Post([string]$label, [bool]$expected, $before, $sample, $after) {
    Check $label ([int]$expected) ([int](Test-PostReleaseVramSample $terminal 'test-adapter' 16000 $before $sample $after))
}
Check-Post 'same confirmed release brackets matching adapter memory' $true $terminal $gpu $terminal
Check-Post 'busy work starts during final memory read' $false $terminal $gpu $busy
Check-Post 'newer release replaces terminal during memory read' $false $terminal $gpu (Release '2026-01-01T10:00:00.1234003Z')
Check-Post 'previous release does not establish the current observation' $false (Release $stamp) $gpu $terminal
Check-Post 'same timestamp is not proof if assistant confirmation is withdrawn' $false $terminal $gpu (Release $later $true $false)
Check-Post 'same timestamp is not proof if cache confirmation is withdrawn' $false $terminal $gpu (Release $later $false $true)
Check-Post 'null confirmation does not establish settlement' $false $terminal $gpu (Release $later $true $null)
Check-Post 'truthy malformed confirmation does not establish settlement' $false (Release $later 'true') $gpu $terminal
Check-Post 'unavailable final read does not establish settlement' $false $terminal $gpu $null
$differentKind = Release $later
$differentKind.imageCycle = $false
Check-Post 'release from a non-image cycle cannot count' $false $differentKind $gpu $terminal
Check-Post 'different adapter cannot establish settlement' $false $terminal @{ identity = 'changed'; total = 16000 } $terminal
Check-Post 'changed capacity cannot establish settlement' $false $terminal @{ identity = 'test-adapter'; total = 8000 } $terminal
function Check-Baseline([string]$label, [bool]$expected, $before, $after) {
    Check $label ([int]$expected) ([int](Test-QuiescentBaselinePair $before $after))
}
Check-Baseline 'initial idle on both sides is a baseline' $true $idle $idle
Check-Baseline 'same earlier terminal receipt is a baseline' $true $terminal $terminal
Check-Baseline 'prior skipped receipt stays a quiescent observation' $true (State skipped $stamp) (State skipped $stamp)
Check-Baseline 'new media work during baseline is not quiescent' $false $idle $busy
Check-Baseline 'job starts and ends during baseline is not quiescent' $false $terminal (Release '2026-01-01T10:00:00.1234003Z')
Check-Baseline 'same armed phase is still not baseline' $false $armed $armed
Check-Baseline 'same busy phase is still not baseline' $false $busy $busy
Check-Baseline 'changed terminal state cannot establish baseline' $false $terminal (State failed $later)
Check-Baseline 'missing baseline status cannot establish stability' $false $idle $null
Check-Baseline 'invalid matching receipt stamps are not stable evidence' $false (Release 'bad') (Release 'bad')
Check-Baseline 'two terminal rows without a receipt are not stable evidence' $false (State released) (State released)
Check-Baseline 'initial idle unexpectedly carries a timestamp' $false (State idle $later) (State idle $later)
function Explicit-Idle($utc, $transition = 12, $scope = $core) {
    $value = State idle $utc $null $scope
    $value.explicitIdleStartTransition = $transition
    return $value
}
$explicitIdle = Explicit-Idle $later
Check-Baseline 'confirmed explicit media start admits stable quiescent mode in the same scope' $true $explicitIdle $explicitIdle
Check-Baseline 'explicit-start receipt survives the same parsed UTC timestamp on wire objects' $true ([pscustomobject](Explicit-Idle $dt)) ([pscustomobject](Explicit-Idle $dt))
Check-Baseline 'identical clock tick of a different explicit start does not match' $false $explicitIdle (Explicit-Idle $later 13)
Check-Baseline 'changed timestamp on the same explicit start does not match' $false $explicitIdle (Explicit-Idle $stamp)
Check-Baseline 'explicit-start observation without valid UTC is not quiescent proof' $false (Explicit-Idle 'bad') (Explicit-Idle 'bad')
Check-Baseline 'explicit-start observation without a timestamp cannot qualify' $false (Explicit-Idle $null) (Explicit-Idle $null)
Check-Baseline 'string-shaped explicit transition is not evidence' $false (Explicit-Idle $later '12') (Explicit-Idle $later '12')
Check-Baseline 'zero explicit transition is not evidence' $false (Explicit-Idle $later 0) (Explicit-Idle $later 0)
Check-Baseline 'transition from another Core does not qualify' $false $explicitIdle (Explicit-Idle $later 12 $restart)
Check-Baseline 'legacy initial idle cannot silently take ownership of explicit idle' $false $explicitIdle $idle
$wrongCycle = Explicit-Idle $later
$wrongCycle.cycle = 12
Check-Baseline 'quiescent explicit idle cannot carry a media job cycle' $false $wrongCycle $wrongCycle
$wrongAck = Explicit-Idle $later
$wrongAck.cachedModelsReleased = $true
Check-Baseline 'quiescent explicit idle is not cache or assistant acknowledgment' $false $wrongAck $wrongAck
$wrongTerminal = Release $later
$wrongTerminal.explicitIdleStartTransition = 12
Check-Baseline 'release receipt cannot carry an explicit idle transition' $false $wrongTerminal $wrongTerminal
Check-Baseline 'same terminal stamp with changed cache evidence cannot establish baseline' $false $terminal (Release $later $false)
Check-Baseline 'same terminal stamp with changed assistant evidence cannot establish baseline' $false $terminal (Release $later $true $false)
$baseline = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -ceq '$baseline'
}, $true).Extent.Text
$beforeAt = $baseline.IndexOf('Test-QuiescentBaselinePair $baselineAnchor $before', [StringComparison]::Ordinal)
$memoryAt = $baseline.IndexOf('$gpu = Read-Vram', [StringComparison]::Ordinal)
$afterAt = $baseline.IndexOf('Test-QuiescentBaselinePair $baselineAnchor $after', [StringComparison]::Ordinal)
Check 'baseline loop brackets memory with one pinned quiescent phase' 1 ([int]($beforeAt -ge 0 -and
    $beforeAt -lt $memoryAt -and $memoryAt -lt $afterAt))
Check-Post 'a different cycle cannot settle an identical terminal timestamp' $false $terminal $gpu (Release $later $true $true 14)
Check-Post 'a restarted Core cannot settle a reused terminal receipt' $false $terminal $gpu (Release $later $true $true 12 $restart)
Check-Baseline 'Core restart during initial idle invalidates baseline' $false $idle (State idle $null $null $restart)
Check 'later arm cannot be attributed to an earlier busy cycle' 0 ([int](Test-SameIdleCycle $busy (State armed $later 14)))
Check 'matching cycle survives Busy to Armed with a changed timestamp' 1 ([int](Test-SameIdleCycle $busy $armed))
Check 'unknown cycle cannot certify settlement' 0 ([int](Test-SameIdleCycle $busy (State released $later $null)))
Check 'a numeric string is not a cycle receipt' 0 ([int](Test-SameIdleCycle $busy (State armed $later '12')))
Check 'equal time on a new busy cycle cannot count toward an old peak' $base (Get-ObservedBusyPeak $base $high $stamp $busy (State busy $stamp 14) $fixtureRoot)
Check 'identical invalid scope does not certify equality' 0 ([int](Test-SameIdleCycle (State busy $stamp 12 'bad') (State armed $later 12 'bad')))
function Check-Timing([string]$label, [string]$expected, $armed, $settled, [double]$observed) {
    $result = Get-SharedIdleTiming $armed $settled $observed
    Check $label 1 ([int]($result.state -ceq $expected))
}
Check-Timing 'the exact shared receipt timeout and bounded polling agree' confirmed $dt ($dt.AddSeconds(600)) 599
Check-Timing 'pre-timeout receipt cannot pass in rounding' unconfirmed $dt ($dt.AddSeconds(600).AddTicks(-1)) 600
Check-Timing 'both independent clocks show early release' early $dt ($dt.AddSeconds(588)) 587
Check-Timing 'clock discontinuity is not early or settled evidence' unconfirmed $dt ($dt.AddSeconds(680)) 602
Check-Timing 'a rapid observation cannot pass on receipt time alone' unconfirmed $dt ($dt.AddSeconds(600)) 589
Check-Timing 'malformed release cannot time a cycle' unconfirmed $dt 'malformed' 602
Check-Timing 'receipt duration may extend beyond the timeout and polling stays consistent' confirmed $dt ($dt.AddSeconds(623)) 627
Check-Timing 'an absent monotonic duration cannot start a cycle' unconfirmed $dt ($dt.AddSeconds(600)) -1
Check-Timing 'a nonfinite monotonic duration never confirms release' unconfirmed $dt ($dt.AddSeconds(600)) ([double]::NaN)
Check-Timing 'same UTC stamps do not prove a shared timeout' unconfirmed $dt $dt 600
$firstUuid = 'GPU-11111111-2222-3333-4444-ABCDEF012345'
$firstNormalized = 'GPU-11111111-2222-3333-4444-abcdef012345'
$otherUuid = 'GPU-aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
$firstGpu = "0, $firstUuid, 900, 16000"
$secondGpu = "1, $otherUuid, 47, 8000"
$admitted = Select-NvidiaAdapterSample $firstGpu -1
Check 'single adapter inventories admit valid canonical identity and counters' 1 ([int]($admitted.identity -ceq $firstNormalized -and
    $admitted.used -eq 900 -and $admitted.total -eq 16000))
$admitted = Select-NvidiaAdapterSample "$firstGpu`r`n$secondGpu`r`n" 1
Check 'explicit index selects the one adapter in a valid multiple-adapter inventory' 1 ([int]($admitted.identity -ceq $otherUuid))
function Check-AdapterRefusal([string]$label, [string]$inventory, [int]$index) {
    $admitted = $true
    try { $null = Select-NvidiaAdapterSample $inventory $index } catch { $admitted = $false }
    Check $label 0 ([int]$admitted)
}
Check-AdapterRefusal 'duplicate physical UUID across indices refuses even explicit selection' "$firstGpu`n1, $firstNormalized, 900, 16000" 0
Check-AdapterRefusal 'duplicate ordinal on another adapter refuses inventory' "$firstGpu`n$secondGpu`n1, GPU-aaaaaaaa-bbbb-cccc-dddd-111111111111, 47, 8000" 0
Check-AdapterRefusal 'more than one adapter requires an explicit selection' "$firstGpu`n$secondGpu" -1
Check-AdapterRefusal 'no matching ordinal is unconfirmed' $firstGpu 1
Check-AdapterRefusal 'hyphen-filled UUID placeholder cannot identify hardware' '0, GPU-------------------------------------, 10, 16000' 0
Check-AdapterRefusal 'all-zero UUID placeholder cannot identify hardware' '0, GPU-00000000-0000-0000-0000-000000000000, 10, 16000' 0
Check-AdapterRefusal 'inconsistent counters on an unselected row make inventory ambiguous' "$firstGpu`n1, $otherUuid, 9000, 8000" 0
$readVram = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Read-Vram'
}, $true).Extent.Text
Check 'native inventory always uses the same strict adapter selector' 1 ([int]($readVram.Contains('Select-NvidiaAdapterSample $output $GpuIndex')))
$source = $ast.Extent.Text
$timingGate = $source.IndexOf('shared-timeout-measurement-unconfirmed', [StringComparison]::Ordinal)
$returnGate = $source.IndexOf('vram-did-not-return-to-baseline-tolerance', [StringComparison]::Ordinal)
$acceptance = $source.IndexOf('shared-release-and-baseline-vram-observed', [StringComparison]::Ordinal)
Check 'valid receipt timing and recovery are required before accepting adapter measurement' 1 ([int]($timingGate -ge 0 -and
    $timingGate -lt $returnGate -and $returnGate -lt $acceptance))
Check 'whole-adapter evidence does not assert assistant process VRAM recovery' 1 ([int]($source.Contains("assistantProcessVram = 'NOT RUN'")))
$timingDefinition = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Test-ContinuousObservation'
}, $true)
Check 'watcher has a continuity gate, independent of the elapsed timeout' 1 ([int]($null -ne $timingDefinition))
. ([scriptblock]::Create($timingDefinition.Extent.Text))
function Check-Continuity([string]$label, [bool]$expected, [double]$seconds, [datetime]$first, [datetime]$last) {
    Check $label ([int]$expected) ([int](Test-ContinuousObservation 30 $seconds $first $last))
}
Check-Continuity 'bounded polling is admitted' $true 34 $dt ($dt.AddSeconds(4))
Check-Continuity 'worst bounded bracket is admitted' $true 50 $dt ($dt.AddSeconds(20))
Check-Continuity 'the full idle interval is never one polling bracket' $false 630 $dt ($dt.AddSeconds(600))
Check-Continuity 'suspension is refused when only UTC advances' $false 33 $dt ($dt.AddSeconds(601))
Check-Continuity 'scheduler stall is refused when only stopwatch advances' $false 61 $dt ($dt.AddSeconds(3))
Check-Continuity 'subsecond overrun is not rounded into the bracket' $false 50.001 $dt ($dt.AddSeconds(20))
Check-Continuity 'backward UTC cannot join samples' $false 33 $dt ($dt.AddTicks(-1))
Check-Continuity 'regressing monotonic clock cannot join samples' $false 29 $dt ($dt.AddSeconds(3))
Check-Continuity 'nonfinite elapsed cannot join samples' $false ([double]::NaN) $dt ($dt.AddSeconds(3))
Check-Continuity 'a non-UTC observation cannot join samples' $false 33 $dt ([datetime]::SpecifyKind($dt, 'Unspecified'))
$watchWhile = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.WhileStatementAst] -and $node.Condition.Extent.Text -like '*1250*'
}, $true).Extent.Text
$postLoop = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left.Extent.Text -ceq '$after' -and $node.Extent.Text.Contains('Test-PostReleaseVramSample')
}, $true).Extent.Text
$checkpointCall = 'Update-ObservationCheckpoint $checkpoint $observationClock'
Check 'baseline brackets every measurement within the cadence' 2 ([regex]::Matches($baseline, [regex]::Escape($checkpointCall)).Count)
Check 'busy and timed-idle observation fence polls and the busy receipt reread' 3 ([regex]::Matches($watchWhile, [regex]::Escape($checkpointCall)).Count)
Check 'all post-release measurements stay inside the same cadence' 2 ([regex]::Matches($postLoop, [regex]::Escape($checkpointCall)).Count)
Check 'gap is unconfirmed, not a pass or a VRAM failure' 1 ([int]($source.Contains("Complete-Observation 'NOT RUN' 'observation-gap-or-clock-discontinuity' 2")))
$checkpointDefinition = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Update-ObservationCheckpoint'
}, $true)
. ([scriptblock]::Create($checkpointDefinition.Extent.Text))
# A local test double prevents exit and records which verdict the real wrapper chose.
function Complete-Observation([string]$state, [string]$reason, [int]$code, [hashtable]$sample = @{}) {
    $script:gapVerdict = @{ state = $state; reason = $reason; code = $code; measured = $sample }
    throw 'checkpoint-test-termination'
}
$clock = [Diagnostics.Stopwatch]::StartNew()
$first = @{ seconds = 0; utc = [datetime]::UtcNow }
$next = Update-ObservationCheckpoint $first $clock
Check 'live cadence wrapper advances both clocks without changing the previous observation' 1 ([int](
    $next.seconds -ge 0 -and $next.utc -ge $first.utc -and $first.seconds -eq 0))
$script:gapVerdict = $null
try {
    $null = Update-ObservationCheckpoint @{ seconds = 0; utc = [datetime]::UtcNow.AddSeconds(-60) } $clock @{ baselineMib = 900 }
} catch {
    if ($_.Exception.Message -cne 'checkpoint-test-termination') { throw }
}
Check 'cadence wrapper stops and preserves existing bounded observations' 1 ([int](
    $null -ne $gapVerdict -and $gapVerdict.state -ceq 'NOT RUN' -and
    $gapVerdict.code -eq 2 -and $gapVerdict.reason -ceq 'observation-gap-or-clock-discontinuity' -and
    $gapVerdict.measured.baselineMib -eq 900))
$firstArmed = '2026-01-01T10:01:00Z'
$secondBusy = State busy '2026-01-01T10:01:30Z' 14
Check 'accept new same-Core image well before the first timeout' 1 ([int](Test-SecondImageCycle $busy $secondBusy $firstArmed 30))
Check 'same image cycle is never a second job' 0 ([int](Test-SecondImageCycle $busy (State busy $secondBusy.atUtc 12) $firstArmed 30))
Check 'older image cycle is never the second job' 0 ([int](Test-SecondImageCycle $busy (State busy $secondBusy.atUtc 10) $firstArmed 30))
Check 'one transition cannot contain the first release and second acquisition' 0 ([int](
    Test-SecondImageCycle $busy (State busy $secondBusy.atUtc 13) $firstArmed 30))
Check 'an intervening unobserved transition prevents two-image attribution' 0 ([int](
    Test-SecondImageCycle $busy (State busy $secondBusy.atUtc 15) $firstArmed 30))
Check 'an entire unobserved job prevents two-image attribution' 0 ([int](
    Test-SecondImageCycle $busy (State busy $secondBusy.atUtc 16) $firstArmed 30))
$boundaryFirst = State busy $busy.atUtc ([long]::MaxValue - 2)
Check 'large consecutive cycles do not require overflow-prone index addition' 1 ([int](
    Test-SecondImageCycle $boundaryFirst (State busy $secondBusy.atUtc ([long]::MaxValue)) $firstArmed 30))
Check 'Core restart cannot establish a second job' 0 ([int](Test-SecondImageCycle $busy (State busy $secondBusy.atUtc 14 $restart) $firstArmed 30))
Check 'already armed is not proof the second job began' 0 ([int](Test-SecondImageCycle $busy (State armed $secondBusy.atUtc 14) $firstArmed 30))
$otherJob = State busy $secondBusy.atUtc 14
$otherJob.imageCycle = $false
Check 'a second job must be an image' 0 ([int](Test-SecondImageCycle $busy $otherJob $firstArmed 30))
Check 'the second job must follow the first arm' 0 ([int](Test-SecondImageCycle $busy $secondBusy $secondBusy.atUtc 30))
Check 'too late to observe the second job in the short window' 0 ([int](Test-SecondImageCycle $busy (State busy '2026-01-01T10:02:01Z' 14) $firstArmed 61))
Check 'wall and monotonic disagree for the second job' 0 ([int](Test-SecondImageCycle $busy $secondBusy $firstArmed 51))
Check 'never accept a second observed image without explicit opt in' 1 ([int]($watchWhile.Contains('-not $TwoImageJobs -or $secondImageObserved')))
Check 'discard first evaluation peak and timing for the final verdict' 1 ([int]($watchWhile -match '(?s)\$secondImageObserved = \$true.*\$busyAt = \$busyStamp = \$busyReceipt = \$armedAt = \$armedStamp = \$null.*\$peak = \$base'))
Check 'first job cannot pass for a requested second job' 1 ([int]($watchWhile.Contains("'second-image-cycle-not-observed'")))
# Run the exact polling loop against inert clocks, synthetic status rows and
# memory samples. Nothing in this probe can start a watcher, runtime or helper.
$polled = [scriptblock]::Create($watchWhile + [Environment]::NewLine +
    '@{ peak = $peak; busyReceipt = $busyReceipt; armedStamp = $armedStamp; elapsed = ($seconds - $armedAt); second = $secondImageObserved }')
$pollFixture = {
    param([int]$SecondCycle, [switch]$UnconfirmedSecond)
    # This inert marker replaces an already retained native handle. The
    # actual loop must not try to open any process in the fixture.
    $assistant = [object]::new()
    $assistantIdentity = $fixtureRoot.Clone()
    $TwoImageJobs = $true
    $secondImageObserved = $false
    $busyAt = $busyStamp = $busyReceipt = $armedAt = $armedStamp = $null
    $clock = @{ Elapsed = @{ TotalSeconds = 0 } }
    $checkpoint = $observationClock = $null
    $device = 'synthetic'
    $total = 16000
    $base = 900
    $peak = $base
    $baselineAnchor = State idle
    $statuses = [Collections.Generic.Queue[object]]::new()
    $firstBusy = State busy '2026-01-01T10:00:00Z' 12
    $secondBusy = State busy '2026-01-01T10:00:04Z' $SecondCycle
    if ($UnconfirmedSecond) { $secondBusy.Remove('observedAssistant') }
    foreach ($row in @($firstBusy, $firstBusy, (State armed '2026-01-01T10:00:02Z' 12),
            $secondBusy, $secondBusy, (State armed '2026-01-01T10:00:06Z' $SecondCycle), (State released '2026-01-01T10:10:06Z' $SecondCycle))) {
        $statuses.Enqueue($row)
    }
    function Read-IdleStatus { return $statuses.Dequeue() }
    function Read-Vram {
        $used = switch ($clock.Elapsed.TotalSeconds) { 0 { 3500 }; 4 { 1350 }; default { 900 } }
        return @{ identity = $device; total = $total; used = $used }
    }
    function Update-ObservationCheckpoint($previous, $ignored) { return $previous }
    function Start-Sleep([int]$Seconds) {
        $clock.Elapsed.TotalSeconds += $(if ($clock.Elapsed.TotalSeconds -eq 6) { 600 } else { $Seconds })
    }
    function Write-Information($MessageData, $InformationAction) {}
    function Complete-Observation($state, $reason, $code) { throw "$state/${reason}/$code" }
    & $polled
}
$pollResult = & $pollFixture 14
Check 'exact observer transitions from first arm to second using only the second peak and timeout' 1 ([int](
    $pollResult.second -and $pollResult.peak -eq 1350 -and $pollResult.busyReceipt.cycle -eq 14 -and
    $pollResult.armedStamp -ceq '2026-01-01T10:00:06Z' -and $pollResult.elapsed -eq 600))
$secondMissing = & $pollFixture 14 -UnconfirmedSecond
Check 'exact observer cannot borrow the first peak when the second cycle has no assistant overlap' 1 ([int](
    $secondMissing.second -and $secondMissing.peak -eq 900 -and $secondMissing.busyReceipt.cycle -eq 14))
$interrupted = $null
try { $null = & $pollFixture 16 } catch { $interrupted = $_.Exception.Message }
Check 'exact polling refuses an unobserved intervening job instead of crediting a second peak' 1 ([int](
    $interrupted -ceq 'NOT RUN/another-media-job-started/2'))
$expectedRoot = @{ processId = 431; startUtcTicks = 639000000000000000L }
$terminalRoot = State released '2026-01-01T10:10:00Z' 14
$terminalRoot.assistantUnloaded = $true
$terminalRoot.exitedAssistant = $expectedRoot.Clone()
Check 'an exact receipt and a positive independent handle exit are both required' 1 ([int](
    Test-ConfirmedNativeAssistantExit $expectedRoot $terminalRoot $true))
Check 'an unknown or failed wait is not a positive observation' 0 ([int](
    Test-ConfirmedNativeAssistantExit $expectedRoot $terminalRoot $null))
Check 'a nonsignalled original handle cannot credit a Core claim' 0 ([int](
    Test-ConfirmedNativeAssistantExit $expectedRoot $terminalRoot $false))
Check 'string states cannot fake a signalled OS handle' 0 ([int](
    Test-ConfirmedNativeAssistantExit $expectedRoot $terminalRoot 'true'))
$terminalRoot.exitedAssistant.startUtcTicks++
Check 'same PID at a different creation time does not certify the old root' 0 ([int](
    Test-ConfirmedNativeAssistantExit $expectedRoot $terminalRoot $true))
$terminalRoot.exitedAssistant = $expectedRoot.Clone()
$terminalRoot.exitedAssistant.processId++
Check 'the exit of another process does not certify this assistant' 0 ([int](
    Test-ConfirmedNativeAssistantExit $expectedRoot $terminalRoot $true))
$terminalRoot.exitedAssistant = $expectedRoot.Clone()
$terminalRoot.state = 'skipped'
Check 'a Gaming or superseded release cannot pass even after exact process exit' 0 ([int](
    Test-ConfirmedNativeAssistantExit $expectedRoot $terminalRoot $true))
$terminalRoot.state = 'released'
$terminalRoot.exitedAssistant = $null
Check 'older Core booleans alone cannot certify exact process ownership' 0 ([int](
    Test-ConfirmedNativeAssistantExit $expectedRoot $terminalRoot $true))
$mapping = "0, GPU-00000000-1111-2222-3333-444444444444, 8000, 16384`n1, GPU-11111111-2222-3333-4444-555555555555, 500, 8192"
$explicitAdapter = Select-NvidiaAdapterSample $mapping -1 'GPU-11111111-2222-3333-4444-555555555555'
Check 'explicit native UUID isolates the intended adapter on multi-GPU systems' 500 $explicitAdapter.used
$refused = $false
try { $null = Select-NvidiaAdapterSample $mapping 0 'GPU-11111111-2222-3333-4444-555555555555' } catch { $refused = $true }
Check 'a different GPU index cannot override the expected UUID' 1 ([int]$refused)
$source = [IO.File]::ReadAllText($path)
Check 'only one fixed owner GET uses the established connected-owner attestation' 1 ([int](
    $source.Contains("'/api/v1/media/idle-release?observeAssistant=true'") -and ($source -split '/api/v1/').Count -eq 2 -and
    $source.Contains('ReviewedShortlistAttestedPeer]::CreateHandler(') -and -not $source.Contains('HttpClientHandler]::new')))
Check 'post-release VRAM retains a bound assistant before and after the sample' 1 ([int](
    $source.Contains('Test-ConfirmedNativeAssistantExit $assistantIdentity $stateBefore') -and
    $source.Contains('Test-ConfirmedNativeAssistantExit $assistantIdentity $stateAfter')))
Write-Output "Passed $count offline VRAM phase checks."
