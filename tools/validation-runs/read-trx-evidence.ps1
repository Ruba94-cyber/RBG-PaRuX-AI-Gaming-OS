# A zero exit code alone is not test evidence: filtering can select no tests.
function Read-PaRuXTrxEvidence {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [string[]]$RequiredClasses = @()
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw 'TRX evidence file is missing.'
    }

    $settings = New-Object System.Xml.XmlReaderSettings
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $reader = [System.Xml.XmlReader]::Create($Path, $settings)
    try {
        $doc = New-Object System.Xml.XmlDocument
        $doc.XmlResolver = $null
        $doc.Load($reader)
    } finally {
        $reader.Dispose()
    }

    $ns = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
    $ns.AddNamespace('trx', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
    $summary = $doc.SelectSingleNode('/trx:TestRun/trx:ResultSummary', $ns)
    if ($null -eq $summary) { throw 'TRX result summary is missing.' }
    $counters = $summary.SelectSingleNode('trx:Counters', $ns)
    if ($null -eq $counters) { throw 'TRX result counters are missing.' }

    $result = [ordered]@{}
    foreach ($field in @('total', 'executed', 'passed', 'failed', 'error', 'timeout', 'aborted', 'inconclusive', 'notExecuted')) {
        $value = 0
        if (-not [int]::TryParse($counters.GetAttribute($field), [ref]$value) -or $value -lt 0) {
            throw "TRX counter is absent or invalid: $field."
        }
        $result[$field] = $value
    }
    if ($result.passed -gt $result.executed -or $result.executed -gt $result.total) {
        throw 'TRX result counters are inconsistent.'
    }
    $unexecuted = $result.total - $result.executed
    $result['reportedNotExecuted'] = $result.notExecuted
    $reportedSkippedRows = $doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult[@outcome="NotExecuted"]', $ns).Count
    if ($reportedSkippedRows -gt $unexecuted) {
        throw 'TRX explicitly skipped rows exceed the result counters.'
    }
    if ($result.notExecuted -ne $unexecuted) {
        # Some VSTest/xUnit reports have notExecuted=0 but still provide every
        # result row, including explicit NotExecuted entries. Do not discard
        # these skips or correct any other counter mismatch by assumption.
        $resultRows = $doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult', $ns)
        $passingRows = $doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult[@outcome="Passed"]', $ns).Count
        if ($result.notExecuted -ne 0 -or $reportedSkippedRows -ne $unexecuted -or
            $resultRows.Count -ne $result.total -or $passingRows -ne $result.passed) {
            throw 'TRX result counters are inconsistent.'
        }
        $result['notExecuted'] = $unexecuted
    }

    $result['outcome'] = $summary.GetAttribute('outcome')
    $result['status'] = if ($result.passed -gt 0 -and $result.passed -eq $result.executed -and
        $result.failed -eq 0 -and $result.error -eq 0 -and $result.timeout -eq 0 -and
        $result.aborted -eq 0 -and $result.inconclusive -eq 0 -and $result.outcome -eq 'Completed') {
        'PASS'
    } else { 'FAIL' }
    if ($RequiredClasses.Count -gt 0) {
        # xUnit keeps the fully qualified method prefix in TRX testName,
        # including theory rows. Match whole class segments, not substrings.
        $passedNames = @($doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult[@outcome="Passed"]', $ns) |
            ForEach-Object { $_.GetAttribute('testName') })
        $missing = @(foreach ($class in $RequiredClasses) {
            $prefix = '(^|\.)' + [regex]::Escape($class) + '\.[A-Za-z_][A-Za-z0-9_]*(\(|$)'
            if (-not ($passedNames -cmatch $prefix)) { $class }
        })
        $result['missingRequiredClasses'] = $missing
        if ($missing.Count -gt 0) { $result['status'] = 'FAIL' }
    }
    [pscustomobject]$result
}
