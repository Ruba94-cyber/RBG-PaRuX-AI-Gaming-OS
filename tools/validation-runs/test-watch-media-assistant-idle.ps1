#requires -Version 7.4
# Load production helpers only. Do not query hardware, reach Core, or run the watcher.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tokens = $null; $errors = $null
$path = Join-Path $PSScriptRoot 'watch-media-assistant-idle.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "Watcher syntax error: $errors" }
foreach ($name in @('Get-IdleStampTicks', 'Test-ExactIdleStamp', 'Test-IdleStampAfter', 'Get-ObservedBusyPeak', 'Test-PostReleaseVramSample')) {
    $definition = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if (-not $definition) { throw "Missing production helper $name" }
    . ([scriptblock]::Create($definition.Extent.Text))
}
function State([string]$name, $stamp = $null) {
    return @{ state = $name; atUtc = $stamp }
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
Check 'pre-busy spike' $base (Get-ObservedBusyPeak $base $high $stamp $idle $idle)
Check 'later armed spike' $base (Get-ObservedBusyPeak $base $high $stamp $armed $armed)
Check 'terminal spike' $base (Get-ObservedBusyPeak $base $high $stamp $released $released)
Check 'begin boundary' $base (Get-ObservedBusyPeak $base $high $stamp $idle $busy)
Check 'end boundary' $base (Get-ObservedBusyPeak $base $high $stamp $busy $armed)
Check 'missing bracket' $base (Get-ObservedBusyPeak $base $high $stamp $busy $null)
Check 'missing stamps' $base (Get-ObservedBusyPeak $base $high $null (State busy) (State busy))
Check 'whitespace stamps' $base (Get-ObservedBusyPeak $base $high ' ' (State busy ' ') (State busy ' '))
Check 'invalid date stamps' $base (Get-ObservedBusyPeak $base $high '2026-02-31T10:00:00Z' (State busy '2026-02-31T10:00:00Z') (State busy '2026-02-31T10:00:00Z'))
Check 'busy replaced inside bracket' $base (Get-ObservedBusyPeak $base $high $stamp $busy (State busy $later))
Check 'busy replaced before bracket' $base (Get-ObservedBusyPeak $base $high $stamp (State busy $later) (State busy $later))
Check 'genuine busy spike' $high (Get-ObservedBusyPeak $base $high $stamp $busy $busy)
Check 'flat busy bracket' $base (Get-ObservedBusyPeak $base 800 $stamp $busy $busy)
Check 'post-job sample cannot supersede proven peak' $high (Get-ObservedBusyPeak $high 2400 $stamp $released $released)
$dt = [datetime]::Parse($stamp, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
Check 'parsed UTC busy stamp' $high (Get-ObservedBusyPeak $base $high $dt (State busy $dt) (State busy $dt))
Check 'sub-millisecond busy replacement' $base (Get-ObservedBusyPeak $base $high $dt (State busy $dt) (State busy ($dt.AddTicks(1))))
Check 'timestamp representation changed' $base (Get-ObservedBusyPeak $base $high $dt (State busy $dt) $busy)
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
function Release($utc, $cache = $true, $assistant = $true) {
    @{ state = 'released'; atUtc = $utc; cachedModelsReleased = $cache; assistantUnloaded = $assistant }
}
$terminal = Release $later
function Check-Post([string]$label, [bool]$expected, $before, $sample, $after) {
    Check $label ([int]$expected) ([int](Test-PostReleaseVramSample $later 'test-adapter' 16000 $before $sample $after))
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
Check-Post 'different adapter cannot establish settlement' $false $terminal @{ identity = 'changed'; total = 16000 } $terminal
Check-Post 'changed capacity cannot establish settlement' $false $terminal @{ identity = 'test-adapter'; total = 8000 } $terminal
Write-Output "Passed $count offline VRAM phase checks."
