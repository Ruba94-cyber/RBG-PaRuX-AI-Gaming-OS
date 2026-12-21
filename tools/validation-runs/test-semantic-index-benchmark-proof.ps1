# Synthetic fixture only. Never starts the Windows runner or the 50k benchmark.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
. (Join-Path $PSScriptRoot 'semantic-index-benchmark-proof.ps1')
[int]$script:count = 0
function Check([bool]$Condition, [string]$Label) {
    if (-not $Condition) { throw "Semantic evidence fixture failed: $Label" }
    $script:count++
}
function MetricsText($Spec) {
    $lines = @(
        "BENCH50K files=50000 cohort=$($Spec.Name) languages=$($Spec.Languages) generationMs=1300",
        'BENCH50K initialIndexMs=5810 indexed=50000',
        "BENCH50K verifiedChurnSymbols=$($Spec.Languages.Split(',').Count)",
        "BENCH50K verifiedCrossFileImports=$(if ($Spec.JavaScriptPlants -gt 0) { 3 } else { 2 })",
        'BENCH50K verifiedAddedFiles=50 verifiedRemovedFiles=50',
        'BENCH50K incrementalSyncMs=1240 added=50 removed=50 changed=500',
        'BENCH50K finalColdIndexMs=17000 verifiedParityFiles=50000 verifiedParityEntities=150000 verifiedParityRelations=100000 verifiedParityTopology=50000 verifiedParitySearches=25',
        'BENCH50K noopSyncMs=700 changed=0',
        'BENCH50K oneEditSyncMs=208 changed=1 verifiedRenamedDeclaration=1',
        "BENCH50K verifiedStableFiles=$($Spec.Languages.Split(',').Count) stableLanguages=$($Spec.Languages)",
        'BENCH50K precision@5=25/25 precision@1=19/25 searchTotalMs=600',
        'BENCH50K managedBytesBefore=1024 afterInitialLive=3000 retainedAfterInitial=900 retainedAfterIncremental=950 peakWorkingSet=300000'
    )
    if ($Spec.Name -cne 'legacy-mixed-v5') { $lines += 'BENCH50K verifiedJavaScriptPlants=4' }
    if ($Spec.Name -cin @('ts-js-ast-mixed-v5', 'py-ts-js-ast-mixed-v5')) { $lines += 'BENCH50K verifiedTypeScriptPlants=4 workerStarts=2' }
    if ($Spec.Name -ceq 'py-ts-js-ast-mixed-v5') { $lines += 'BENCH50K verifiedPythonPlants=5 pythonWorkerStarts=2' }
    return $lines -join "`r`n"
}

