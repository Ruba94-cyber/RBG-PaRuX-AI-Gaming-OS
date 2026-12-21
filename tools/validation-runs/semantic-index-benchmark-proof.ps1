# Evidence for one exact opt-in synthetic semantic-index benchmark method.
function Get-PaRuXSemanticBenchmarkSpec {
    param([Parameter(Mandatory)][ValidateSet('Legacy', 'JavaScript', 'TypeScript', 'MixedAst')][string]$Cohort)
    $prefix = 'PaRuX.Server.Tests.SemanticIndexV2MultiLanguage50kBenchmark.'
    $legacy = 'cs,py,ts,go,java'
    switch ($Cohort) {
        Legacy { [pscustomobject]@{ Name = 'legacy-mixed-v5'; Environment = 'PARUX_BENCH_50K'; Languages = $legacy
            Method = $prefix + 'Fifty_thousand_file_multi_language_repository_index_sync_and_retrieval_numbers'
            JavaScriptPlants = 0; TypeScriptPlants = 0; PythonPlants = 0 }; break }
        JavaScript { [pscustomobject]@{ Name = 'js-ast-mixed-v5'; Environment = 'PARUX_BENCH_50K_JS'; Languages = "$legacy,js"
            Method = $prefix + 'Fifty_thousand_file_mixed_JavaScript_AST_index_sync_and_retrieval_numbers'
            JavaScriptPlants = 4; TypeScriptPlants = 0; PythonPlants = 0 }; break }
        TypeScript { [pscustomobject]@{ Name = 'ts-js-ast-mixed-v5'; Environment = 'PARUX_BENCH_50K_TS'; Languages = "$legacy,js"
            Method = $prefix + 'Fifty_thousand_file_mixed_TypeScript_AST_index_sync_and_retrieval_numbers'
            JavaScriptPlants = 4; TypeScriptPlants = 4; PythonPlants = 0 }; break }
        MixedAst { [pscustomobject]@{ Name = 'py-ts-js-ast-mixed-v5'; Environment = 'PARUX_BENCH_50K_MIXED_AST'; Languages = "$legacy,js"
            Method = $prefix + 'Fifty_thousand_file_mixed_Python_and_TypeScript_AST_index_sync_and_retrieval_numbers'
            JavaScriptPlants = 4; TypeScriptPlants = 4; PythonPlants = 5 }; break }
    }
}

function Get-PaRuXSemanticBenchmarkBatch {
    param([Parameter(Mandatory)]$Spec, [Parameter(Mandatory)][string[]]$Discovered)
    if (@($Discovered -ceq $Spec.Method).Count -ne 1) {
        throw 'The exact configured 50k benchmark method was not discovered once.'
    }
    [pscustomobject]@{ Name = 'semantic-index-50k'; Filter = "FullyQualifiedName=$($Spec.Method)"
        Expected = 1; Methods = @($Spec.Method) }
}

