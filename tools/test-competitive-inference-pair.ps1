#requires -Version 7.3
[CmdletBinding()]
param(
    [string]$Source = (Join-Path $PSScriptRoot '../scripts/benchmark-competitive-inference.ps1'),
    [string]$Review = (Join-Path $PSScriptRoot '../scripts/review-competitive-inference-pair.ps1')
)
$ErrorActionPreference = 'Stop'
# Test the selected producer's exact workload definitions. An older
# comparator may still define them inline.
$workloadSource = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($Source))) 'competitive-inference-workload.ps1'
if (Test-Path -LiteralPath $workloadSource -PathType Leaf) { . $workloadSource }
Set-StrictMode -Version Latest

$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($Source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'Producer must parse.' }
$names = @('Write-CompetitiveEvidenceFile', 'Get-ReferenceSequenceLength', 'Get-ContextPromptShape',
    'New-ContextPrompt', 'Get-FrozenPromptDigests', 'Get-EndpointPairingCode')
foreach ($fn in $ast.FindAll({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in $names
}, $false)) { . ([scriptblock]::Create($fn.Extent.Text)) }

$text = $ast.Extent.Text
$rawStart = $text.IndexOf('$evidenceRunId = $started.', [StringComparison]::Ordinal)
$rawEnd = $text.IndexOf('# Mandatory cells are paired', $rawStart, [StringComparison]::Ordinal)
$reportStart = $text.IndexOf('$losses=@(', [StringComparison]::Ordinal)
$reportEnd = $text.IndexOf("Write-Host ''", $reportStart, [StringComparison]::Ordinal)
$writeRaw = [scriptblock]::Create($text.Substring($rawStart, $rawEnd - $rawStart))
$writeReport = [scriptblock]::Create($text.Substring($reportStart, $reportEnd - $reportStart))
function Write-Host { }

$testRoot = [IO.Directory]::CreateTempSubdirectory('parux-private-fixture-counterbalance-').FullName
$script:passed = 0

