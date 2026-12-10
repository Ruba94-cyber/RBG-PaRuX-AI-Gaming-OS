#requires -Version 7.4
# Load production helpers only. Do not query hardware, reach Core, or run the watcher.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tokens = $null; $errors = $null
$path = Join-Path $PSScriptRoot 'watch-media-assistant-idle.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "Watcher syntax error: $errors" }
foreach ($name in @('Test-ExactBusyStamp', 'Get-ObservedBusyPeak')) {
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
Write-Output "Passed $count offline VRAM phase checks."
