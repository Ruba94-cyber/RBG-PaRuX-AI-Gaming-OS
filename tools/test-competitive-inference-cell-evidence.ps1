[CmdletBinding()]
param(
    [string]$Source = (Join-Path $PSScriptRoot '../scripts/benchmark-competitive-inference.ps1')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Compile only production evidence functions and the bounded summary block. Do not execute the
# benchmark entrypoint, HTTP transport, Add-Type, file/report writes or stack handoff.
$tokens = $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw ('Benchmark source parse failed: ' + $errors[0].Message) }
$names = @('Percentile','Mean','Test-PositiveFiniteMetric','Test-PairedCellEvidence','Test-ComparableCellRow')
foreach ($fn in $ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in $names
}, $false)) { . ([scriptblock]::Create($fn.Extent.Text)) }

$text = $ast.Extent.Text
$start = $text.IndexOf('$cells=New-Object', [StringComparison]::Ordinal)
$end = $text.IndexOf('# The per-request rows are the evidence', $start, [StringComparison]::Ordinal)
if ($start -lt 0 -or $end -le $start) { throw 'Cell summary block not found.' }
$build = [scriptblock]::Create($text.Substring($start, $end - $start) + "`n" + '$cells.ToArray()')

function Row($stack, $run, $slot, $parallel) {
    $better = $stack -eq 'PaRuX'
    [pscustomobject]@{
        stack = $stack; run = $run; requestIndex = $slot; contextTargetTokens = 8192; concurrency = $parallel
        success = $true; comparable = $true; promptTokens = 8192; completionTokens = 100
        tokenSource = 'openai-usage'; ttftMs = if ($better) { 5.0 } else { 6.0 }
        decodeTokensPerSecond = if ($better) { 15.0 } else { 14.0 }
        aggregateBatchTokensPerSecond = if ($better) { 30.0 } else { 28.0 }
        effectivePromptTokensPerSecond = 100
    }
}
function Cohort([int]$runs = 2, [int]$parallel = 2) {
    foreach ($stack in @('PaRuX','Competitor')) {
        foreach ($round in 1..$runs) {
            foreach ($slot in 1..$parallel) { Row $stack $round $slot $parallel }
        }
    }
}

$failed = 0; $passed = 0
function Check($case, $all, $wantWin, $wantInconclusive, $RunsPerCell = 2, $parallel = 2) {
    $ContextTargets = @(8192); $Concurrency = @($parallel)
    try {
        $summary = @(& $build)
        if ($summary.Count -ne 1 -or $summary[0].paRuXWin -ne $wantWin -or $summary[0].inconclusive -ne $wantInconclusive) {
            throw "Unexpected summary: $($summary | ConvertTo-Json -Compress -Depth 4)"
        }
        Write-Host "PASS $case"
        $script:passed++
    }
    catch {
        Write-Host "FAIL ${case}: $_"
        $script:failed++
    }
}

Check 'complete matched evidence; PaRuX dominates' @(Cohort) $true $false
$rows = @(Cohort); [Array]::Reverse($rows)
Check 'slot presentation order does not matter' $rows $true $false
$rows = @(Cohort); foreach ($r in $rows) { if ($r.stack -eq 'PaRuX') { $r.ttftMs = 7 } }
Check 'complete matched evidence; real loss is conclusive' $rows $false $false
$rows = @(Cohort); $rows[5].promptTokens++
Check 'unequal prompt workload' $rows $false $true
$rows = @(Cohort); $rows[5].completionTokens++
Check 'unequal completion workload' $rows $false $true
$rows = @(Cohort); $rows[5].completionTokens++; $rows[4].completionTokens--
Check 'equal batch token totals conceal unequal individual slots' $rows $false $true
$rows = @(Cohort); $rows[5].requestIndex = 1
Check 'duplicate competitor slot' $rows $false $true
$rows = @(Cohort); $rows[1].requestIndex = 1
Check 'duplicate PaRuX slot' $rows $false $true
$rows = @(Cohort); $rows[1].run = 3
Check 'unexpected round' $rows $false $true
$rows = @(Cohort); $rows[1].requestIndex = 3
Check 'unexpected request slot' $rows $false $true
$rows = @(Cohort)
Check 'missing competitor slot is not 100 percent evidence' $rows[0..6] $false $true
Check 'extra competitor slot' ($rows + $rows[-1]) $false $true
$rows = @(Cohort -runs 20 -parallel 5); $rows[10].comparable = $false
Check '99 percent qualifying evidence omits a scheduled request' $rows $false $true 20 5
$rows = @(Cohort); $rows[5].aggregateBatchTokensPerSecond = $null
Check 'batch rate absent' $rows $false $true
$rows = @(Cohort); $rows[5].aggregateBatchTokensPerSecond = 27.1
Check 'inconsistent batch-level observation within one round' $rows $false $true
$rows = @(Cohort); $rows[5].ttftMs = $null
Check 'TTFT absent' $rows $false $true
$rows = @(Cohort); $rows[5].decodeTokensPerSecond = 0
Check 'zero decode rate' $rows $false $true
$rows = @(Cohort); $rows[5].ttftMs = [double]::PositiveInfinity
Check 'nonfinite TTFT' $rows $false $true
$rows = @(Cohort); $rows[5].decodeTokensPerSecond = [double]::NaN
Check 'NaN decode' $rows $false $true
$rows = @(Cohort); $rows[5].tokenSource = 'unavailable'
Check 'non-usage number cannot refill missing counter evidence' $rows $false $true
$rows = @(Cohort); $rows[1].promptTokens = $rows[5].promptTokens = 0
Check 'equally missing prompt work is not a matched measurement' $rows $false $true
$rows = @(Cohort); $rows[1].completionTokens = $rows[5].completionTokens = 1
Check 'one token permits no after-first-token decode' $rows $false $true
$rows = @(Cohort); $rows[1].completionTokens = $rows[5].completionTokens = 101
Check 'different workloads between rounds allowed when respective slots match' $rows $true $false

Write-Host "$passed/$($passed + $failed)"
if ($failed) { exit 1 }
