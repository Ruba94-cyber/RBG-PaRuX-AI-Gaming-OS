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
    <UnitTestResult outcome="Passed" testName="Fixture label" testId="01" />
    <UnitTestResult outcome="NotExecuted" testId="02" />
  </Results>
  <TestDefinitions>
    <UnitTest id="01"><TestMethod className="PaRuX.Server.Tests.Alpha" name="Case1" /></UnitTest>
    <UnitTest id="02"><TestMethod className="PaRuX.Server.Tests.Alpha" name="Case2" /></UnitTest>
  </TestDefinitions>
  <ResultSummary outcome="Completed">
    <Counters total="2" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" notExecuted="1" />
  </ResultSummary>
</TestRun>
'@
    Set-Content -LiteralPath $report -Encoding utf8 -Value $data
    $proof = Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods
    Check ($null -ne $proof -and $proof.Passed -eq 1 -and $proof.Skipped -eq 1) 'passing TRX exposes skips separately'
    $expectedDigest = (Get-FileHash -LiteralPath $report -Algorithm SHA256).Hash
    $held = & {
        # There is no separate pathname hash available in this read. The
        # actual fixture bytes still supply the digest and parsed rows.
        function Get-FileHash { throw 'Independent evidence hash is not available.' }
        Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods
    }
    Check ($null -ne $held -and $held.Digest -ceq $expectedDigest -and $held.Total -eq 2 -and
        $held.Passed -eq 1 -and $held.Skipped -eq 1) 'one held XML snapshot supplies the digest and exact counts'
    [IO.File]::WriteAllText($report, $data + [Environment]::NewLine,
        [Text.UnicodeEncoding]::new($false, $true, $true))
    $unicode = Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods
    Check ($null -ne $unicode -and $unicode.Digest -ceq (Get-FileHash -LiteralPath $report -Algorithm SHA256).Hash -and
        $unicode.Passed -eq 1 -and $unicode.Skipped -eq 1) 'the digest includes the original binary encoding and BOM'
    Set-Content -LiteralPath $report -Encoding utf8 -Value $data

    $refused = & {
        function Get-Item {
            [CmdletBinding()]
            param([string]$LiteralPath, [switch]$Force)
            $item = Microsoft.PowerShell.Management\Get-Item @PSBoundParameters
            [pscustomobject]@{ FullName = $item.FullName; PSIsContainer = $false
                Attributes = ([int]$item.Attributes -bor [int][IO.FileAttributes]::Offline); Length = $item.Length }
        }
        Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods
    }
    Check ($null -eq $refused) 'metadata marked offline is not taken as an ordinary report'
    $refused = & {
        function Get-Item {
            [CmdletBinding()]
            param([string]$LiteralPath, [switch]$Force)
            $item = Microsoft.PowerShell.Management\Get-Item @PSBoundParameters
            [pscustomobject]@{ FullName = $item.FullName; PSIsContainer = $false
                Attributes = $item.Attributes; Length = (128MB + 1) }
        }
        Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods
    }
    Check ($null -eq $refused) 'oversized diagnostic report is not admitted'

    Set-Content -LiteralPath $report -Encoding utf8 -Value ($data.Replace('aborted="0"', 'aborted="1"'))
    Check ($null -eq (Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods)) 'a canceled result cannot earn a receipt'
    Set-Content -LiteralPath $report -Encoding utf8 -Value $data
    Check ($null -eq (Read-PaRuXThrottledReport -Path $report -Expected 3 -RequiredMethods ($batch.Methods + "Extra.Case"))) 'incomplete result refused'
    Set-Content -LiteralPath $report -Encoding utf8 -Value ($data.Replace('name="Case2"', 'name="AnotherCase"'))
    Check ($null -eq (Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods)) 'counts do not hide a substituted method'
    Set-Content -LiteralPath $report -Encoding utf8 -Value ($data.Replace('testId="02"', 'testId="01"'))
    Check ($null -eq (Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods)) 'definition without its result cannot count'
    Set-Content -LiteralPath $report -Encoding utf8 -Value $data
    Write-PaRuXThrottledCheckpoint -Marker $marker -Commit $commit -Batch $batch -Proof $proof
    Check (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batch) 'same exact report'
    $reused = $null
    Check (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batch -Proof ([ref]$reused)) 'same exact report exposes counts'
    Check ($reused.Passed -eq 1 -and $reused.Skipped -eq 1 -and $reused.Total -eq 2) 'resumed counts come from the report'

    $summary = Join-Path $fixture 'throttled-summary.json'
    $snapshot = [ordered]@{
        status = 'IN_PROGRESS'; nativeHardwareAcceptance = 'NOT RUN'
        batches = @([ordered]@{ name = 'A'; status = 'RUNNING'; passed = $null })
    }
    Write-PaRuXThrottledSummary -Path $summary -Summary $snapshot
    $first = Get-Content -LiteralPath $summary -Raw | ConvertFrom-Json -AsHashtable
    Check ($first.status -ceq 'IN_PROGRESS' -and $first.batches[0].status -ceq 'RUNNING') 'interrupted snapshot never reports a test pass'
    $snapshot.status = 'PASS_WITH_SKIPS'
    $snapshot.batches[0].status = 'PASS_WITH_SKIPS'
    $snapshot.batches[0].passed = $reused.Passed
    Write-PaRuXThrottledSummary -Path $summary -Summary $snapshot
    $final = Get-Content -LiteralPath $summary -Raw | ConvertFrom-Json -AsHashtable
    Check ($final.status -ceq 'PASS_WITH_SKIPS' -and $final.batches[0].passed -eq 1 -and $final.nativeHardwareAcceptance -ceq 'NOT RUN') 'atomic replacement keeps hardware state separate'
    Check (@(Get-ChildItem -LiteralPath $fixture -Filter 'throttled-summary.json.*.tmp').Count -eq 0) 'no stranded report staging file'

    $now = [DateTimeOffset]::UtcNow
    $fresh = [ordered]@{
        schemaVersion = 1; kind = 'server-throttled-diagnostic'; sourceCommit = $commit; cleanSource = $true
        startedUtc = $now.AddSeconds(-3).ToString('o'); completedUtc = $now.AddSeconds(-2).ToString('o')
        updatedUtc = $now.AddSeconds(-2).ToString('o'); status = 'PASS_WITH_SKIPS'; stage = 'results'; nativeHardwareAcceptance = 'NOT RUN'
        batches = @(
            [ordered]@{ name = 'A'; expectedMethods = 2; status = 'PASS_WITH_SKIPS'; reused = $true; passed = 1; skipped = 1; total = 2 },
            [ordered]@{ name = 'other-namespaces'; expectedMethods = 1; status = 'PASS'; reused = $false; passed = 3; skipped = 0; total = 3 }
        )
    }
    function Read-FixtureAggregate {
        Read-PaRuXCompletedThrottleSummary -Text ($fresh | ConvertTo-Json -Depth 6) -ExpectedCommit $commit -NotBefore $now.AddSeconds(-5)
    }
    $aggregate = Read-FixtureAggregate
    Check ($null -ne $aggregate -and $aggregate.status -ceq 'PASS_WITH_SKIPS' -and
        $aggregate.passed -eq 4 -and $aggregate.skipped -eq 1 -and $aggregate.total -eq 5 -and
        $aggregate.distinctDiscoveredMethods -eq 3 -and $aggregate.reusedBatches -eq 1) 'exact fresh child summary aggregates distinctly'
    Check ($null -eq (Read-PaRuXCompletedThrottleSummary -Text ($fresh | ConvertTo-Json -Depth 6) -ExpectedCommit ('b' * 40) -NotBefore $now.AddSeconds(-5))) 'wrong child SHA refused'
    Check ($null -eq (Read-PaRuXCompletedThrottleSummary -Text ($fresh | ConvertTo-Json -Depth 6) -ExpectedCommit $commit -NotBefore $now)) 'stale child summary refused'
    $runId = 'a' * 32
    function Read-FixtureInvocation {
        Read-PaRuXCompletedThrottleSummary -Text ($fresh | ConvertTo-Json -Depth 6) -ExpectedCommit $commit -NotBefore $now.AddSeconds(-5) -ExpectedInvocationId $runId
    }
    Check ($null -eq (Read-FixtureInvocation)) 'a prior legacy child cannot satisfy a bound invocation'
    $fresh.invocationId = 'b' * 32
    Check ($null -eq (Read-FixtureInvocation)) 'another simultaneous invocation cannot supply the summary'
    $fresh.invocationId = $runId
    Check ($null -ne (Read-FixtureInvocation)) 'the exact independently guarded child receipt is accepted'
    $fresh.invocationId = $runId.ToUpperInvariant()
    Check ($null -eq (Read-FixtureInvocation)) 'noncanonical invocation is refused'
    $fresh.Remove('invocationId')
    $fresh.cleanSource = $false
    Check ($null -eq (Read-FixtureAggregate)) 'dirty child summary refused'
    $fresh.cleanSource = $true
    $fresh.batches[1].name = 'A'
    Check ($null -eq (Read-FixtureAggregate)) 'duplicate summary batches refused'
    $fresh.batches[1].name = 'other-namespaces'
    $fresh.batches[1].passed = 2
    Check ($null -eq (Read-FixtureAggregate)) 'contradictory summary counts refused'
    $fresh.batches[1].passed = 3
    $fresh.status = 'PASS'
    Check ($null -eq (Read-FixtureAggregate)) 'aggregate cannot hide skipped tests'
    $fresh.status = 'PASS_WITH_SKIPS'
    $fresh.nativeHardwareAcceptance = 'PASS'
    Check ($null -eq (Read-FixtureAggregate)) 'summary cannot claim hardware validation'
    $fresh.nativeHardwareAcceptance = 'NOT RUN'
    $fresh.batches[0].status = 'RUNNING'
    Check ($null -eq (Read-FixtureAggregate)) 'a running batch cannot earn full-suite evidence'
    $identity = [pscustomobject]@{ Commit = $commit; Clean = $true }
    . (Join-Path $PSScriptRoot 'throttled-test-scope.ps1')
    Check ((Get-PaRuXThrottleOutputPath -Source $identity -Configuration Release) -ceq
        ".ai/artifacts/throttled-tests/$commit-release-x64") 'Release/x64 evidence stays separate from default configuration'

    Check (-not (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit ('b' * 40) -Batch $batch)) 'different commit refused'
    Check (-not (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batches[1])) 'different batch refused'
    Add-Content -LiteralPath $report -Value '<!-- harmless new bytes are still a different report -->'
    Check (-not (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batch)) 'changed report refused'
    Remove-Item -LiteralPath $report
    Check (-not (Test-PaRuXThrottledCheckpoint -Marker $marker -Report $report -Commit $commit -Batch $batch)) 'missing report refused'
    Set-Content -LiteralPath $report -Encoding utf8 -Value '<TestRun/>'
    Check ($null -eq (Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods)) 'malformed report refused'
} finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
'PASS: batch discovery and truthful clean-source checkpoint fixtures.'