function Read-PaRuXSemanticBenchmarkMetrics {
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Text, [Parameter(Mandatory)]$Spec)
    if ($Text.Length -gt 32768) { return $null }
    $lines = @($Text -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object {
        $_.StartsWith('BENCH50K ', [StringComparison]::Ordinal)
    })
    $expected = [ordered]@{
        'files' = '\A(?<files>[0-9]+) cohort=(?<cohort>[a-z0-9-]+) languages=(?<languages>[a-z,]+) generationMs=(?<generationMs>[0-9]+)\z'
        'initialIndexMs' = '\A(?<initialIndexMs>[0-9]+) indexed=(?<indexed>[0-9]+)\z'
        'verifiedChurnSymbols' = '\A(?<verifiedChurnSymbols>[0-9]+)\z'
        'verifiedCrossFileImports' = '\A(?<verifiedCrossFileImports>[0-9]+)\z'
        'verifiedAddedFiles' = '\A(?<verifiedAddedFiles>[0-9]+) verifiedRemovedFiles=(?<verifiedRemovedFiles>[0-9]+)\z'
        'incrementalSyncMs' = '\A(?<incrementalSyncMs>[0-9]+) added=(?<added>[0-9]+) removed=(?<removed>[0-9]+) changed=(?<changed>[0-9]+)\z'
        'finalColdIndexMs' = '\A(?<finalColdIndexMs>[0-9]+) verifiedParityFiles=(?<verifiedParityFiles>[0-9]+) verifiedParityEntities=(?<verifiedParityEntities>[0-9]+) verifiedParityRelations=(?<verifiedParityRelations>[0-9]+) verifiedParityTopology=(?<verifiedParityTopology>[0-9]+) verifiedParitySearches=(?<verifiedParitySearches>[0-9]+)\z'
        'noopSyncMs' = '\A(?<noopSyncMs>[0-9]+) changed=(?<noopChanged>[0-9]+)\z'
        'oneEditSyncMs' = '\A(?<oneEditSyncMs>[0-9]+) changed=(?<oneEditChanged>[0-9]+) verifiedRenamedDeclaration=(?<oneEditVerifiedRename>[0-9]+)\z'
        'verifiedStableFiles' = '\A(?<verifiedStableFiles>[0-9]+) stableLanguages=(?<stableLanguages>[a-z,]+)\z'
        'precision@5' = '\A(?<hitsAt5>[0-9]+)/(?<plants>[0-9]+) precision@1=(?<hitsAt1>[0-9]+)/(?<plantsAt1>[0-9]+) searchTotalMs=(?<searchTotalMs>[0-9]+)\z'
        'managedBytesBefore' = '\A(?<managedBytesBefore>[0-9]+) afterInitialLive=(?<managedBytesAfterInitial>[0-9]+) retainedAfterInitial=(?<managedRetainedAfterInitial>[0-9]+) retainedAfterIncremental=(?<managedRetainedAfterIncremental>[0-9]+) peakWorkingSet=(?<peakWorkingSetBytes>[0-9]+)\z'
    }
    if ($Spec.JavaScriptPlants -gt 0) {
        $expected['verifiedJavaScriptPlants'] = '\A(?<verifiedJavaScriptPlants>[0-9]+)\z'
    }
    if ($Spec.TypeScriptPlants -gt 0) {
        $expected['verifiedTypeScriptPlants'] = '\A(?<verifiedTypeScriptPlants>[0-9]+) workerStarts=(?<typeScriptWorkerStarts>[0-9]+)\z'
    }
    if ($Spec.PythonPlants -gt 0) {
        $expected['verifiedPythonPlants'] = '\A(?<verifiedPythonPlants>[0-9]+) pythonWorkerStarts=(?<pythonWorkerStarts>[0-9]+)\z'
    }
    if ($lines.Count -ne $expected.Count) { return $null }
    $metrics = [ordered]@{}
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $prefixLength = 'BENCH50K '.Length
    foreach ($line in $lines) {
        $separator = $line.IndexOf('=', $prefixLength)
        if ($separator -le $prefixLength) { return $null }
        $key = $line.Substring($prefixLength, $separator - $prefixLength)
        if ($key -cnotin @($expected.Keys) -or -not $seen.Add($key)) { return $null }
        $pattern = [regex]::new($expected[$key], [Text.RegularExpressions.RegexOptions]::CultureInvariant)
        $match = $pattern.Match($line.Substring($separator + 1))
        if (-not $match.Success) { return $null }
        foreach ($name in $pattern.GetGroupNames() | Where-Object { $_ -ne '0' }) {
            $value = $match.Groups[$name].Value
            if ($name -cin @('cohort', 'languages', 'stableLanguages')) { $metrics[$name] = $value; continue }
            [long]$number = 0
            if (-not [long]::TryParse($value, [Globalization.NumberStyles]::None,
                    [Globalization.CultureInfo]::InvariantCulture, [ref]$number)) { return $null }
            $metrics[$name] = $number
        }
    }
    if ($metrics.cohort -cne $Spec.Name -or $metrics.languages -cne $Spec.Languages -or
        $metrics.verifiedStableFiles -ne $Spec.Languages.Split(',').Count -or
        $metrics.stableLanguages -cne $Spec.Languages -or
        $metrics.oneEditChanged -ne 1 -or $metrics.oneEditVerifiedRename -ne 1 -or
        $metrics.verifiedChurnSymbols -ne $Spec.Languages.Split(',').Count -or
        $metrics.verifiedCrossFileImports -ne $(if ($Spec.JavaScriptPlants -gt 0) { 3 } else { 2 }) -or
        $metrics.verifiedAddedFiles -ne 50 -or $metrics.verifiedRemovedFiles -ne 50 -or
        $metrics.verifiedParityFiles -ne 50000 -or $metrics.verifiedParityTopology -ne 50000 -or
        $metrics.verifiedParityEntities -le $metrics.verifiedParityFiles -or $metrics.verifiedParityRelations -lt 1 -or
        $metrics.verifiedParitySearches -ne 25 -or
        $metrics.files -ne 50000 -or $metrics.indexed -ne 50000 -or $metrics.added -ne 50 -or
        $metrics.removed -ne 50 -or $metrics.changed -ne 500 -or $metrics.noopChanged -ne 0 -or
        $metrics.plants -ne 25 -or $metrics.plantsAt1 -ne $metrics.plants -or
        $metrics.hitsAt1 -gt $metrics.hitsAt5 -or $metrics.hitsAt5 -gt $metrics.plants -or
        $metrics.peakWorkingSetBytes -lt 1 -or
        ($Spec.JavaScriptPlants -gt 0 -and $metrics.verifiedJavaScriptPlants -ne $Spec.JavaScriptPlants) -or
        ($Spec.TypeScriptPlants -gt 0 -and ($metrics.verifiedTypeScriptPlants -ne $Spec.TypeScriptPlants -or
            $metrics.typeScriptWorkerStarts -ne 2 -or $metrics.hitsAt5 -ne $metrics.plants)) -or
        ($Spec.PythonPlants -gt 0 -and ($metrics.verifiedPythonPlants -ne $Spec.PythonPlants -or $metrics.pythonWorkerStarts -ne 2))) { return $null }
    [pscustomobject]$metrics
}

