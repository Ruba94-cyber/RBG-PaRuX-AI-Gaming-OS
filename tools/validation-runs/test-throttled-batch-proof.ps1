$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
. (Join-Path $PSScriptRoot 'throttled-batch-proof.ps1')

function Check([bool]$Condition, [string]$Label) {
    if (-not $Condition) { throw "Throttled evidence fixture failed: $Label" }
}

$batches = @(Get-PaRuXThrottledBatches -Names @(
    'PaRuX.Server.Tests.Alpha.Case1', 'PaRuX.Server.Tests.Alpha.Case2',
    'PaRuX.Server.Tests.Zulu.Case3', 'GlobalFixture.Case4', 'PaRuX.Server.Tests._Other.Case5'))
Check ($batches.Count -eq 3 -and $batches[0].Name -ceq 'A' -and $batches[1].Name -ceq 'Z') 'no guessed empty slices'
Check ($batches[0].Expected -eq 2 -and $batches[2].Expected -eq 2) 'methods assigned exactly once'
Check ($batches[2].Filter.Contains('FullyQualifiedName!~PaRuX.Server.Tests.Z')) 'other excludes every ordinary slice'
$bad = $false
try { Get-PaRuXThrottledBatches -Names @('PaRuX.Server.Tests.Alpha.PaRuX.Server.Tests.Zulu.Case') | Out-Null } catch { $bad = $true }
Check $bad 'ambiguous method grouping refused'
$repeated = @(Get-PaRuXThrottledBatches -Names @('Global.Case', 'Global.Case'))
Check ($repeated.Count -eq 1 -and $repeated[0].Expected -eq 1) 'repeated theory method counted once'

$fixture = Join-Path ([IO.Path]::GetTempPath()) ("parux-throttle-proof-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    $commit = 'a' * 40
    $marker = Join-Path $fixture 'A.passed.json'
    $report = Join-Path $fixture 'A.trx'
    $batch = $batches[0]
    $data = @'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
    <UnitTestResult outcome="Passed" testName="PaRuX.Server.Tests.Alpha.Case1" />
    <UnitTestResult outcome="NotExecuted" testName="PaRuX.Server.Tests.Alpha.Case2" />
  </Results>
  <ResultSummary outcome="Completed">
    <Counters total="2" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" notExecuted="1" />
  </ResultSummary>
</TestRun>
'@
    Set-Content -LiteralPath $report -Encoding utf8 -Value $data
    $proof = Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected
    Check ($null -ne $proof -and $proof.Passed -eq 1 -and $proof.Skipped -eq 1) 'passing TRX exposes skips separately'
    Check ($null -eq (Read-PaRuXThrottledReport -Path $report -Expected 3)) 'incomplete result refused'
    Write-PaRuXThrottledCheckpoint -Marker $marker -Commit $commit -Batch $batch -Proof $proof
    Check (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batch) 'same exact report'
    Check (-not (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit ('b' * 40) -Batch $batch)) 'different commit refused'
    Check (-not (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batches[1])) 'different batch refused'
    Add-Content -LiteralPath $report -Value '<!-- harmless new bytes are still a different report -->'
    Check (-not (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batch)) 'changed report refused'
    Remove-Item -LiteralPath $report
    Check (-not (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batch)) 'missing report refused'
    Set-Content -LiteralPath $report -Encoding utf8 -Value '<TestRun/>'
    Check ($null -eq (Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected)) 'malformed report refused'
} finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
'PASS: batch discovery and truthful clean-source checkpoint fixtures.'
