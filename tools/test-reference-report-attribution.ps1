#requires -Version 7.4
# Socket-free wrapper test: the child is an inert local script and never sends requests.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$benchmark = Join-Path $root 'scripts/benchmark-local-ai-competitors.ps1'
$tokens = $null
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($benchmark, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -ne 0) { throw 'Benchmark script does not parse.' }
$fixture = Join-Path ([System.IO.Path]::GetTempPath()) ('reference-report-' + [Guid]::NewGuid().ToString('N'))
$OutputDirectory = Join-Path $fixture 'output'
$reference = Join-Path $OutputDirectory 'reference-stream-chat'
$null = New-Item -ItemType Directory -Path $reference -Force
try {
    $parts = @(
        foreach ($name in @('New-CapabilityCell', 'Measure-ChatLatencyBatch', 'Get-ChatComparisonEvidence')) {
            $syntax = $ast.FindAll({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
            }, $true)
            if ($syntax.Count -ne 1) { throw 'Expected one production function definition.' }
            $syntax[0].Extent.Text
        }
    )
    $loaded = Join-Path $fixture 'wrapper-functions.ps1'
    Set-Content -LiteralPath $loaded -Value ($parts -join "`n") -Encoding utf8
    $child = @'
param([string]$OutputDirectory)
# Inert child. A missing input simulates returning without a report.
$payload = Join-Path $PSScriptRoot 'next-report.json'
if (Test-Path -LiteralPath $payload) {
    $text = Get-Content -LiteralPath $payload -Raw
    Set-Content -LiteralPath (Join-Path $OutputDirectory 'reference-stream-benchmark.json') -Value $text -Encoding utf8
}
'@
    Set-Content -LiteralPath (Join-Path $fixture 'benchmark-reference-stream.ps1') -Value $child -Encoding utf8
    . $loaded

    $ChatModelIdentity = 'fixture'; $ChatSystemPrompt = ''; $ChatDeveloperPrompt = ''
    $ChatMaxTokens = 16; $ChatTemperature = 0.0; $ChatTopP = 1.0
    $ChatFrequencyPenalty = 0.0; $ChatPresencePenalty = 0.0; $ChatParityManifestPath = ''
    $Repetitions = 20

    $targets = @(
        [pscustomobject]@{ Name = 'alpha'; BaseUrl = 'http://example.invalid/a'; Model = 'model-a' },
        [pscustomobject]@{ Name = 'beta'; BaseUrl = 'http://example.invalid/b'; Model = 'model-b' }
    )
    function ReportRow($Model) {
        return [ordered]@{
            model = $Model; reachable = $true; exactTokenRateAvailableForAllRuns = $true
            comparableRuns = 20; requestedRuns = 20; completedRuns = 20
            firstRequestMs = 11; medianTtftMs = 2; p95TtftMs = 3
            medianLastVisibleMs = 4; p95LastVisibleMs = 5
            medianOutputCharsPerSecond = 20; medianDecodeTokensPerSecond = 6
        }
    }
    function Run-Fixture([string]$Label, [System.Collections.IDictionary]$Alpha, [switch]$SeedLegacy) {
        $providers = [ordered]@{ beta = (ReportRow 'model-b') }
        $providers[$Label] = $Alpha
        $result = [ordered]@{
            providers = $providers
            parityEvidence = @{ speedAssertionEligible = $true; postRunIntegrityVerified = $true; status = 'fixture'; manifestSha256 = 'fixture' }
            latencyEvidence = 'fixture'
            providerSchedule = @{ strategy = 'fixture' }
        }
        $json = $result | ConvertTo-Json -Depth 10
        $json | Set-Content -LiteralPath (Join-Path $fixture 'next-report.json') -Encoding utf8
        if ($SeedLegacy) {
            $json | Set-Content -LiteralPath (Join-Path $reference 'reference-stream-benchmark.json') -Encoding utf8
        }
        $batch = Measure-ChatLatencyBatch -Targets $targets -Token ''
        if (-not $batch.results.beta.supported) { throw 'The independent provider was lost.' }
        $mapped = [ordered]@{
            alpha = @{ reachable = $true; chat = $batch.results.alpha }
            beta = @{ reachable = $true; chat = $batch.results.beta }
        }
        return $batch.results.alpha, (Get-ChatComparisonEvidence $mapped $targets $Repetitions $batch.parityEvidence), $batch
    }
    $positive, $comparison, $firstBatch = Run-Fixture 'alpha' (ReportRow 'model-a') -SeedLegacy
    if (-not $positive.supported -or $positive.model -cne 'model-a' -or -not $comparison.comparable) {
        throw 'Exact reported attribution should remain eligible in the synthetic wrapper fixture.'
    }

    $legacy = Join-Path $reference 'reference-stream-benchmark.json'
    $legacyHash = (Get-FileHash -LiteralPath $legacy -Algorithm SHA256).Hash
    Remove-Item -LiteralPath (Join-Path $fixture 'next-report.json')
    $absent = Measure-ChatLatencyBatch -Targets $targets -Token ''
    $absentRows = [ordered]@{
        alpha = @{ reachable = $true; chat = $absent.results.alpha }
        beta = @{ reachable = $true; chat = $absent.results.beta }
    }
    $absentComparison = Get-ChatComparisonEvidence $absentRows $targets $Repetitions $absent.parityEvidence
    if ($absent.results.alpha.state -cne 'FAILED' -or $absent.results.beta.state -cne 'FAILED' -or
        $absentComparison.comparable -or $null -ne $absent.parityEvidence) {
        throw 'A no-op child accepted the earlier identical-label report.'
    }
    if ($null -ne $absent.referenceReport) { throw 'A missing report must not be linked as evidence.' }

    $second, $comparison, $secondBatch = Run-Fixture 'alpha' (ReportRow 'model-a')
    if (-not $second.supported -or -not $comparison.comparable) { throw 'A fresh child report was not accepted.' }
    foreach ($path in @($firstBatch.referenceReport, $secondBatch.referenceReport)) {
        if ($path -cnotmatch '^reference-stream-chat/run-[0-9a-f]{32}/reference-stream-benchmark[.]json$' -or
            -not (Test-Path -LiteralPath (Join-Path $OutputDirectory $path) -PathType Leaf)) {
            throw 'The summary link does not identify this invocation report.'
        }
    }
    if ($firstBatch.referenceReport -ceq $secondBatch.referenceReport -or
        (Get-FileHash -LiteralPath $legacy -Algorithm SHA256).Hash -cne $legacyHash) {
        throw 'A report was reused or prior evidence changed.'
    }

    $missing = ReportRow 'model-a'
    $missing.Remove('model')
    $misses = [System.Collections.Generic.List[string]]::new()
    foreach ($case in @(
        @{ Tag = 'provider case'; Label = 'Alpha'; Row = (ReportRow 'model-a') },
        @{ Tag = 'model case'; Label = 'alpha'; Row = (ReportRow 'Model-a') },
        @{ Tag = 'model mismatch'; Label = 'alpha'; Row = (ReportRow 'other-model') },
        @{ Tag = 'missing model'; Label = 'alpha'; Row = $missing },
        @{ Tag = 'non-string model'; Label = 'alpha'; Row = (ReportRow @('model-a')) }
    )) {
        $row, $comparison, $ignored = Run-Fixture $case.Label $case.Row
        if ($row.state -cne 'FAILED' -or $row.supported -or $comparison.comparable -or
            $comparison.unqualifiedRequestedProviders -notcontains 'alpha') {
            $misses.Add($case.Tag)
        }
    }
    if ($misses.Count -ne 0) { throw ('Attribution fixtures were not refused: ' + ($misses -join ', ')) }
    Write-Output '8 socket-free benchmark attribution and freshness cases passed.'
} finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
