# A zero exit code alone is not test evidence: filtering can select no tests.
function Read-PaRuXTrxEvidence {
    param([Parameter(Mandatory = $true)][string]$Path)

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
    if ($result.passed -gt $result.executed -or $result.executed -gt $result.total -or
        $result.notExecuted -ne ($result.total - $result.executed)) {
        throw 'TRX result counters are inconsistent.'
    }

    $result['outcome'] = $summary.GetAttribute('outcome')
    $result['status'] = if ($result.passed -gt 0 -and $result.passed -eq $result.executed -and
        $result.failed -eq 0 -and $result.error -eq 0 -and $result.timeout -eq 0 -and
        $result.aborted -eq 0 -and $result.inconclusive -eq 0 -and $result.outcome -eq 'Completed') {
        'PASS'
    } else { 'FAIL' }
    [pscustomobject]$result
}
