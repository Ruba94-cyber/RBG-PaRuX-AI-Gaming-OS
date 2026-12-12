# Runs only named, source-extracted SSE accounting functions. Never starts an HTTP server or benchmark.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script = Join-Path $PSScriptRoot '../../scripts/benchmark-reference-stream.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'Reference benchmark did not parse.' }
foreach ($name in @('Has-Property', 'Test-ExactStreamCounter', 'Measure-PairedCompletionWorkload', 'Assert-ParityJsonUniqueProperties',
                    'Assert-UnambiguousParityJson', 'Read-ReferenceSseEvidence', 'Build-ReferenceSample', 'Get-CompletePairedLatencyImprovements')) {
    $definition = $ast.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $false)
    if ($null -eq $definition) { throw "Missing accounting function $name." }
    . ([ScriptBlock]::Create($definition.Extent.Text))
}

$visible = 'data: {"choices":[{"delta":{"content":"sample"}}]}' + "`n`n"
$later = 'data: {"choices":[{"delta":{"content":" more"}}]}' + "`n`n"
$stop = 'data: {"choices":[{"finish_reason":"stop","delta":{}}]}' + "`n`n"
$usage = 'data: {"choices":[],"usage":{"completion_tokens":9,"completion_tokens_details":{"reasoning_tokens":0}}}' + "`n`n"
$newUsage = $usage.Replace(':9', ':11')
$done = "data: [DONE]`n`n"

function Observe([string]$Source, [string]$ExpectedModel = '') {
    $reader = [System.IO.StringReader]::new($Source)
    try { Read-ReferenceSseEvidence $reader ([System.Diagnostics.Stopwatch]::StartNew()) 64 5 $ExpectedModel }
    finally { $reader.Dispose() }
}

function Assert-Case([bool]$Pass, [string]$Name) {
    if (-not $Pass) { throw "Failed accounting case: $Name" }
    Write-Output "PASS $Name"
}

$r = Observe ($visible + $stop + $usage + $done)
$sample = Build-ReferenceSample $r ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and $sample.exactTokensPerSecond -gt 0 -and
    -not $r.invalidStream -and $r.finishReason -ceq 'stop' -and
    $r.completionTokens -eq 9 -and $r.reasoningTokens -eq 0 -and $r.text.ToString() -ceq 'sample') 'valid complete fixture'
$r = Observe ($visible + $stop + $usage + $later + $done)
Assert-Case (-not $r.invalidStream -and $null -eq $r.finishReason -and
    $null -eq $r.completionTokens -and $r.text.ToString() -ceq 'sample more') 'later text retires old metric'
$r = Observe ($visible + $stop + $usage + $later + $stop + $newUsage + $done)
Assert-Case (-not $r.invalidStream -and -not $r.usageConflict -and
    $r.finishReason -ceq 'stop' -and $r.completionTokens -eq 11) 'fresh tail certifies longer output'
$r = Observe ($visible + $stop + "event: custom`n" + $usage + $done)
Assert-Case (-not $r.invalidStream -and $null -eq $r.completionTokens -and $r.finishReason -ceq 'stop') 'custom usage cannot count'
$r = Observe ($visible + $stop + $usage.TrimEnd())
Assert-Case ($r.invalidStream -and $null -eq $r.completionTokens) 'undispatched usage cannot count'
$r = Observe ($visible + $stop + $usage.TrimEnd() + "`n" + $usage + $done)
Assert-Case ($r.invalidStream -and $null -eq $r.completionTokens) 'multi-data usage cannot count'
$r = Observe ($visible + $stop + $usage + 'data: {"error":{"message":"fixture refused"}}' + "`n`n" + $done)
Assert-Case ($r.invalidStream -and $r.text.ToString() -ceq 'sample') 'explicit error keeps visible diagnostics but invalidates evidence'
$r = Observe ($visible + $stop + $usage + $newUsage + $done)
Assert-Case ($r.usageConflict) 'different totals for same output stay contradictory'
$r = Observe ($visible + $stop + $usage + $stop.Replace('"stop"', '"length"') + $done)
Assert-Case ($r.invalidStream) 'conflicting finish reasons cannot certify one completion'
$r = Observe ($visible + $stop + $usage.Replace('"completion_tokens":9', '"completion_tokens":9,"completion_tokens":10') + $done)
Assert-Case ($r.invalidStream -and $null -eq $r.completionTokens) 'duplicate exact counter fields are refused'

$r = Observe ($visible + $stop + $usage + $later + $done)
$sample = Build-ReferenceSample $r ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case (-not $sample.comparable -and $null -eq $sample.exactTokensPerSecond -and
    $null -eq $sample.completionTokensPerSecondEndToEnd -and $sample.output -ceq 'sample more') 'stale counts never publish a rate'
