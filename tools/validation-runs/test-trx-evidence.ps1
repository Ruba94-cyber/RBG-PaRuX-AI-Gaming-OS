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
    Assert-Equal $proof.executionIdentity 'NOT REPORTED' 'legacy row identity is not inferred'

    $terminalFields = @('passedButRunAborted', 'notRunnable', 'disconnected', 'inProgress', 'pending')
    $terminalZero = ($terminalFields | ForEach-Object { ' {0}="0"' -f $_ }) -join ''
    Write-Sample 'Completed' ($greenCounters + $terminalZero) $greenRows
    Assert-Equal (Read-PaRuXTrxEvidence -Path $fixture).status 'PASS' 'explicit zero terminal counters'
    foreach ($field in $terminalFields) {
        Write-Sample 'Completed' ($greenCounters + (' {0}="1"' -f $field)) $greenRows
        Assert-Equal (Read-PaRuXTrxEvidence -Path $fixture).status 'FAIL' "nonzero terminal counter: $field"
    }
    foreach ($optional in @('disconnected="-1"', 'pending=""', 'notRunnable="unknown"',
                            'InProgress="0"', 'xmlns:alt="urn:fixture" alt:pending="0"')) {
        Write-Sample 'Completed' ($greenCounters + ' ' + $optional) $greenRows
        $refused = $false
        try { Read-PaRuXTrxEvidence -Path $fixture | Out-Null } catch { $refused = $true }
        Assert-Equal $refused $true "malformed or aliased terminal counter: $optional"
    }

    $firstId = '10443071-fec4-4cc7-9358-1a2fc79fd1a1'
    $secondId = '21cd6256-323a-4f4e-b3db-7d91d2381dd2'
    $skippedId = '8108915d-76fb-4b2a-b800-79d5273b260f'
    $identified = $greenRows.Replace('testName="Example.First"', "executionId=`"$firstId`" testName=`"Example.Theory`"")
    $identified = $identified.Replace('testName="Example.Second"', "executionId=`"$secondId`" testName=`"Example.Theory`"")
    $identified = $identified.Replace('testName="Example.Skipped"', "executionId=`"$skippedId`" testName=`"Example.Skipped`"")
    Write-Sample 'Completed' $greenCounters $identified
    $proof = Read-PaRuXTrxEvidence -Path $fixture
    Assert-Equal $proof.status 'PASS' 'same display label can describe independent theory executions'
    Assert-Equal $proof.executionIdentity 'UNIQUE' 'all execution identities observed'

    $invalidIdentities = [ordered]@{
        'repeated pass' = $identified.Replace($secondId, $firstId.ToUpperInvariant())
        'pass and skip share an identity' = $identified.Replace($skippedId, $firstId)
        'missing identity' = $identified.Replace("executionId=`"$secondId`" ", '')
        'malformed identity' = $identified.Replace($skippedId, 'not-a-guid')
        'empty identity' = $identified.Replace($skippedId, '')
        'zero GUID' = $identified.Replace($skippedId, [Guid]::Empty.ToString())
    }
    $accepted = @(foreach ($case in $invalidIdentities.GetEnumerator()) {
        Write-Sample 'Completed' $greenCounters $case.Value
        try {
            if ((Read-PaRuXTrxEvidence -Path $fixture).status -eq 'PASS') { $case.Key }
        } catch { }
    })
    Assert-Equal ($accepted -join ', ') '' 'contradictory executions cannot earn a pass'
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
    # The native smoke lane consists of three exact Facts, not an arbitrary green subset.
    $native = @('PaRuX.Tests.Acl.CanRun', 'PaRuX.Tests.Integration.Scrubs', 'PaRuX.Tests.Integration.NpmTest')
    $nativeRows = foreach ($name in $native) { '<UnitTestResult outcome="Passed" testName="' + $name + '" />' }
    $nativeCounters = 'total="3" executed="3" passed="3" failed="0" notExecuted="0" ' + $zero
    $greenNative = '<Results>' + ($nativeRows -join '') + '</Results>'
    Write-Sample 'Completed' $nativeCounters $greenNative
    $proof = Read-PaRuXTrxEvidence -Path $fixture -RequiredTests $native
    Assert-Equal $proof.status 'PASS' 'all exact native smoke cases passed'
    $duplicateRequestRejected = $false
    try { Read-PaRuXTrxEvidence -Path $fixture -RequiredTests @($native[0], $native[1], $native[1]) | Out-Null }
    catch { $duplicateRequestRejected = $true }
    Assert-Equal $duplicateRequestRejected $true 'a repeated expected name cannot conceal an extra result'

    $wrongCases = [ordered]@{
        'missing requested native smoke case' = @(('total="2" executed="2" passed="2" failed="0" notExecuted="0" ' + $zero), ('<Results>' + ($nativeRows[0..1] -join '') + '</Results>'))
        'case with a matching prefix' = @($nativeCounters, $greenNative.Replace('Integration.NpmTest"', 'Integration.NpmTestOther"'))
        'replacement from a different namespace' = @($nativeCounters, $greenNative.Replace('PaRuX.Tests.Integration.NpmTest', 'Other.Tests.Integration.NpmTest'))
        'duplicate passed native case' = @($nativeCounters, $greenNative.Replace($native[2], $native[1]))
        'extra passed native case' = @($nativeCounters.Replace('="3"', '="4"'), $greenNative.Replace('</Results>', '<UnitTestResult outcome="Passed" testName="Other.Extra" /></Results>'))
        'required native case skipped' = @($nativeCounters.Replace('executed="3" passed="3"', 'executed="2" passed="2"').Replace('notExecuted="0"', 'notExecuted="1"'), $greenNative.Replace($nativeRows[2], $nativeRows[2].Replace('Passed', 'NotExecuted')))
    }
    $accepted = @(foreach ($case in $wrongCases.GetEnumerator()) {
        Write-Sample 'Completed' $case.Value[0] $case.Value[1]
        if ((Read-PaRuXTrxEvidence -Path $fixture -RequiredTests $native).status -eq 'PASS') { $case.Key }
    })
    Assert-Equal ($accepted -join ', ') '' 'only the exact native smoke result set may pass'
    $aliasCases = @(
        @{ Name = 'aliased failure counter'; Counters = $greenCounters + ' Failed="1"'; Rows = $greenRows },
        @{ Name = 'foreign failure counter'; Counters = $greenCounters + ' xmlns:q="urn:fixture" q:failed="1"'; Rows = $greenRows },
        @{ Name = 'aliased row outcome'; Counters = $greenCounters; Rows = $greenRows.Replace('outcome="Passed"', 'Outcome="Failed" outcome="Passed"') },
        @{ Name = 'foreign execution identity'; Counters = $greenCounters; Rows = $greenRows.Replace('testName="Example.First"', 'xmlns:q="urn:fixture" q:executionId="wrong" testName="Example.First"') },
        @{ Name = 'foreign sibling summary'; Counters = $greenCounters; Rows = $greenRows; Extra = '<ResultSummary xmlns="urn:fixture" outcome="Failed" />' },
        @{ Name = 'aliased sibling results'; Counters = $greenCounters; Rows = $greenRows; Extra = '<results />' },
        @{ Name = 'foreign result row'; Counters = $greenCounters; Rows = $greenRows.Replace('</Results>', '<UnitTestResult xmlns="urn:fixture" outcome="Failed" /></Results>') }
    )
    $unrejected = @(foreach ($case in $aliasCases) {
        Write-Sample 'Completed' $case.Counters $case.Rows $case['Extra']
        try {
            if ((Read-PaRuXTrxEvidence -Path $fixture).status -eq 'PASS') { $case.Name }
        } catch { }
    })
    Assert-Equal ($unrejected -join ', ') '' 'never credit ambiguous known TRX evidence aliases'
    Write-Sample 'Completed' ($greenCounters + ' xmlns:failed="urn:fixture" failed:diagnostic="other"') $greenRows '<Extensions xmlns="urn:fixture" />'
    Assert-Equal (Read-PaRuXTrxEvidence -Path $fixture).status 'PASS' 'unrelated extension and namespace declaration remain inert'
    Write-Host 'TRX evidence tests: PASS'
} finally {
    Remove-Item -LiteralPath $fixture -Force -ErrorAction SilentlyContinue
}
