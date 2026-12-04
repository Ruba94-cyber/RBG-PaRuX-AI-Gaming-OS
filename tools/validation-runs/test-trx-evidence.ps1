$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
$fixture = Join-Path ([System.IO.Path]::GetTempPath()) ('parux-trx-' + [Guid]::NewGuid().ToString('N') + '.trx')
function Assert-Equal($Actual, $Expected, [string]$Name) {
    if ($Actual -ne $Expected) { throw "${Name}: expected $Expected, got $Actual." }
}
function Write-Sample([string]$Outcome, [string]$Counters, [string]$Results = '', [string]$Extra = '') {
    Set-Content -LiteralPath $fixture -Encoding UTF8 -Value @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  $Results
  <ResultSummary outcome="$Outcome"><Counters $Counters /></ResultSummary>
  $Extra
</TestRun>
"@
}
try {
    $missing = $false
    try { Read-PaRuXTrxEvidence -Path $fixture | Out-Null } catch { $missing = $true }
    Assert-Equal $missing $true 'missing evidence'
    $zero = 'error="0" timeout="0" aborted="0" inconclusive="0"'
    $greenCounters = 'total="3" executed="2" passed="2" failed="0" notExecuted="1" ' + $zero
    $greenRows = '<Results><UnitTestResult outcome="Passed" testName="Example.First" /><UnitTestResult outcome="Passed" testName="Example.Second" /><UnitTestResult outcome="NotExecuted" testName="Example.Skipped" /></Results>'
    $skippedRow = '<UnitTestResult outcome="NotExecuted" testName="Example.Skipped" />'
    $invalidResults = [ordered]@{
        'counter-only report' = ''
        'missing passing row' = $greenRows.Replace('<UnitTestResult outcome="Passed" testName="Example.Second" />', '')
        'counter claims skip without a row' = $greenRows.Replace($skippedRow, '')
        'failed row contradicts counters' = $greenRows.Replace('outcome="Passed" testName="Example.Second"', 'outcome="Failed" testName="Example.Second"')
        'noncanonical second Results section' = $greenRows + '<Results />'
        'extra unaccounted result element' = $greenRows.Replace('</Results>', '<UnitTestResult outcome="Aborted" /></Results>')
    }
    $unexpected = @(foreach ($case in $invalidResults.GetEnumerator()) {
        Write-Sample 'Completed' $greenCounters $case.Value
        try {
            if ((Read-PaRuXTrxEvidence -Path $fixture).status -eq 'PASS') { $case.Key }
        } catch { } # Invalid structure is also a refusal.
    })
    Write-Sample 'Completed' $greenCounters $greenRows '<ResultSummary outcome="Failed" />'
    try {
        if ((Read-PaRuXTrxEvidence -Path $fixture).status -eq 'PASS') { $unexpected += 'contradictory second summary' }
    } catch { }
    Assert-Equal ($unexpected -join ', ') '' 'ambiguous successful counter evidence refused'
    Write-Sample 'Completed' $greenCounters $greenRows
    $proof = Read-PaRuXTrxEvidence -Path $fixture
    Assert-Equal $proof.status 'PASS' 'real executions with explicit skip count'
    Assert-Equal $proof.notExecuted 1 'skip count'
    Write-Sample 'Completed' ('total="0" executed="0" passed="0" failed="0" notExecuted="0" ' + $zero)
    Assert-Equal (Read-PaRuXTrxEvidence -Path $fixture).status 'FAIL' 'no matching tests'
    Write-Sample 'Completed' ('total="3" executed="0" passed="0" failed="0" notExecuted="3" ' + $zero)
    Assert-Equal (Read-PaRuXTrxEvidence -Path $fixture).status 'FAIL' 'all tests skipped'
    Write-Sample 'Failed' ('total="1" executed="1" passed="0" failed="1" notExecuted="0" ' + $zero)
    Assert-Equal (Read-PaRuXTrxEvidence -Path $fixture).status 'FAIL' 'test failure'
    Write-Sample 'Aborted' ('total="1" executed="1" passed="1" failed="0" notExecuted="0" ' + $zero)
    Assert-Equal (Read-PaRuXTrxEvidence -Path $fixture).status 'FAIL' 'aborted result'
    Write-Sample 'Completed' ('total="1" executed="1" passed="1" failed="0" notExecuted="2" ' + $zero)
    $inconsistent = $false
    try { Read-PaRuXTrxEvidence -Path $fixture | Out-Null } catch { $inconsistent = $true }
    Assert-Equal $inconsistent $true 'inconsistent counters'
    Set-Content -LiteralPath $fixture -Encoding UTF8 -Value '<!DOCTYPE TestRun [<!ENTITY x "x">]><TestRun/>'
    $dtdRejected = $false
    try { Read-PaRuXTrxEvidence -Path $fixture | Out-Null } catch { $dtdRejected = $true }
    Assert-Equal $dtdRejected $true 'disallowed XML DTD'
    Set-Content -LiteralPath $fixture -Encoding UTF8 -Value @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
    <UnitTestResult outcome="Passed" testName="PaRuX.Readiness.CoreTests.Passes" />
    <UnitTestResult outcome="Passed" testName="PaRuX.Readiness.ArchiveTests.Accepts(row: 1)" />
    <UnitTestResult outcome="NotExecuted" testName="PaRuX.Readiness.ConsoleTests.Skipped" />
    <UnitTestResult outcome="Passed" testName="PaRuX.Readiness.NativeConsoleTests.Passes" />
  </Results>
  <ResultSummary outcome="Completed"><Counters total="4" executed="3" passed="3" failed="0" notExecuted="1" $zero /></ResultSummary>
</TestRun>
"@
    $coverage = Read-PaRuXTrxEvidence -Path $fixture -RequiredClasses @('CoreTests', 'ArchiveTests')
    Assert-Equal $coverage.status 'PASS' 'all required classes observed'
    Assert-Equal $coverage.missingRequiredClasses.Count 0 'no required class miss'
    $coverage = Read-PaRuXTrxEvidence -Path $fixture -RequiredClasses @('CoreTests', 'ConsoleTests', 'UnselectedTests')
    Assert-Equal $coverage.status 'FAIL' 'successful partial selection cannot pass'
    Assert-Equal ($coverage.missingRequiredClasses -join ',') 'ConsoleTests,UnselectedTests' 'class misses'
    $xml = (Get-Content -LiteralPath $fixture -Raw).Replace('notExecuted="1"', 'notExecuted="0"')
    Set-Content -LiteralPath $fixture -Encoding UTF8 -Value $xml
    $observed = Read-PaRuXTrxEvidence -Path $fixture -RequiredClasses @('CoreTests', 'ArchiveTests')
    Assert-Equal $observed.status 'PASS' 'valid executed subset with VSTest skip-counter underreport'
    Assert-Equal $observed.notExecuted 1 'true skip remains visible to RequireAllExecuted'
    Assert-Equal $observed.reportedNotExecuted 0 'original runner skip value retained'
    Assert-Equal (Read-PaRuXTrxEvidence -Path $fixture -RequiredClasses @('ConsoleTests')).status 'FAIL' 'skipped required class cannot pass'
    Set-Content -LiteralPath $fixture -Encoding UTF8 -Value ($xml.Replace('outcome="NotExecuted"', 'outcome="Passed"'))
    $inconsistent = $false
    try { Read-PaRuXTrxEvidence -Path $fixture | Out-Null } catch { $inconsistent = $true }
    Assert-Equal $inconsistent $true 'missing explicit skip rows cannot repair evidence'
    Set-Content -LiteralPath $fixture -Encoding UTF8 -Value ($xml.Replace('outcome="Passed" testName="PaRuX.Readiness.ArchiveTests', 'outcome="Failed" testName="PaRuX.Readiness.ArchiveTests'))
    $inconsistent = $false
    try { Read-PaRuXTrxEvidence -Path $fixture | Out-Null } catch { $inconsistent = $true }
    Assert-Equal $inconsistent $true 'inconsistent pass rows cannot repair evidence'
    Write-Host 'TRX evidence tests: PASS'
} finally {
    Remove-Item -LiteralPath $fixture -Force -ErrorAction SilentlyContinue
}