$PSDefaultParameterValues['Read-PaRuXSemanticBenchmarkProof:InvocationStart'] = [DateTimeOffset]'2026-01-01T10:00:00Z'
$PSDefaultParameterValues['Read-PaRuXSemanticBenchmarkProof:InvocationFinish'] = [DateTimeOffset]'2026-01-01T10:05:00Z'
$work = Join-Path ([IO.Path]::GetTempPath()) ('parux-semantic-proof-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $trx = Join-Path $work 'synthetic.trx'
    function TestXml([string]$Method, [string]$Text, [string]$Outcome = 'Passed') {
        $lastDot = $Method.LastIndexOf('.')
        $class = $Method.Substring(0, $lastDot)
        $name = $Method.Substring($lastDot + 1)
        $encoded = [Security.SecurityElement]::Escape($Text)
        $test = 'a1234567-0000-0000-0000-000000000003'
        $execution = 'a1234567-0000-0000-0000-000000000002'
        @"
<TestRun id="a1234567-0000-0000-0000-000000000001" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Times start="2026-01-01T11:00:01.1234567+01:00" finish="2026-01-01T10:04:59Z" />
  <Results><UnitTestResult executionId="$execution" startTime="2026-01-01T10:00:02Z" endTime="2026-01-01T10:04:58Z" outcome="$Outcome" testName="$Method" testId="$test"><Output><StdOut>$encoded</StdOut></Output></UnitTestResult></Results>
  <TestDefinitions><UnitTest id="$test"><Execution id="$execution" /><TestMethod className="$class" name="$name" /></UnitTest></TestDefinitions>
  <TestEntries><TestEntry executionId="$execution" testId="$test" /></TestEntries>
  <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" notExecuted="0" /></ResultSummary>
</TestRun>
"@
    }

    foreach ($cohort in @('Legacy', 'JavaScript', 'TypeScript', 'MixedAst')) {
        $spec = Get-PaRuXSemanticBenchmarkSpec -Cohort $cohort
        $batch = Get-PaRuXSemanticBenchmarkBatch -Discovered @($spec.Method, 'Fixture.Another.Test') -Spec $spec
        Check ($batch.Filter -ceq "FullyQualifiedName=$($spec.Method)" -and $batch.Expected -eq 1) "pin only $cohort"
        $benchmarkSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../tests/PaRuX.Server.Tests/SemanticIndexV2MultiLanguage50kBenchmark.cs') -Raw
        $short = $spec.Method.Split('.')[-1]
        Check ($benchmarkSource.Contains("BenchmarkOptInFact(`"$($spec.Environment)`")") -and $benchmarkSource.Contains("void $short(")) "existing opt-in $cohort"
        $data = TestXml $spec.Method (MetricsText $spec)
        Set-Content -LiteralPath $trx -Encoding utf8 -Value $data
        $proof = Read-PaRuXSemanticBenchmarkProof -Path $trx -Spec $spec
        Check ($null -ne $proof -and $proof.Total -eq 1 -and $proof.Skipped -eq 0 -and
            $proof.Metrics.cohort -ceq $spec.Name -and $proof.Metrics.hitsAt1 -eq 19 -and
            $proof.Metrics.verifiedCrossFileImports -eq $(if ($spec.JavaScriptPlants -gt 0) { 3 } else { 2 }) -and
            $proof.Metrics.oneEditSyncMs -eq 208 -and $proof.Metrics.oneEditChanged -eq 1 -and
            $proof.Metrics.verifiedStableFiles -eq $spec.Languages.Split(',').Length -and $proof.Metrics.stableLanguages -ceq $spec.Languages -and
            $proof.Metrics.finalColdIndexMs -eq 17000 -and $proof.Metrics.verifiedParityFiles -eq 50000 -and
            $proof.Metrics.verifiedParityTopology -eq 50000 -and $proof.Metrics.verifiedParitySearches -eq 25 -and
            $proof.Metrics.verifiedAddedFiles -eq 50 -and $proof.Metrics.verifiedRemovedFiles -eq 50 -and
            $proof.Metrics.verifiedChurnSymbols -eq $spec.Languages.Split(',').Count -and
            $proof.Digest -ceq (Get-FileHash -LiteralPath $trx -Algorithm SHA256).Hash) "exact $cohort receipt"
    }

    $spec = Get-PaRuXSemanticBenchmarkSpec -Cohort JavaScript
    foreach ($names in @(@('A.B'), @($spec.Method, $spec.Method))) {
        $refused = $false
        try { Get-PaRuXSemanticBenchmarkBatch -Discovered $names -Spec $spec | Out-Null } catch { $refused = $true }
        Check $refused 'missing/duplicate discovery refuses exact selection'
    }
    $text = MetricsText $spec
    foreach ($broken in @(
        ($text -replace '(?m)^BENCH50K finalColdIndexMs=.*\r?\n', ''),
        ($text.Replace('verifiedParityFiles=50000', 'verifiedParityFiles=49999')),
        ($text.Replace('verifiedParityRelations=100000', 'verifiedParityRelations=0')),
        ($text.Replace('verifiedParitySearches=25', 'verifiedParitySearches=24')),
        ($text.Replace('finalColdIndexMs=17000', 'finalColdIndexMs=400000')),
        ($text.Replace('js-ast-mixed-v5', 'js-ast-mixed-v4')),
        ($text -replace '(?m)^BENCH50K oneEditSyncMs=.*\r?\n', ''),
        ($text.Replace('oneEditSyncMs=208 changed=1', 'oneEditSyncMs=208 changed=2')),
        ($text.Replace('oneEditSyncMs=208', 'oneEditSyncMs=9223372036854775808')),
        ($text.Replace('verifiedRenamedDeclaration=1', 'verifiedRenamedDeclaration=0')),
        ($text.Replace('verifiedStableFiles=6', 'verifiedStableFiles=5')),
        ($text.Replace('stableLanguages=cs,py,ts,go,java,js', 'stableLanguages=cs,py,ts,go,java,go')))) {
        Set-Content -LiteralPath $trx -Encoding utf8 -Value (TestXml $spec.Method $broken)
        Check ($null -eq (Read-PaRuXSemanticBenchmarkProof -Path $trx -Spec $spec)) 'missing or mismatched phase/parity/stability evidence refused'
    }
    $original = TestXml $spec.Method $text
    # The fixture case spans 296,000 ms; the other measured phases consume 25,558 ms.
    foreach ($case in @(
        @{ First = '270442'; Finish = '2026-01-01T10:04:58Z'; Expected = $true },
        @{ First = '270443'; Finish = '2026-01-01T10:04:58Z'; Expected = $false },
        @{ First = '270442'; Finish = '2026-01-01T10:04:57.9999999Z'; Expected = $false },
        @{ First = '9223372036854775807'; Finish = '2026-01-01T10:04:58Z'; Expected = $false },
        @{ First = '0'; Finish = '2026-01-01T10:04:58Z'; Expected = $true })) {
        $scenario = (TestXml $spec.Method ($text.Replace('generationMs=1300', "generationMs=$($case.First)"))).
            Replace('endTime="2026-01-01T10:04:58Z"', ('endTime="' + $case.Finish + '"'))
        [IO.File]::WriteAllText($trx, $scenario)
        $timingDiagnostic = ''
        $timedProof = Read-PaRuXSemanticBenchmarkProof -Path $trx -Spec $spec -Diagnostic ([ref]$timingDiagnostic)
        Check (($null -ne $timedProof) -eq $case.Expected -and
            ($case.Expected -or $timingDiagnostic -ceq 'BENCHMARK_PHASE_TIME_EXCEEDS_CASE')) 'exact disjoint phase duration fits case window'
    }
    $fixtures = @(
        @{ Label = 'wrong method'; Xml = TestXml 'Other.Fixture' $text },
        @{ Label = 'skipped despite green counters'; Xml = TestXml $spec.Method $text 'NotExecuted' },
        @{ Label = 'mismatched definition'; Xml = $original.Replace('name="' + $spec.Method.Split('.')[-1] + '"', 'name="Another"') },
        @{ Label = 'metric only in run output'; Xml = $original.Replace('<Output>', '<NotRowOutput>').Replace('</Output>', '</NotRowOutput>') },
        @{ Label = 'duplicate metric'; Xml = TestXml $spec.Method ($text + "`n" + $text.Split("`n")[0]) },
        @{ Label = 'missing metric'; Xml = TestXml $spec.Method ($text.Split("`n")[0..4] -join "`n") },
        @{ Label = 'old receipt without exact churn symbols'; Xml = TestXml $spec.Method (($text -split '\r?\n' |
            Where-Object { $_ -cnotlike '*verifiedChurnSymbols*' }) -join "`n") },
        @{ Label = 'old receipt without cross-file probes'; Xml = TestXml $spec.Method (($text -split '\r?\n' |
            Where-Object { $_ -cnotlike '*verifiedCrossFileImports*' }) -join "`n") },
        @{ Label = 'wrong cross-file evidence count'; Xml = TestXml $spec.Method ($text.Replace('verifiedCrossFileImports=3', 'verifiedCrossFileImports=2')) },
        @{ Label = 'prior corpus version'; Xml = TestXml $spec.Method ($text.Replace('js-ast-mixed-v5', 'js-ast-mixed-v1')) },
        @{ Label = 'wrong churn count'; Xml = TestXml $spec.Method ($text.Replace('verifiedChurnSymbols=6', 'verifiedChurnSymbols=5')) },
        @{ Label = 'old receipt without membership verification'; Xml = TestXml $spec.Method (($text -split '\r?\n' |
            Where-Object { $_ -cnotlike '*verifiedAddedFiles*' }) -join "`n") },
        @{ Label = 'incorrect added membership count'; Xml = TestXml $spec.Method ($text.Replace('verifiedAddedFiles=50', 'verifiedAddedFiles=49')) },
        @{ Label = 'incorrect removed membership count'; Xml = TestXml $spec.Method ($text.Replace('verifiedRemovedFiles=50', 'verifiedRemovedFiles=49')) },
        @{ Label = 'wrong cohort'; Xml = TestXml $spec.Method ($text.Replace('js-ast-mixed-v5', 'legacy-mixed-v5')) },
        @{ Label = 'wrong corpus count'; Xml = TestXml $spec.Method ($text.Replace('indexed=50000', 'indexed=50001')) },
        @{ Label = 'wrong no-op counter'; Xml = TestXml $spec.Method ($text.Replace('noopSyncMs=700 changed=0', 'noopSyncMs=700 changed=1')) },
        @{ Label = 'inconsistent precision'; Xml = TestXml $spec.Method ($text.Replace('precision@1=19/25', 'precision@1=26/25')) },
        @{ Label = 'overflow'; Xml = TestXml $spec.Method ($text.Replace('700 changed', '99999999999999999999 changed')) },
        @{ Label = 'worker proof in another cohort'; Xml = TestXml $spec.Method ($text + "`nBENCH50K verifiedTypeScriptPlants=4 workerStarts=2") },
        @{ Label = 'XML entity blocked'; Xml = '<!DOCTYPE TestRun [<!ENTITY x "synthetic">]>' + $original },
        @{ Label = 'truncated XML'; Xml = $original.Substring(0, $original.Length - 8) },
        @{ Label = 'over one MiB'; Xml = $original + (' ' * 1MB) }
    )
    # Logger details which do not provide alternate execution evidence remain allowed.
    $compatible = $original.Replace('<TestEntry executionId="a1234567', '<TestEntry executionId="A1234567')
    $compatible = $compatible.Replace('</Output>', '<StdErr>Unrelated warning.</StdErr></Output>')
    [IO.File]::WriteAllText($trx, $compatible)
    Check ($null -ne (Read-PaRuXSemanticBenchmarkProof -Path $trx -Spec $spec)) 'equivalent GUID casing and ordinary diagnostic'
    $canary = 'private-fixture-canary-not-for-reporting'
    $classificationFixtures = @(
        @{ Path = Join-Path $work 'never-created.trx'; Xml = $null; Expected = 'TRX_UNAVAILABLE' },
        @{ Path = $work; Xml = $null; Expected = 'TRX_NOT_PLAIN_FILE' },
        @{ Path = $trx; Xml = ''; Expected = 'TRX_SIZE_OUT_OF_RANGE' },
        @{ Path = $trx; Xml = "<invalid xml with $canary"; Expected = 'TRX_XML_REJECTED' },
        @{ Path = $trx; Xml = TestXml 'Other.Fixture' $text; Expected = 'TRX_EXACT_METHOD_NOT_PASSED' },
        @{ Path = $trx; Xml = TestXml $spec.Method $text 'NotExecuted'; Expected = 'TRX_EXACT_METHOD_NOT_PASSED' },
        @{ Path = $trx; Xml = $original.Replace('<Output>', '<NotRowOutput>').Replace('</Output>', '</NotRowOutput>'); Expected = 'TRX_EXACT_ROW_OUTPUT_MISSING_OR_AMBIGUOUS' },
        @{ Path = $trx; Xml = TestXml $spec.Method "$text`nBENCH50K unexpected=$canary"; Expected = 'BENCHMARK_METRICS_REJECTED' },
        @{ Path = $trx; Xml = $original.Replace(' id="a1234567-0000-0000-0000-000000000001"', ''); Expected = 'TRX_INVOCATION_IDENTITY_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace(' executionId="a1234567-0000-0000-0000-000000000002"', ''); Expected = 'TRX_INVOCATION_IDENTITY_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('a1234567-0000-0000-0000-000000000003', '01'); Expected = 'TRX_INVOCATION_IDENTITY_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('<Execution id="a1234567-0000-0000-0000-000000000002" />', ''); Expected = 'TRX_EXACT_EXECUTION_BINDING_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('<Execution id="a1234567-0000-0000-0000-000000000002"',
            '<Execution id="b1234567-0000-0000-0000-000000000002"'); Expected = 'TRX_EXACT_EXECUTION_BINDING_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('<Execution id="a1234567', '<Execution xmlns="urn:parux:synthetic" id="a1234567'); Expected = 'TRX_EXACT_EXECUTION_BINDING_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('<TestEntries', '<NotTestEntries').Replace('</TestEntries>', '</NotTestEntries>'); Expected = 'TRX_EXACT_EXECUTION_BINDING_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('</TestEntries>', '</TestEntries><TestEntries/>'); Expected = 'TRX_EXACT_EXECUTION_BINDING_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('<TestEntry executionId="a1234567', '<TestEntry executionId="b1234567'); Expected = 'TRX_EXACT_EXECUTION_BINDING_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('testId="a1234567-0000-0000-0000-000000000003" />',
            'testId="b1234567-0000-0000-0000-000000000003" />'); Expected = 'TRX_EXACT_EXECUTION_BINDING_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('</Output>', '<ErrorInfo><Message>Conflicting result.</Message></ErrorInfo></Output>'); Expected = 'TRX_EXACT_ROW_OUTPUT_MISSING_OR_AMBIGUOUS' },
        @{ Path = $trx; Xml = $original.Replace('</Output>', '</Output><OUTPUT xmlns=""><StdErr>Conflicting result.</StdErr></OUTPUT>'); Expected = 'TRX_EXACT_ROW_OUTPUT_MISSING_OR_AMBIGUOUS' },
        @{ Path = $trx; Xml = $original.Replace('</Output>', '</Output><InnerResults><UnitTestResult outcome="Failed" /></InnerResults>'); Expected = 'TRX_EXACT_ROW_OUTPUT_MISSING_OR_AMBIGUOUS' },
        @{ Path = $trx; Xml = $original.Replace('</StdOut>', '</StdOut><stdout xmlns="">Conflicting result.</stdout>'); Expected = 'TRX_EXACT_ROW_OUTPUT_MISSING_OR_AMBIGUOUS' },
        @{ Path = $trx; Xml = $original.Replace('11:00:01.1234567+01:00', '11:00:01.1234567'); Expected = 'TRX_INVOCATION_TIME_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('2026-01-01T11:00:01.1234567+01:00', '2026-01-01T09:59:59Z'); Expected = 'TRX_INVOCATION_TIME_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('10:04:59Z', '10:05:01Z'); Expected = 'TRX_INVOCATION_TIME_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('10:00:02Z', '10:00:01Z'); Expected = 'TRX_INVOCATION_TIME_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('10:04:58Z', '10:05:00Z'); Expected = 'TRX_INVOCATION_TIME_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original.Replace('<Times', '<MissingTimes'); Expected = 'TRX_INVOCATION_TIME_UNCONFIRMED' },
        @{ Path = $trx; Xml = $original; Expected = 'VERIFIED' }
    )
    foreach ($fixture in $classificationFixtures) {
        if ($null -ne $fixture.Xml) { [IO.File]::WriteAllText($fixture.Path, $fixture.Xml) }
        $reason = ''
        $proof = Read-PaRuXSemanticBenchmarkProof -Path $fixture.Path -Spec $spec -Diagnostic ([ref]$reason)
        Check ($reason -ceq $fixture.Expected -and ($null -ne $proof) -eq ($reason -ceq 'VERIFIED')) "redacted diagnostic $($fixture.Expected)"
    }

    $mixed = Get-PaRuXSemanticBenchmarkSpec -Cohort MixedAst
    $mixedText = MetricsText $mixed
    Set-Content -LiteralPath $trx -Encoding utf8 -Value (TestXml $mixed.Method ($mixedText.Replace('py-ts-js-ast-mixed-v5', 'py-ts-js-ast-mixed-v2')))
    Check ($null -eq (Read-PaRuXSemanticBenchmarkProof -Path $trx -Spec $mixed)) 'older substring-scored cohort cannot certify current exact-rank precision'

    foreach ($wrong in @(
        $mixedText.Replace('verifiedJavaScriptPlants=4', 'verifiedJavaScriptPlants=3'),
        $mixedText.Replace('verifiedTypeScriptPlants=4', 'verifiedTypeScriptPlants=3'),
        $mixedText.Replace('verifiedPythonPlants=5', 'verifiedPythonPlants=4'),
        (($mixedText -split '\r?\n' | Where-Object { $_ -cnotlike '*verifiedJavaScriptPlants*' }) -join "`n")
    )) {
        Set-Content -LiteralPath $trx -Encoding utf8 -Value (TestXml $mixed.Method $wrong)
        Check ($null -eq (Read-PaRuXSemanticBenchmarkProof -Path $trx -Spec $mixed)) 'missing or incorrect fixed-cohort symbol verification'
    }
    foreach ($fixture in $fixtures) {
        Set-Content -LiteralPath $trx -Encoding utf8 -Value $fixture.Xml
        Check ($null -eq (Read-PaRuXSemanticBenchmarkProof -Path $trx -Spec $spec)) $fixture.Label
    }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
$runner = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'run-server-tests-throttled.ps1') -Raw
Check ($runner.Contains('Get-PaRuXSemanticBenchmarkBatch -Spec $benchmark -Discovered $names')) 'dedicated native runner branch'
Check ($runner.Contains("kind = 'semantic-index-50k-diagnostic'") -and
    $runner.Contains("nativeHardwareAcceptance = 'NOT RUN'")) 'index receipt is not full suite or native hardware acceptance'
Check ($runner.Contains('$null -eq $benchmark -and $source.Clean -and -not $Restart')) 'never reuses benchmark batches'
Check ($runner.Contains("evidenceDiagnostic = 'NOT_RUN'") -and
    $runner.Contains('$runSummary.benchmark.evidenceDiagnostic = $benchmarkDiagnostic') -and
    $runner.Contains('TEST_PROCESS_NONZERO')) 'existing runner persists only fixed benchmark-stage diagnostics'
Check ($runner.Contains('Read-PaRuXSemanticBenchmarkProof -Path $report -Spec $benchmark -InvocationStart $invocationStart') -and
    $runner.Contains('-InvocationFinish $invocationFinish -Diagnostic')) 'dedicated benchmark proof uses invocation boundaries'
Write-Host "Semantic index benchmark: $count synthetic receipt checks PASS. 50k execution and Windows acceptance NOT RUN."