$r = Observe ($visible + $stop.Replace('"stop"', '"tool_calls"') + $usage + $done)
$sample = Build-ReferenceSample $r ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case (-not $sample.comparable -and $null -eq $sample.exactTokensPerSecond) 'tool completion is not comparable visible generation'

$cases = [ordered]@{
    'multiple choices cannot credit aggregate usage' = '[{"index":0,"finish_reason":"stop"},{"index":1,"finish_reason":"stop"}]'
    'different choice index cannot credit usage' = '[{"index":1,"finish_reason":"stop"}]'
    'text index cannot credit usage' = '[{"index":"0","finish_reason":"stop"}]'
    'null index cannot credit usage' = '[{"index":null,"finish_reason":"stop"}]'
    'non-object choice cannot credit usage' = '[42]'
    'null choice list cannot credit usage' = 'null'
}
foreach ($case in $cases.GetEnumerator()) {
    $event = 'data: {"choices":' + $case.Value + '}' + "`n`n"
    $r = Observe ($visible + $event + $usage + $done)
    $sample = Build-ReferenceSample $r ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case ($r.invalidStream -and -not $sample.comparable -and
        $null -eq $sample.exactTokensPerSecond -and $null -eq $sample.completionTokensPerSecondEndToEnd) $case.Key
}
$explicitZero = $stop.Replace('"finish_reason"', '"index":0,"finish_reason"')
$sample = Build-ReferenceSample (Observe ($visible + $explicitZero + $usage + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and $sample.completionTokens -eq 9) 'explicit ordinal zero is accepted'

$cases = [ordered]@{
    'nonempty refusal cannot credit aggregate usage' = '{"refusal":"fixture refusal"}'
    'audio cannot credit aggregate usage' = '{"audio":{"data":"fixture"}}'
    'non-string content cannot credit aggregate usage' = '{"content":["fixture"]}'
}
foreach ($case in $cases.GetEnumerator()) {
    $event = 'data: {"choices":[{"delta":' + $case.Value + '}]}' + "`n`n"
    $r = Observe ($event + $visible + $stop + $usage + $done)
    $sample = Build-ReferenceSample $r ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case ($r.invalidStream -and -not $sample.comparable -and
        $null -eq $sample.exactTokensPerSecond -and $sample.output -ceq 'sample') $case.Key
}
$role = 'data: {"choices":[{"delta":{"role":"assistant","content":null,"refusal":"","audio":{}}}]}' + "`n`n"
$sample = Build-ReferenceSample (Observe ($role + $visible + $stop + $usage + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and $sample.output -ceq 'sample') 'ordinary role delta and empty placeholders remain neutral'

$exactVisible = $visible.Replace('"choices"', '"model":"fixture-exact","choices"')
$exactUsage = $usage.Replace('"choices"', '"model":"fixture-exact","choices"')
foreach ($reply in @(
    ($exactVisible + $stop + $usage),
    ($visible + $stop + $exactUsage)
)) {
    $sample = Build-ReferenceSample (Observe ($reply + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case ($sample.comparable -and $sample.exactTokensPerSecond -gt 0 -and
        $sample.responseModelEvidence -ceq 'matched') 'reported completion model matches exact request'
}

$identityCases = [ordered]@{
    'missing model' = $visible + $stop + $usage
    'case-only disagreement' = $exactVisible.Replace('fixture-exact', 'Fixture-exact') + $stop + $usage
    'other model after an exact report' = $exactVisible + $stop + $exactUsage.Replace('fixture-exact', 'other-model')
    'malformed model after an exact report' = $exactVisible + $stop + $exactUsage.Replace('"fixture-exact"', 'null')
    'model in custom event only' = $visible + $stop + $usage + "event: custom`n" + $exactUsage
    'model in unrelated metadata only' = $visible + $stop + $usage + 'data: {"model":"fixture-exact"}' + "`n`n"
}
foreach ($entry in $identityCases.GetEnumerator()) {
    $sample = Build-ReferenceSample (Observe ($entry.Value + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
    $expectedEvidence = if ($entry.Key -in ('case-only disagreement', 'other model after an exact report',
            'malformed model after an exact report')) { 'contradictory' } else { 'not-observed' }
    Assert-Case (-not $sample.comparable -and $null -eq $sample.exactTokensPerSecond -and
        $sample.responseModelEvidence -ceq $expectedEvidence -and
        $null -eq $sample.completionTokensPerSecondEndToEnd -and $sample.output -ceq 'sample' -and
        $sample.inconclusiveReason -like 'provider response*') $entry.Key
}

# Exact token counts are one workload gate, not evidence that the answers were identical.
function Make-LatencyRounds {
    for ($i = 1; $i -le 20; $i++) {
        [pscustomobject]@{ repetition = $i; completionTokens = 20 + $i }
    }
}
$subject = @(Make-LatencyRounds)
$peer = @(Make-LatencyRounds | Sort-Object repetition -Descending)
$r = Measure-PairedCompletionWorkload $subject $peer 20
Assert-Case ($r.state -ceq 'matched-token-count' -and $r.count -eq 0) 'match exact completion workload by round, not array order'
$peer = @(Make-LatencyRounds)
$peer[0].completionTokens = 2
$r = Measure-PairedCompletionWorkload $subject $peer 20
Assert-Case ($r.state -ceq 'different-token-count' -and $r.count -eq 1) 'shorter answer cannot win the latency assertion'
$peer = @(Make-LatencyRounds)
$peer[0].completionTokens, $peer[1].completionTokens = $peer[1].completionTokens, $peer[0].completionTokens
$r = Measure-PairedCompletionWorkload $subject $peer 20
Assert-Case ($r.state -ceq 'different-token-count' -and $r.count -eq 2) 'matching aggregate tokens cannot replace matched rounds'
$peer = @(Make-LatencyRounds)
$peer[1].repetition = 1
Assert-Case ((Measure-PairedCompletionWorkload $subject $peer 20).state -ceq 'unconfirmed') 'duplicate round is not matched'
Assert-Case ((Measure-PairedCompletionWorkload $subject $peer[0..18] 20).state -ceq 'unconfirmed') 'missing round is not matched'
foreach ($invalid in @($null, '21', 0, 21.0)) {
    $peer = @(Make-LatencyRounds)
    $peer[0].completionTokens = $invalid
    Assert-Case ((Measure-PairedCompletionWorkload $subject $peer 20).state -ceq 'unconfirmed') 'absent or non-positive exact token count is not matched'
}
$source = $ast.Extent.Text
$resolvedPair = $source.IndexOf('$workload = Measure-PairedCompletionWorkload', [StringComparison]::Ordinal)
$comparison = $source.IndexOf('$metrics = @(', [Math]::Max(0, $resolvedPair), [StringComparison]::Ordinal)
$reject = $source.IndexOf('$speedGateFailures.Add("Output workload', [Math]::Max(0, $resolvedPair), [StringComparison]::Ordinal)
Assert-Case ($resolvedPair -ge 0 -and $reject -gt $resolvedPair -and $comparison -gt $reject -and
    $source.Substring($reject, $comparison - $reject).Contains('continue')) 'incomparable rounds never reach the performance assertion'


# Twenty favorable rounds must not hide a discarded bad twenty-first round.
$subjectRuns = @(1..21 | ForEach-Object { [pscustomobject]@{ repetition = $_; ttftMs = 50.0 } })
$peerRuns = @(21..1 | ForEach-Object { [pscustomobject]@{ repetition = $_; ttftMs = 100.0 } })
$improvements = Get-CompletePairedLatencyImprovements $subjectRuns $peerRuns 21 'ttftMs'
Assert-Case ($improvements.Count -eq 21 -and @($improvements | Where-Object { $_ -ne 50.0 }).Count -eq 0) 'complete rounds pair by identity, not ordering'
foreach ($invalid in @(0.0, -1.0, [double]::NaN, [double]::PositiveInfinity, '100', $null)) {
    $peerRuns[0].ttftMs = $invalid
    Assert-Case ($null -eq (Get-CompletePairedLatencyImprovements $subjectRuns $peerRuns 21 'ttftMs')) 'one invalid peer invalidates the entire metric'
}
$peerRuns[0].ttftMs = 100.0
$subjectRuns[20].ttftMs = 0.0
Assert-Case ($null -eq (Get-CompletePairedLatencyImprovements $subjectRuns $peerRuns 21 'ttftMs')) 'zero subject latency cannot create an easy win'
$subjectRuns[20].ttftMs = 50.0
$subjectRuns[20].repetition = 20
Assert-Case ($null -eq (Get-CompletePairedLatencyImprovements $subjectRuns $peerRuns 21 'ttftMs')) 'duplicate identity cannot substitute for a missing round'
$subjectRuns[20].repetition = 21
Assert-Case ($null -eq (Get-CompletePairedLatencyImprovements $subjectRuns $peerRuns[1..20] 21 'ttftMs')) 'missing round cannot be omitted from confidence'