function CandidateRun([string]$order, [int]$time, [string]$fault = '', [int]$plannedWarm = 1) {
    $OutputDirectory = $testRoot
    $started = [DateTime]::new(2026, 12, 21, 0, $time, 0, [DateTimeKind]::Utc)
    $ContextTargets = @(8192, 16384)
    $Concurrency = @(1, 2)
    $WarmupRuns = $plannedWarm
    $RunsPerCell = 2
    $PauseBetweenStacks = $true
    $MaxOutputTokens = 128
    $frozenPromptDigests = Get-FrozenPromptDigests $ContextTargets $MaxOutputTokens
    if ($fault -ceq 'different-prompt') { $frozenPromptDigests[16384] = 'a' * 64 }
    $stackOrder = if ($order -ceq 'left') { @('PaRuX','Competitor') } else { @('Competitor','PaRuX') }
    $PaRuXAuthHeader = 'private-left-header'
    $CompetitorAuthHeader = if ($fault -ceq 'auth-header-changed') { 'private-other-header' } else { 'private-right-header' }
    $parux = 'http://127.0.0.1:9411/private-fixture/v1/chat/completions'
    $competitor = 'http://127.0.0.1:9412/private-fixture/v1/chat/completions'
    if ($fault -ceq 'same-loopback-alt-path') {
        $competitor = 'http://localhost.:9411/private-fixture-alt/v1/chat/completions'
    }
    if ($fault -ceq 'same-loopback-alt-scheme') {
        $parux = 'http://127.0.0.1:443/private-fixture/v1/chat/completions'
        $competitor = 'https://[::ffff:127.0.0.1]/private-fixture-alt/v1/chat/completions'
    }
    if ($fault -ceq 'target-changed') { $parux = 'http://127.0.0.1:9413/private-fixture/v1/chat/completions' }
    $all = [Collections.Generic.List[object]]::new()
    foreach ($stack in $stackOrder) {
        $endpoint = if ($stack -ceq 'PaRuX') { $parux } else { $competitor }
        $model = if ($stack -ceq 'PaRuX' -and $fault -ceq 'model-changed') { 'private-left-model-b' }
            elseif ($stack -ceq 'PaRuX') { 'private-left-model' } else { 'private-right-model' }
        foreach ($context in $ContextTargets) {
            foreach ($parallel in $Concurrency) {
                foreach ($phase in @('warmup','measurement')) {
                    $rounds = if ($phase -ceq 'warmup') { $WarmupRuns } else { $RunsPerCell }
                    for ($run = 1; $run -le $rounds; $run++) {
                        for ($slot = 1; $slot -le $parallel; $slot++) {
                            # Receipt shape supplied by inert fixture, serializer and naming/hash use production.
                            $all.Add([pscustomobject]@{
                                stack=$stack; endpoint=$endpoint; model=$model; contextTargetTokens=$context
                                promptContentSha256=$frozenPromptDigests[$context]; concurrency=$parallel
                                phase=$phase; run=$run; requestIndex=$slot; responseModelEvidence='matched'
                                winnerComparable=$true; winnerDecodeTps=12345678; error="private string, including a quote `" and `n continuation"
                                fixtureStamp=$started.ToString('o')
                            })
                        }
                    }
                }
            }
        }
    }
    $measurement = ($all | Where-Object phase -CEQ measurement | Select-Object -First 1)
    $i = $all.IndexOf($measurement)
    switch ($fault) {
        'missing-slot' { $all.RemoveAt($i) }
        'duplicate-slot' { $all.Insert($i, $all[$i]) }
        'wrong-order' { $all.Add($all[0]); $all.RemoveAt(0) }
        'warmup-after-measured' { $row = $all[0]; $all.RemoveAt(0); $all.Insert(2, $row) }
        'extra-slot' { $all[$i].requestIndex = 64 }
        'returned-model' { $all[$i].responseModelEvidence = 'mismatch' }
        'prompt-unverified' { $all[$i].promptContentSha256 = 'f' * 64 }
        'mixed-target' { $all[$i].endpoint = 'http://localhost:9431/private-fixture/v1/chat/completions' }
        'same-target' { foreach ($row in $all) {
            $row.endpoint = 'http://127.0.0.1:9411/private-fixture/v1/chat/completions'
        } }
    }
    $cells = [Collections.Generic.List[object]]::new()
    foreach ($context in $ContextTargets) {
        foreach ($parallel in $Concurrency) {
            $cells.Add([pscustomobject]@{contextTargetTokens=$context; concurrency=$parallel; inconclusive=$false; paRuXWin=$true; tied=$false})
        }
    }
    . $writeRaw
    . $writeReport
    # The benchmark writer emitted its current real wall clock; deterministic
    # fixture instances represent separate previously completed intervals.
    $summary.completedUtc = $started.AddSeconds($(if ($fault -ceq 'overlapping') { 1800 } else { 5 })).ToString('o')
    # Legacy files could claim that alternative routes on the same listener
    # were independent. Prove the reviewer checks actual companion targets.
    if ($fault -cin @('same-loopback-alt-path','same-loopback-alt-scheme')) {
        $summary.fairness.endpointPairingCode = 'distinct_endpoints_not_runtime_attestation'
    }
    [IO.File]::Delete($json)
    Write-CompetitiveEvidenceFile $json { $summary | ConvertTo-Json -Depth 16 }
    return [pscustomobject]@{Report=$json; Raw=$csv; Summary=$summary}
}

function Check($first, $second, [string]$status, [string]$reason, [scriptblock]$check = { param($nothing) $true }) {
    $raw = & $Review -FirstReport $first.Report -SecondReport $second.Report
    $exitCode = $LASTEXITCODE
    $result = $raw | ConvertFrom-Json
    if ($result.status -cne $status -or $result.reason -cne $reason -or
        $exitCode -ne $(if ($status -ceq 'MATCHED_RECEIPTS') { 0 } else { 2 }) -or
        -not (& $check $result) -or $raw -cmatch 'private-|941[123]|12345678|bestInClassRuntimeGatePassed') {
        throw "$reason expected ($status); observed $($result.reason) ($($result.status))."
    }
    $script:passed++
}

try {
    $first = CandidateRun left 0
    $second = CandidateRun right 1
    $existing = @($first.Report, $first.Raw, $second.Report, $second.Raw) | Get-FileHash
    # Frozen synthetic examples from the prior inline v17 renderer.
    $historic = Get-FrozenPromptDigests @(8192, 16384) 128
    if ($historic[8192] -cne 'c0afcb1b1af34007ef1ae0952a871249f470551a3fe14323275eb327090cafad' -or
        $historic[16384] -cne 'a78481dcc098ba3c4a6c3070cdf33c7867c0cadb032557c90b845950a2322a6b') {
        throw 'The v17 published synthetic workload bytes changed.'
    }
    $script:passed++

    $matched = 'same_counterbalanced_schedule_and_request_identity'
    $incomplete = 'slot_or_request_evidence_incomplete'
    Check $first $second MATCHED_RECEIPTS $matched {
        param($e)
        $e.firstReport.warmup.scheduled -eq 12 -and $e.firstReport.measurement.scheduled -eq 24 -and
            $e.secondReport.warmup.missing -eq 0 -and $e.secondReport.measurement.duplicate -eq 0 -and
            $e.firstReport.stackOrderMatchesReceipt -and $e.secondReport.stackOrderMatchesReceipt -and
            $e.firstReport.firstStack -ceq 'PaRuX' -and $e.secondReport.firstStack -ceq 'Competitor'
    }
    Check $second $first MATCHED_RECEIPTS $matched
    $now = @($first.Report, $first.Raw, $second.Report, $second.Raw) | Get-FileHash
    if (($existing.Hash -join '|') -cne ($now.Hash -join '|')) { throw 'Review touched an existing evidence file.' }
    $script:passed++
    Check $first $first REFUSED duplicate_run
    Check $first (CandidateRun left 2) REFUSED not_counterbalanced
    Check (CandidateRun left 3 overlapping) (CandidateRun right 4) REFUSED overlapping_declared_runs
    Check $first (CandidateRun right 4 '' 0) REFUSED schedule_mismatch
    Check (CandidateRun left 3 '' 0) (CandidateRun right 4 '' 0) MATCHED_RECEIPTS $matched {
        param($e) $e.firstReport.warmup.scheduled -eq 0 -and $e.firstReport.warmup.unique -eq 0
    }
    Check $first (CandidateRun right 4 different-prompt) REFUSED prompt_schedule_mismatch
    # Two synthetic writer outputs can be internally consistent yet not
    # represent the published fixed workload. Keep their companion hashes valid.
    $noncanonical = @((CandidateRun left 3), (CandidateRun right 4))
    foreach ($run in $noncanonical) {
        $entry = $run.Summary.fairness.promptContentSchedule[0]
        $original = $entry.promptContentSha256
        $entry.promptContentSha256 = 'f' * 64
        $csvText = [IO.File]::ReadAllText($run.Raw).Replace($original, $entry.promptContentSha256)
        [IO.File]::WriteAllText($run.Raw, $csvText)
        $run.Summary.requestEvidence.sha256 = (Get-FileHash -LiteralPath $run.Raw -Algorithm SHA256).Hash.ToLowerInvariant()
        [IO.File]::WriteAllText($run.Report, ($run.Summary | ConvertTo-Json -Depth 16))
    }
    Check $noncanonical[0] $noncanonical[1] REFUSED noncanonical_prompt_schedule

    Check $first (CandidateRun right 4 target-changed) REFUSED target_or_requested_model_changed
    Check $first (CandidateRun right 4 model-changed) REFUSED target_or_requested_model_changed
    Check $first (CandidateRun right 4 auth-header-changed) REFUSED target_or_requested_model_changed
    $ignoredWinner = CandidateRun right 4
    $ignoredWinner.Summary.bestInClassRuntimeGatePassed = "private-not-a-winner"
    $ignoredWinner.Summary.paRuXWins = -993
    [IO.File]::WriteAllText($ignoredWinner.Report, ($ignoredWinner.Summary | ConvertTo-Json -Depth 16))
    Check $first $ignoredWinner MATCHED_RECEIPTS $matched
    Check $first (CandidateRun right 4 mixed-target) REFUSED mixed_stack_target_or_model
    Check $first (CandidateRun right 4 same-target) REFUSED unverified_endpoint_pair
    Check (CandidateRun left 2 same-loopback-alt-path) (CandidateRun right 4 same-loopback-alt-path) REFUSED unverified_endpoint_pair
    Check (CandidateRun left 2 same-loopback-alt-scheme) (CandidateRun right 4 same-loopback-alt-scheme) REFUSED unverified_endpoint_pair
    Check $first (CandidateRun right 4 missing-slot) INCOMPLETE_RECEIPTS $incomplete {
        param($e) $e.secondReport.measurement.missing -eq 1 -and $e.secondReport.warmup.missing -eq 0
    }
    Check $first (CandidateRun right 4 duplicate-slot) INCOMPLETE_RECEIPTS $incomplete {
        param($e) $e.secondReport.measurement.duplicate -eq 1 -and $e.secondReport.measurement.missing -eq 0
    }
    Check $first (CandidateRun right 4 extra-slot) INCOMPLETE_RECEIPTS $incomplete {
        param($e) $e.secondReport.measurement.unexpected -eq 1 -and $e.secondReport.measurement.missing -eq 1
    }
    Check $first (CandidateRun right 4 wrong-order) INCOMPLETE_RECEIPTS $incomplete {
        param($e) -not $e.secondReport.stackOrderMatchesReceipt
    }
    Check $first (CandidateRun right 4 warmup-after-measured) INCOMPLETE_RECEIPTS $incomplete {
        param($e) $e.secondReport.stackOrderMatchesReceipt -and -not $e.secondReport.slotOrderMatchesReceipt -and
            $e.secondReport.warmup.missing -eq 0 -and $e.secondReport.measurement.missing -eq 0
    }
    Check $first (CandidateRun right 4 prompt-unverified) INCOMPLETE_RECEIPTS $incomplete {
        param($e) $e.secondReport.measurement.unverifiedPrompt -eq 1
    }
    Check $first (CandidateRun right 4 returned-model) INCOMPLETE_RECEIPTS $incomplete {
        param($e) $e.secondReport.measurement.unverifiedResponseModel -eq 1
    }

    $swapped = CandidateRun right 4
    [IO.File]::Copy($first.Raw, $swapped.Raw, $true)
    Check $first $swapped REFUSED companion_digest_mismatch
    [IO.File]::Delete($swapped.Raw)
    Check $first $swapped REFUSED companion_unavailable_or_oversized
    $changed = CandidateRun right 4
    $changed.Summary.requestEvidence.fileName = '../private-never-read-me.csv'
    [IO.File]::WriteAllText($changed.Report, ($changed.Summary | ConvertTo-Json -Depth 16))
    Check $first $changed REFUSED invalid_companion_reference
    $duplicate = CandidateRun right 4
    $duplicateJson = [IO.File]::ReadAllText($duplicate.Report).Replace('"schemaVersion": 17,','"schemaVersion": 17,"SchemaVersion": 17,')
    [IO.File]::WriteAllText($duplicate.Report, $duplicateJson)
    Check $first $duplicate REFUSED ambiguous_report

    # A companion symlink is refused even when the target bytes have the exact expected hash.
    if (-not $IsWindows) {
        $symlink = CandidateRun right 4
        $moved = "$($symlink.Raw).moved"
        [IO.File]::Move($symlink.Raw, $moved)
        [void][IO.File]::CreateSymbolicLink($symlink.Raw, $moved)
        Check $first $symlink REFUSED companion_unavailable_or_oversized
    }
}
finally { [IO.Directory]::Delete($testRoot, $true) }
Microsoft.PowerShell.Utility\Write-Host "PASS $script:passed offline read-only saved counterbalance checks. No provider, GPU or model ran."