# Require declared wall-clock attribution, not proof of the host or report authenticity.
function Read-PaRuXSemanticBenchmarkTime([string]$Text) {
    $time = [DateTimeOffset]::MinValue
    if ($Text -cmatch '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z' -and
        !$Text.EndsWith('-00:00', [StringComparison]::Ordinal) -and
        [DateTimeOffset]::TryParse($Text, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None, [ref]$time)) { return $time }
    return $null
}

function Read-PaRuXSemanticBenchmarkId([string]$Text) {
    $id = [Guid]::Empty
    if ($Text.Length -eq 36 -and [Guid]::TryParseExact($Text, 'D', [ref]$id) -and $id -ne [Guid]::Empty) {
        return $id
    }
    return $null
}

function Read-PaRuXSemanticBenchmarkProof {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Spec,
        [Parameter(Mandatory)][DateTimeOffset]$InvocationStart,
        [Parameter(Mandatory)][DateTimeOffset]$InvocationFinish, [ref]$Diagnostic)
    $reason = 'TRX_UNAVAILABLE'
    try {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        $reason = 'TRX_NOT_PLAIN_FILE'
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return $null }
        # Open once; bound actual read and validate fields/counters on the same XML bytes.
        $reason = 'TRX_READ_FAILED'
        $stream = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            [byte[]]$bytes = [byte[]]::new(1MB + 1)
            [int]$count = 0
            while ($count -lt $bytes.Length) {
                $read = $stream.Read($bytes, $count, $bytes.Length - $count)
                if ($read -eq 0) { break }
                $count += $read
            }
            if ($count -lt 1 -or $count -gt 1MB) {
                $reason = 'TRX_SIZE_OUT_OF_RANGE'
                return $null
            }
        } finally { $stream.Dispose() }
        $reason = 'TRX_XML_REJECTED'
        $input = [IO.MemoryStream]::new($bytes, 0, $count, $false)
        $xmlSettings = [Xml.XmlReaderSettings]::new()
        $xmlSettings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $xmlSettings.XmlResolver = $null
        $xmlSettings.MaxCharactersInDocument = 1MB
        $reader = [Xml.XmlReader]::Create($input, $xmlSettings)
        try {
            $doc = [Xml.XmlDocument]::new()
            $doc.XmlResolver = $null
            $doc.Load($reader)
        } finally { $reader.Dispose(); $input.Dispose() }
        $reason = 'TRX_EXACT_METHOD_NOT_PASSED'
        $proof = Read-PaRuXTrxEvidenceDocument -Document $doc -RequiredTests @($Spec.Method) -RequiredMethods @($Spec.Method)
        if ($proof.status -cne 'PASS' -or $proof.passed -ne 1 -or $proof.notExecuted -ne 0) { return $null }
        $ns = [Xml.XmlNamespaceManager]::new($doc.NameTable)
        $ns.AddNamespace('trx', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
        $reason = 'TRX_INVOCATION_IDENTITY_UNCONFIRMED'
        $run = $doc.SelectSingleNode('/trx:TestRun', $ns)
        $row = $run.SelectSingleNode('trx:Results/trx:UnitTestResult', $ns)
        $runId = Read-PaRuXSemanticBenchmarkId ($run.GetAttribute('id'))
        $executionId = Read-PaRuXSemanticBenchmarkId ($row.GetAttribute('executionId'))
        $testId = Read-PaRuXSemanticBenchmarkId ($row.GetAttribute('testId'))
        if ($null -eq $runId -or $null -eq $executionId -or $null -eq $testId -or
            $proof.executionIdentity -cne 'UNIQUE') { return $null }

        # This cohort has one method and one flat, independent result. The
        # exact definition and entry must both attribute it to this execution.
        $reason = 'TRX_EXACT_EXECUTION_BINDING_UNCONFIRMED'
        $definitions = $run.SelectNodes('trx:TestDefinitions/*', $ns)
        $entrySets = $run.SelectNodes('trx:TestEntries', $ns)
        if ($definitions.Count -ne 1 -or $entrySets.Count -ne 1) { return $null }
        $definition = $definitions[0]
        $entries = $entrySets[0].SelectNodes('*')
        $executions = @($definition.SelectNodes('*') | Where-Object { $_.LocalName -ieq 'Execution' })
        $trxNamespace = $ns.LookupNamespace('trx')
        if ($definition.LocalName -cne 'UnitTest' -or $definition.NamespaceURI -cne $trxNamespace -or
            $entries.Count -ne 1 -or $entries[0].LocalName -cne 'TestEntry' -or $entries[0].NamespaceURI -cne $trxNamespace -or
            $executions.Count -ne 1 -or $executions[0].LocalName -cne 'Execution' -or $executions[0].NamespaceURI -cne $trxNamespace -or
            (Read-PaRuXSemanticBenchmarkId ($definition.GetAttribute('id'))) -ne $testId -or
            (Read-PaRuXSemanticBenchmarkId ($entries[0].GetAttribute('testId'))) -ne $testId -or
            (Read-PaRuXSemanticBenchmarkId ($executions[0].GetAttribute('id'))) -ne $executionId -or
            (Read-PaRuXSemanticBenchmarkId ($entries[0].GetAttribute('executionId'))) -ne $executionId) { return $null }
        $reason = 'TRX_INVOCATION_TIME_UNCONFIRMED'
        $times = $run.SelectNodes('trx:Times', $ns)
        if ($times.Count -ne 1 -or $InvocationStart -ge $InvocationFinish) { return $null }
        $runStart = Read-PaRuXSemanticBenchmarkTime ($times[0].GetAttribute('start'))
        $runFinish = Read-PaRuXSemanticBenchmarkTime ($times[0].GetAttribute('finish'))
        $caseStart = Read-PaRuXSemanticBenchmarkTime ($row.GetAttribute('startTime'))
        $caseFinish = Read-PaRuXSemanticBenchmarkTime ($row.GetAttribute('endTime'))
        if ($null -eq $runStart -or $null -eq $runFinish -or $null -eq $caseStart -or $null -eq $caseFinish -or
            $runStart -lt $InvocationStart -or $runFinish -gt $InvocationFinish -or $runStart -ge $runFinish -or
            $caseStart -lt $runStart -or $caseStart -ge $caseFinish -or $caseFinish -gt $runFinish) { return $null }
        $reason = 'TRX_EXACT_ROW_OUTPUT_MISSING_OR_AMBIGUOUS'
        $containers = @($row.SelectNodes('*') | Where-Object { $_.LocalName -ieq 'Output' })
        if ($containers.Count -ne 1 -or $containers[0].LocalName -cne 'Output' -or
            $containers[0].NamespaceURI -cne $trxNamespace -or
            @($row.SelectNodes('*') | Where-Object { $_.LocalName -ieq 'InnerResults' }).Count -ne 0 -or
            @($containers[0].SelectNodes('*') | Where-Object { $_.LocalName -ieq 'ErrorInfo' }).Count -ne 0) { return $null }
        $output = @($containers[0].SelectNodes('*') | Where-Object { $_.LocalName -ieq 'StdOut' })
        if ($output.Count -ne 1 -or $output[0].LocalName -cne 'StdOut' -or $output[0].NamespaceURI -cne $trxNamespace -or
            $output[0].ChildNodes.Count -ne 1 -or
            $output[0].FirstChild.NodeType -notin @([Xml.XmlNodeType]::Text, [Xml.XmlNodeType]::CDATA)) { return $null }
        $reason = 'BENCHMARK_METRICS_REJECTED'
        $metrics = Read-PaRuXSemanticBenchmarkMetrics -Text $output[0].InnerText -Spec $Spec
        if ($null -eq $metrics) { return $null }
        # The producer times seven disjoint phases inside this exact test case.
        # Decimal keeps even seven Int64 counters and their tick conversion exact.
        $reason = 'BENCHMARK_PHASE_TIME_EXCEEDS_CASE'
        [decimal]$phaseTicks = 0
        foreach ($phase in @('generationMs', 'initialIndexMs', 'incrementalSyncMs', 'noopSyncMs', 'oneEditSyncMs', 'searchTotalMs', 'finalColdIndexMs')) {
            $phaseTicks += [decimal]$metrics.$phase * [TimeSpan]::TicksPerMillisecond
        }
        if ($phaseTicks -gt ($caseFinish - $caseStart).Ticks) { return $null }
        $reason = 'TRX_DIGEST_UNAVAILABLE'
        $hashInput = [IO.MemoryStream]::new($bytes, 0, $count, $false)
        try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($hashInput)) }
        finally { $hashInput.Dispose() }
        $reason = 'VERIFIED'
        [pscustomobject]@{ Digest = $digest; Total = 1; Passed = 1; Skipped = 0; Metrics = $metrics }
    } catch { return $null }
    finally {
        # Fixed local codes only: never include a path, output, or exception text.
        if ($null -ne $Diagnostic) { $Diagnostic.Value = $reason }
    }
}
