# A zero exit code alone is not test evidence: filtering can select no tests.
function Read-PaRuXTrxEvidence {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [string[]]$RequiredClasses = @(),
        [string[]]$RequiredTests = @(),
        [string[]]$RequiredMethods = @()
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

    Read-PaRuXTrxEvidenceDocument -Document $doc -RequiredClasses $RequiredClasses `
        -RequiredTests $RequiredTests -RequiredMethods $RequiredMethods
}

# Only exact, non-namespaced attributes and canonical TRX children can
# describe known evidence. Ignore unrelated extensions, never aliases.
function Assert-PaRuXTrxCanonicalAttributes([System.Xml.XmlElement]$Element, [string[]]$Names) {
    foreach ($attribute in $Element.Attributes) {
        if ($attribute.NamespaceURI -ceq 'http://www.w3.org/2000/xmlns/') { continue }
        if ($attribute.LocalName -iin $Names -and
            ($attribute.Name -cnotin $Names -or $attribute.NamespaceURI -cne '')) {
            throw 'TRX contains an ambiguous evidence attribute.'
        }
    }
}

function Assert-PaRuXTrxCanonicalChildren([System.Xml.XmlElement]$Element, [string[]]$Names, [string]$Namespace) {
    foreach ($child in $Element.ChildNodes) {
        if ($child -is [System.Xml.XmlElement] -and $child.LocalName -iin $Names -and
            ($child.LocalName -cnotin $Names -or $child.NamespaceURI -cne $Namespace)) {
            throw 'TRX contains an ambiguous evidence element.'
        }
    }
}

# Allows a caller that already parsed its bounded input to validate the
# counters and rows from that exact snapshot, not a second file observation.
function Read-PaRuXTrxEvidenceDocument {
    param(
        [Parameter(Mandatory = $true)][System.Xml.XmlDocument]$Document,
        [string[]]$RequiredClasses = @(),
        [string[]]$RequiredTests = @(),
        [string[]]$RequiredMethods = @()
    )
    $doc = $Document
    if ($null -ne $doc.DocumentType) { throw 'TRX document type definitions are prohibited.' }
    $ns = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
    $trxNamespace = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
    $ns.AddNamespace('trx', $trxNamespace)
    Assert-PaRuXTrxCanonicalChildren $doc.DocumentElement @('ResultSummary', 'Results') $trxNamespace
    $summaries = $doc.SelectNodes('/trx:TestRun/trx:ResultSummary', $ns)
    if ($summaries.Count -ne 1) { throw 'TRX requires exactly one result summary.' }
    $summary = $summaries[0]
    Assert-PaRuXTrxCanonicalAttributes $summary @('outcome')
    Assert-PaRuXTrxCanonicalChildren $summary @('Counters') $trxNamespace
    $counterNodes = $summary.SelectNodes('trx:Counters', $ns)
    if ($counterNodes.Count -ne 1) { throw 'TRX requires exactly one result counter set.' }
    $counters = $counterNodes[0]

    $result = [ordered]@{}
    $counterFields = @('total', 'executed', 'passed', 'failed', 'error', 'timeout', 'aborted', 'inconclusive', 'notExecuted')
    # Older evidence may omit these standard counters, but when supplied they
    # cannot describe interrupted, unavailable or unfinished tests in a green run.
    $terminalFailureFields = @('passedButRunAborted', 'notRunnable', 'disconnected', 'inProgress', 'pending')
    Assert-PaRuXTrxCanonicalAttributes $counters ($counterFields + $terminalFailureFields)
    foreach ($field in $counterFields) {
        $value = 0
        if (-not [int]::TryParse($counters.GetAttribute($field), [ref]$value) -or $value -lt 0) {
            throw "TRX counter is absent or invalid: $field."
        }
        $result[$field] = $value
    }
    $hasTerminalFailures = $false
    foreach ($field in $terminalFailureFields) {
        if (-not $counters.HasAttribute($field)) { continue }
        $value = 0
        if (-not [int]::TryParse($counters.GetAttribute($field), [ref]$value) -or $value -lt 0) {
            throw "TRX optional counter is invalid: $field."
        }
        if ($value -ne 0) { $hasTerminalFailures = $true }
    }
    if ($result.passed -gt $result.executed -or $result.executed -gt $result.total) {
        throw 'TRX result counters are inconsistent.'
    }
    $unexecuted = $result.total - $result.executed
    $result['reportedNotExecuted'] = $result.notExecuted
    $resultSections = $doc.SelectNodes('/trx:TestRun/trx:Results', $ns)
    if ($resultSections.Count -gt 1) { throw 'TRX contains multiple result sections.' }
    if ($resultSections.Count -eq 1) {
        Assert-PaRuXTrxCanonicalChildren $resultSections[0] @('UnitTestResult') $trxNamespace
    }
    $resultRows = $doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult', $ns)
    foreach ($row in $resultRows) {
        Assert-PaRuXTrxCanonicalAttributes $row @('outcome', 'testName', 'executionId', 'testId')
    }
    $reportedSkippedRows = $doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult[@outcome="NotExecuted"]', $ns).Count
    $passRows = $doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult[@outcome="Passed"]', $ns)
    if ($reportedSkippedRows -gt $unexecuted) {
        throw 'TRX explicitly skipped rows exceed the result counters.'
    }
    if ($result.notExecuted -ne $unexecuted) {
        # Some VSTest/xUnit reports have notExecuted=0 but still provide every
        # result row, including explicit NotExecuted entries. Do not discard
        # these skips or correct any other counter mismatch by assumption.
        if ($result.notExecuted -ne 0 -or $reportedSkippedRows -ne $unexecuted -or
            $resultRows.Count -ne $result.total -or $passRows.Count -ne $result.passed) {
            throw 'TRX result counters are inconsistent.'
        }
        $result['notExecuted'] = $unexecuted
    }

    $result['outcome'] = $summary.GetAttribute('outcome')
    $result['status'] = 'FAIL'
    if (-not $hasTerminalFailures -and $result.passed -gt 0 -and $result.passed -eq $result.executed -and
        $result.failed -eq 0 -and $result.error -eq 0 -and $result.timeout -eq 0 -and
        $result.aborted -eq 0 -and $result.inconclusive -eq 0 -and $result.outcome -ceq 'Completed') {
        # Never grant a green lane from summary counts alone. This runner uses
        # flat xUnit result rows; a partial/contradictory or alternate tree is
        # not usable evidence for an otherwise passing summary.
        $allResultElements = $doc.SelectNodes('/trx:TestRun/trx:Results/*', $ns)
        if ($resultRows.Count -ne $result.total -or $passRows.Count -ne $result.passed -or
            $reportedSkippedRows -ne $unexecuted -or $allResultElements.Count -ne $resultRows.Count) {
            throw 'TRX passing summary does not match the observed test result rows.'
        }
        # Modern VSTest supplies one GUID per result, not one per test
        # definition. Repeated methods/theory labels are possible, but a
        # repeated execution identifier is not a second result. Reject mixed
        # evidence rather than treating missing identifiers as extra runs.
        $identifiedRows = $doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult[@executionId]', $ns)
        if ($identifiedRows.Count -gt 0) {
            if ($identifiedRows.Count -ne $resultRows.Count) {
                throw 'TRX result rows report incomplete execution identities.'
            }
            $executions = [Collections.Generic.HashSet[Guid]]::new()
            foreach ($row in $identifiedRows) {
                $id = [Guid]::Empty
                if (-not [Guid]::TryParseExact($row.GetAttribute('executionId'), 'D', [ref]$id) -or
                    $id -eq [Guid]::Empty -or -not $executions.Add($id)) {
                    throw 'TRX result rows report invalid or repeated execution identities.'
                }
            }
            $result['executionIdentity'] = 'UNIQUE'
        } else {
            $result['executionIdentity'] = 'NOT REPORTED'
        }
        $result['status'] = 'PASS'
    }
    if ($RequiredClasses.Count -gt 0 -or $RequiredTests.Count -gt 0) {
        $passedNames = @($passRows | ForEach-Object { $_.GetAttribute('testName') })
    }
    if ($RequiredClasses.Count -gt 0) {
        # xUnit keeps the fully qualified method prefix in TRX testName,
        # including theory rows. Match whole class segments, not substrings.
        $missing = @(foreach ($class in $RequiredClasses) {
            $prefix = '(^|\.)' + [regex]::Escape($class) + '\.[A-Za-z_][A-Za-z0-9_]*(\(|$)'
            if (-not ($passedNames -cmatch $prefix)) { $class }
        })
        $result['missingRequiredClasses'] = $missing
        if ($missing.Count -gt 0) { $result['status'] = 'FAIL' }
    }
    if ($RequiredTests.Count -gt 0) {
        # This lane selects a closed list of Facts by exact fully qualified name.
        # A partial, duplicate, skipped or extra result must not certify it.
        $unique = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $missing = @(foreach ($test in $RequiredTests) {
            if ([string]::IsNullOrWhiteSpace($test) -or -not $unique.Add($test)) {
                throw 'TRX required tests must be nonempty and unique.'
            }
            if (@($passedNames -ceq $test).Count -ne 1) { $test }
        })
        $result['missingOrRepeatedRequiredTests'] = $missing
        if ($missing.Count -gt 0 -or $result.total -ne $RequiredTests.Count) {
            $result['status'] = 'FAIL'
        }
    }
    if ($RequiredMethods.Count -gt 0 -and $result.status -eq 'PASS') {
        # Unlike display names, a method definition is stable across theory rows
        # and localized/custom test labels. Use only definitions with actual
        # result rows; declarations alone cannot stand for observed execution.
        $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($name in $RequiredMethods) {
            if ([string]::IsNullOrWhiteSpace($name) -or -not $expected.Add($name)) {
                throw 'Required discovered methods must be nonempty and unique.'
            }
        }
        $definitionSections = $doc.SelectNodes('/trx:TestRun/trx:TestDefinitions', $ns)
        if ($definitionSections.Count -ne 1) { throw 'TRX requires one method definitions section.' }
        $definitions = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($definition in $doc.SelectNodes('/trx:TestRun/trx:TestDefinitions/trx:UnitTest', $ns)) {
            $methods = $definition.SelectNodes('trx:TestMethod', $ns)
            $id = $definition.GetAttribute('id')
            if ($methods.Count -ne 1 -or [string]::IsNullOrWhiteSpace($id)) {
                throw 'Invalid TRX method definition.'
            }
            $class = $methods[0].GetAttribute('className')
            $method = $methods[0].GetAttribute('name')
            if ([string]::IsNullOrWhiteSpace($class) -or [string]::IsNullOrWhiteSpace($method) -or
                -not $definitions.TryAdd($id, "$class.$method")) {
                throw 'Missing or ambiguous TRX method identity.'
            }
        }
        $observed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($row in $resultRows) {
            [string]$observedMethod = ''
            if (-not $definitions.TryGetValue($row.GetAttribute('testId'), [ref]$observedMethod) -or
                -not $expected.Contains($observedMethod)) {
                throw 'Unexpected or undefined method in TRX results.'
            }
            [void]$observed.Add($observedMethod)
        }
        $result['requiredMethods'] = $expected.Count
        $result['observedMethods'] = $observed.Count
        if (-not $observed.SetEquals($expected)) { $result['status'] = 'FAIL' }
    }
    [pscustomobject]$result
}
