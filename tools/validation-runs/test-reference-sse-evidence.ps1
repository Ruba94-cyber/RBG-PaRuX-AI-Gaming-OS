# Runs only named, source-extracted SSE accounting functions. Never starts an HTTP server or benchmark.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script = Join-Path $PSScriptRoot '../../scripts/benchmark-reference-stream.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'Reference benchmark did not parse.' }
foreach ($name in @('Has-Property', 'Test-ExactStreamCounter', 'Measure-PairedReportedWorkload',
                    'Measure-PairedCompletionWorkload', 'Measure-PairedPromptWorkload', 'Assert-ParityJsonUniqueProperties',
                    'Assert-UnambiguousParityJson', 'Read-ReferenceSseEvidence', 'Build-ReferenceSample', 'Get-CompletePairedLatencyImprovements',
                    'Percentile', 'Get-MedianBootstrapConfidenceInterval', 'Test-MinimumVisibleLatencyGain')) {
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
# All frames deliberately report the same exact model; only the per-reply ID varies.
$identifiedVisible = $visible.Replace('{"choices"', '{"model":"fixture-exact","id":"reply-a","choices"')
$identifiedStop = $stop.Replace('{"choices"', '{"id":"reply-a","choices"')
$identifiedUsage = $usage.Replace('{"choices"', '{"id":"reply-a","choices"').Replace('"completion_tokens":9', '"completion_tokens":9,"prompt_tokens":31')
$sameReply = $identifiedVisible + $identifiedStop + $identifiedUsage
$sample = Build-ReferenceSample (Observe ($sameReply + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and $sample.promptTokens -eq 31 -and $sample.completionTokens -eq 9) 'matched completion IDs retain exact counters'

# Each message is split at JSON whitespace, not across actual completions.
$multiVisible = $later.Replace('{"choices"', '{"id":"reply-a","choices"').Replace(
    ',"choices":', (',' + "`n" + 'data: "choices":'))
$multiStop = $identifiedStop.Replace(',"choices":', (',' + "`n" + 'data: "choices":'))
$multiUsage = $identifiedUsage.Replace(',"prompt_tokens":', (',' + "`n" + 'data: "prompt_tokens":'))
$sample = Build-ReferenceSample (Observe ($identifiedVisible + $multiVisible + $multiStop + $multiUsage + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and $sample.promptTokens -eq 31 -and $sample.completionTokens -eq 9 -and
    $sample.responseModelEvidence -ceq 'matched' -and $sample.responseCompletionEvidence -ceq 'matched' -and
    $sample.output -ceq 'sample more') 'multiline choice finish and usage keep the exact requested model and completion'

$fieldLimit = "data:`n" * 31
$atFieldLimit = Build-ReferenceSample (Observe ($identifiedVisible + $identifiedStop + $fieldLimit + $identifiedUsage + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($atFieldLimit.comparable -and $atFieldLimit.promptTokens -eq 31 -and $atFieldLimit.completionTokens -eq 9) 'exact per-event field budget admits a valid document'

$largeField = 'x' * 70000
$overCharacterLimit = $identifiedUsage.Replace(',"prompt_tokens":', (',"first":"' + $largeField + '",' + "`n" +
    'data: "second":"' + $largeField + '","prompt_tokens":'))
$badMultiline = [ordered]@{
    'multiple JSON values in a standard dispatch cannot verify' = $identifiedUsage.TrimEnd() + "`n" + $identifiedUsage
    'newline inside a JSON string cannot verify' = $identifiedUsage.Replace('"reply-a"', ('"rep' + "`n" + 'data: ly-a"'))
    'duplicates across different data fields cannot verify' = $multiUsage.Replace('"prompt_tokens":31', '"completion_tokens":10,"prompt_tokens":31')
    'event field count beyond the cap cannot verify' = "data:`n" + $fieldLimit + $identifiedUsage
    'joined content beyond the per-event character cap cannot verify' = $overCharacterLimit
}
foreach ($case in $badMultiline.GetEnumerator()) {
    $sample = Build-ReferenceSample (Observe ($identifiedVisible + $identifiedStop + $case.Value + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case (-not $sample.comparable -and $null -eq $sample.promptTokens -and $null -eq $sample.completionTokens -and
        $null -eq $sample.exactTokensPerSecond -and $sample.output -ceq 'sample') $case.Key
}
$r = Observe ($identifiedVisible + $identifiedStop + $multiUsage.TrimEnd()) 'fixture-exact'
Assert-Case ($r.invalidStream -and $null -eq $r.completionTokens) 'an undispatched multiline EOF usage event cannot verify'

$meta = 'data: {"id":"metadata-reply","usage":null}' + "`n`n"
$custom = "event: custom`n" + $identifiedUsage.Replace('"reply-a"', '"unrelated-event"')
$sample = Build-ReferenceSample (Observe ($identifiedVisible + $meta + $identifiedStop + $custom + $identifiedUsage + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and $sample.promptTokens -eq 31 -and $sample.completionTokens -eq 9) 'metadata-only and custom events cannot rebind the completion'

$completionCases = [ordered]@{
    'another reply cannot lend its usage to the same model' = $identifiedVisible + $identifiedStop + $identifiedUsage.Replace('"reply-a"', '"reply-b"')
    'another reply cannot lend its finish to the same model' = $identifiedVisible + $identifiedStop.Replace('"reply-a"', '"reply-b"') + $identifiedUsage
    'completion IDs compare ordinally' = $identifiedVisible + $identifiedStop + $identifiedUsage.Replace('"reply-a"', '"Reply-A"')
    'identified output cannot borrow unidentified final usage' = $identifiedVisible + $identifiedStop + $identifiedUsage.Replace('"id":"reply-a",', '')
    'unidentified output cannot borrow identified final usage' = $identifiedVisible.Replace('"id":"reply-a",', '') + $stop + $identifiedUsage
    'non-canonical ID field cannot attest a reply' = $sameReply.Replace('"id":', '"ID":')
    'numeric completion ID cannot attest a reply' = $identifiedVisible + $identifiedStop + $identifiedUsage.Replace('"reply-a"', '123')
    'null completion ID cannot attest a reply' = $identifiedVisible + $identifiedStop + $identifiedUsage.Replace('"reply-a"', 'null')
    'blank completion ID cannot attest a reply' = $identifiedVisible + $identifiedStop + $identifiedUsage.Replace('"reply-a"', '" "')
    'oversized completion ID cannot attest a reply' = $identifiedVisible + $identifiedStop + $identifiedUsage.Replace('"reply-a"', ('"' + ('x' * 257) + '"'))
}
foreach ($case in $completionCases.GetEnumerator()) {
    $sample = Build-ReferenceSample (Observe ($case.Value + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case (-not $sample.comparable -and $null -eq $sample.promptTokens -and
        $null -eq $sample.completionTokens -and $null -eq $sample.reasoningTokens -and
        $null -eq $sample.exactTokensPerSecond -and $null -eq $sample.completionTokensPerSecondEndToEnd -and
        $sample.output -ceq 'sample' -and $null -ne $sample.ttftMs) $case.Key
}

$earlyCompletionOnly = 'data: {"usage":{"completion_tokens":9}}' + "`n`n"
$earlyReasoningOnly = 'data: {"usage":{"completion_tokens_details":{"reasoning_tokens":0}}}' + "`n`n"
$exactEarlyUsage = $usage.Replace('"completion_tokens":9', '"prompt_tokens":31,"completion_tokens":9')
$exactVisibleForEarlyUsage = $visible.Replace('"choices"', '"model":"fixture-exact","choices"')
$sample = Build-ReferenceSample (Observe ($exactVisibleForEarlyUsage + $exactEarlyUsage + $stop + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case (-not $sample.comparable -and $null -eq $sample.exactTokensPerSecond -and
    $null -eq $sample.completionTokensPerSecondEndToEnd -and $null -eq $sample.completionTokens -and
    $null -eq $sample.reasoningTokens -and $sample.promptTokens -eq 31 -and $sample.output -ceq 'sample') 'finish alone cannot certify earlier output counts; prompt and visible output remain'
$sample = Build-ReferenceSample (Observe ($visible + $earlyCompletionOnly + $stop + $earlyReasoningOnly + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case (-not $sample.comparable -and $null -eq $sample.completionTokens -and
    $null -eq $sample.completionTokensPerSecondEndToEnd -and $sample.reasoningTokens -eq 0) 'only reasoning count appears after finish'
$sample = Build-ReferenceSample (Observe ($visible + $earlyReasoningOnly + $stop + $earlyCompletionOnly + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case (-not $sample.comparable -and $null -eq $sample.exactTokensPerSecond -and
    $sample.completionTokens -eq 9 -and $null -eq $sample.reasoningTokens) 'only total output count appears after finish'
$sample = Build-ReferenceSample (Observe ($visible + $usage + $stop + $usage + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and $sample.completionTokens -eq 9 -and $sample.reasoningTokens -eq 0) 'same counters re-observed after finish qualify'
$sample = Build-ReferenceSample (Observe ($visible + $usage + $stop + $newUsage + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case (-not $sample.comparable -and $null -eq $sample.completionTokens -and
    $sample.inconclusiveReason -like '*contradictory*') 'early counters remain available for contradiction checks'
$sameFrame = $stop.Replace('}]}','}],"usage":{"completion_tokens":9,"completion_tokens_details":{"reasoning_tokens":0}}}')
$sample = Build-ReferenceSample (Observe ($visible + $sameFrame + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and $sample.completionTokens -eq 9 -and $sample.reasoningTokens -eq 0) 'finish and final usage in a single frame qualify'
$sample = Build-ReferenceSample (Observe ($visible + $stop + $usage + $later + $newUsage + $stop + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case (-not $sample.comparable -and $null -eq $sample.completionTokens -and
    $sample.output -ceq 'sample more') 'new visible output retires previously qualified counters'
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
Assert-Case ($r.invalidStream -and $null -eq $r.completionTokens) 'two JSON documents in one dispatched usage event cannot count'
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
# Falsey values are not proof that hidden or tool output was absent.
$badDeltaShapes = [ordered]@{
    'numeric delta is not an omitted delta' = '0'
    'array delta is not an omitted delta' = '[]'
    'false reasoning is not empty text' = '{"reasoning":false}'
    'numeric reasoning text is malformed' = '{"reasoning_content":0}'
    'empty thinking object is not empty text' = '{"thinking":{}}'
    'false tool calls is not an empty tool array' = '{"tool_calls":false}'
    'null tool array member is not an empty tool array' = '{"tool_calls":[null]}'
    'empty function name is not an empty function object' = '{"function_call":""}'
    'empty function array is not an empty function object' = '{"function_call":[]}'
}
foreach ($case in $badDeltaShapes.GetEnumerator()) {
    $stream = $visible + ('data: {"choices":[{"delta":' + $case.Value + '}]}' + "`n`n") + $stop + $usage + $done
    $sample = Build-ReferenceSample (Observe $stream) ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case (-not $sample.comparable -and
        $sample.inconclusiveReason -ceq 'provider stream did not contain unambiguous dispatched evidence' -and
        $null -eq $sample.completionTokens -and $null -eq $sample.exactTokensPerSecond -and
        $sample.output -ceq 'sample') $case.Key
}
$emptyShapes = 'data: {"choices":[{"delta":{"reasoning":"","reasoning_content":null,"thinking":"","tool_calls":[],"function_call":{}}}]}' + "`n`n"
$sample = Build-ReferenceSample (Observe ($visible + $emptyShapes + $stop + $usage + $done)) ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($sample.comparable -and -not $sample.reasoningObserved -and $sample.output -ceq 'sample') 'shape-correct empty optional fields remain compatible'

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

# Input usage is verified independently of exact output rates. All frames are
# in-memory and the only admitted model is the exact fixture request ID.
$promptUsage = $usage.Replace('"completion_tokens":9', '"prompt_tokens":31,"completion_tokens":9')
$promptOnly = 'data: {"choices":[],"usage":{"prompt_tokens":31}}' + "`n`n"
foreach ($reply in @(
    ($exactVisible + $stop + $promptUsage),
    ($promptOnly + $exactVisible + $later + $stop + $usage),
    ($exactVisible + $promptOnly + $stop + $promptUsage)
)) {
    $sample = Build-ReferenceSample (Observe ($reply + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case ($sample.promptTokens -eq 31 -and $sample.comparable -and
        $sample.exactTokensPerSecond -gt 0) 'consistent exact input count survives later visible output and keeps exact output diagnostics'
}

$unknownInput = [ordered]@{
    'no prompt counter' = $usage
    'total is not a fallback for prompt' = $usage.Replace('"completion_tokens":9', '"total_tokens":40,"completion_tokens":9')
    'case alias is not a canonical prompt counter' = $promptUsage.Replace('prompt_tokens', 'Prompt_Tokens')
    'usage field alias is not canonical' = $promptUsage.Replace('"usage"', '"Usage"')
    'null present counter is not absent usage' = $promptUsage.Replace('"prompt_tokens":31', '"prompt_tokens":null')
    'numeric-looking text is not exact input' = $promptUsage.Replace(':31', ':"31"')
    'decimal is not an integer counter' = $promptUsage.Replace(':31', ':31.0')
    'boolean is not a count' = $promptUsage.Replace(':31', ':true')
    'zero prompt is not a positive observation' = $promptUsage.Replace(':31', ':0')
    'negative prompt is not admissible' = $promptUsage.Replace(':31', ':-1')
    'overflow prompt is not admissible' = $promptUsage.Replace(':31', ':2147483648')
    'conflicting prompt remains unconfirmed even with a later matching report' =
        $promptOnly + $promptUsage.Replace(':31', ':32') + $promptUsage
    'custom event does not supply input accounting' = "event: custom`n" + $promptOnly + $usage
    'null usage placeholder cannot supply input accounting' = 'data: {"usage":null}' + "`n`n" + $usage
}
foreach ($entry in $unknownInput.GetEnumerator()) {
    $sample = Build-ReferenceSample (Observe ($exactVisible + $stop + $entry.Value + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case ($null -eq $sample.promptTokens -and $sample.comparable -and
        $sample.exactTokensPerSecond -gt 0 -and $sample.output -ceq 'sample') $entry.Key
}
$aliasModelSample = Build-ReferenceSample (Observe (
    $exactVisible.Replace('"model"', '"Model"') + $stop + $promptUsage + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
Assert-Case ($null -eq $aliasModelSample.promptTokens -and $aliasModelSample.comparable -and
    $aliasModelSample.exactTokensPerSecond -gt 0) 'model property alias does not grant prompt credit or change legacy output diagnostics'

$malformedInput = [ordered]@{
    'foreign model cannot certify its prompt count' = $exactVisible + $stop +
        $promptUsage.Replace('"choices"', '"model":"other-model","choices"')
    'unidentified completion cannot certify prompt usage' = $visible + $stop + $promptUsage
    'ambiguous repeated prompt property cannot certify usage' = $exactVisible + $stop +
        $promptUsage.Replace('"prompt_tokens":31', '"prompt_tokens":31,"Prompt_Tokens":31')
}
foreach ($entry in $malformedInput.GetEnumerator()) {
    $sample = Build-ReferenceSample (Observe ($entry.Value + $done) 'fixture-exact') ([System.Diagnostics.Stopwatch]::StartNew())
    Assert-Case ($null -eq $sample.promptTokens -and -not $sample.comparable -and
        $sample.output -ceq 'sample') $entry.Key
}

# Exact token counts are one workload gate, not evidence that the answers were identical.
function Make-LatencyRounds {
    for ($i = 1; $i -le 20; $i++) {
        [pscustomobject]@{ repetition = $i; completionTokens = 20 + $i; promptTokens = 80 + $i }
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
$peer = @(Make-LatencyRounds | Sort-Object repetition -Descending)
$r = Measure-PairedPromptWorkload $subject $peer 20
Assert-Case ($r.state -ceq 'matched-token-count' -and $r.count -eq 0) 'compare exact input by unique round independently of ordering'
$peer = @(Make-LatencyRounds)
$peer[0].promptTokens, $peer[1].promptTokens = $peer[1].promptTokens, $peer[0].promptTokens
$r = Measure-PairedPromptWorkload $subject $peer 20
Assert-Case ($r.state -ceq 'different-token-count' -and $r.count -eq 2 -and
    (Measure-PairedCompletionWorkload $subject $peer 20).state -ceq 'matched-token-count') 'identical output and aggregate input cannot hide per-round input mismatches'
foreach ($invalid in @($null, '81', 0, 81.0)) {
    $peer = @(Make-LatencyRounds)
    $peer[0].promptTokens = $invalid
    Assert-Case ((Measure-PairedPromptWorkload $subject $peer 20).state -ceq 'unconfirmed') 'unknown or nonpositive input is not matched'
}
$peer = @(Make-LatencyRounds)
$peer[0].repetition = 2
Assert-Case ((Measure-PairedPromptWorkload $subject $peer 20).state -ceq 'unconfirmed') 'duplicate input round cannot stand in for the missing one'
Assert-Case ((Measure-PairedPromptWorkload $subject $peer[1..19] 20).state -ceq 'unconfirmed') 'incomplete input cohort never qualifies'

$source = $ast.Extent.Text
$resolvedPair = $source.IndexOf('$workload = Measure-PairedCompletionWorkload', [StringComparison]::Ordinal)
$comparison = $source.IndexOf('$metrics = @(', [Math]::Max(0, $resolvedPair), [StringComparison]::Ordinal)
$reject = $source.IndexOf('$speedGateFailures.Add("Output workload', [Math]::Max(0, $resolvedPair), [StringComparison]::Ordinal)
Assert-Case ($resolvedPair -ge 0 -and $reject -gt $resolvedPair -and $comparison -gt $reject -and
    $source.Substring($reject, $comparison - $reject).Contains('continue')) 'incomparable rounds never reach the performance assertion'

$resolvedPromptPair = $source.IndexOf('$promptWorkload = Measure-PairedPromptWorkload', [StringComparison]::Ordinal)
$rejectPrompt = $source.IndexOf('$speedGateFailures.Add("Input workload', [StringComparison]::Ordinal)
$confidence = $source.IndexOf('$pairedImprovements = Get-CompletePairedLatencyImprovements', [StringComparison]::Ordinal)
Assert-Case ($resolvedPromptPair -gt $resolvedPair -and $rejectPrompt -gt $resolvedPromptPair -and
    $comparison -gt $rejectPrompt -and $confidence -gt $comparison -and
    $source.Substring($rejectPrompt, $comparison - $rejectPrompt).Contains('continue')) 'input mismatch or absence blocks both performance and confidence assertions'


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

# Run the actual isolated assertion branch against in-memory samples, not the
# benchmark entrypoint. No test stub for the confidence computation.
$assertionBranches = @($ast.FindAll({ param($node)
    $node -is [System.Management.Automation.Language.IfStatementAst] -and
    $node.Clauses[0].Item1.Extent.Text -ceq '-not [string]::IsNullOrWhiteSpace($AssertProvider)' -and
    $node.Extent.Text.Contains('$speedComparisons.Add(')
}, $false))
if ($assertionBranches.Count -ne 1) { throw 'Expected the one reference speed assertion branch.' }
$assertionBranch = [scriptblock]::Create($assertionBranches[0].Extent.Text)

function Invoke-SyntheticSpeedAssertion([object]$PeerPrompt) {
    $AssertProvider = 'subject'
    $TolerancePercent = 0.0
    $MinimumVisibleLatencyGainPercent = 10.0
    $Repetitions = 20
    $speedGateFailures = [Collections.Generic.List[string]]::new()
    $speedComparisons = [Collections.Generic.List[object]]::new()
    $parityEvidence = @{ speedAssertionEligible = $true; postRunIntegrityVerified = $true }
    $report = [ordered]@{
        speedAssertion = [ordered]@{ speedAssertionEligible = $true }
        providers = [ordered]@{}
    }
    foreach ($name in @('subject', 'peer')) {
        $latency = if ($name -ceq 'subject') { 50.0 } else { 100.0 }
        $runs = @(1..20 | ForEach-Object {
            $prompt = if ($name -ceq 'peer' -and $_ -eq 1) { $PeerPrompt } else { 81 }
            [pscustomobject]@{
                repetition = $_; ttftMs = $latency; lastVisibleMs = $latency
                promptTokens = $prompt; completionTokens = 20
            }
        })
        $report.providers[$name] = [ordered]@{
            reachable = $true; allRunsComparable = $true; runs = $runs
            medianTtftMs = $latency; p95TtftMs = $latency
            medianLastVisibleMs = $latency; p95LastVisibleMs = $latency
            medianDecodeTokensPerSecond = 50.0
        }
    }
    & $assertionBranch
    return $report
}

$valid = Invoke-SyntheticSpeedAssertion 81
Assert-Case ($valid.speedAssertion.result -ceq 'pass' -and
    $valid.speedAssertion.comparisons[0].pairedMedianLatencyImprovement.ttftMs.pairedSamples -eq 20) 'matching input and output allow the real paired confidence calculation'
foreach ($inputCase in @(@{ Count = 82; Status = 'different-token-count' }, @{ Count = $null; Status = 'unconfirmed' })) {
    $blocked = Invoke-SyntheticSpeedAssertion $inputCase.Count
    $pair = $blocked.speedAssertion.comparisons[0]
    Assert-Case ($blocked.speedAssertion.result -ceq 'fail' -and -not $blocked.speedAssertion.speedAssertionEligible -and
        $pair.pairedPromptWorkload.state -ceq $inputCase.Status -and $pair.pairedCompletionWorkload.state -ceq 'matched-token-count' -and
        $null -eq $pair.pairedMedianLatencyImprovement -and $blocked.providers.subject.runs[0].ttftMs -eq 50.0 -and
        $blocked.providers.subject.medianDecodeTokensPerSecond -eq 50.0) 'input gap blocks real winner while retaining timing and output-rate diagnostics'
}
