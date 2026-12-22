[CmdletBinding()]
param(
    [string]$Source = (Join-Path $PSScriptRoot '../scripts/benchmark-competitive-inference.ps1')
)
$ErrorActionPreference = 'Stop'
# Test the selected producer's exact workload definitions. An older
# comparator may still define them inline.
$workloadSource = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($Source))) 'competitive-inference-workload.ps1'
if (Test-Path -LiteralPath $workloadSource -PathType Leaf) { . $workloadSource }
Set-StrictMode -Version Latest

# Compile only production evidence functions and the bounded summary block. Do not execute the
# benchmark entrypoint, full embedded transport compiler, file/report writes or stack handoff.
$tokens = $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw ('Benchmark source parse failed: ' + $errors[0].Message) }
$names = @('Percentile','Mean','Round3','Get-ObservedVisibleDecodeTps','Get-WinnerBatchTps','Test-WinnerBatches','Test-PositiveFiniteMetric','New-PairingEvidenceIssue','Get-PairedCellEvidenceIssue','Get-ClientBatchOverlapIssue','Test-FrozenPromptDigest','Test-FirstVisiblePrefix','Get-ReferenceVisibleOutput','Get-FrozenPromptDigests','Get-EndpointPairingCode','Normalize-Endpoint','Test-ComparableCellRow','New-ContextPrompt','Get-ContextPromptShape','Get-ReferenceSequenceLength','Assert-CompetitiveWorkloadSchedule','New-CompetitiveInvocationSchedule','Write-CompetitiveEvidenceFile','Get-AdmittedGateMetrics','Get-PairedTailLatency','Get-CompetitiveCellRowIndex')
foreach ($fn in $ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in $names
}, $false)) { . ([scriptblock]::Create($fn.Extent.Text)) }

$text = $ast.Extent.Text
$scheduleChecks = 0
function Check-WorkloadSchedule([int[]]$contexts, [int[]]$parallelism, [string]$rejection) {
    $problem = $null
    try { Assert-CompetitiveWorkloadSchedule $contexts $parallelism 512 }
    catch { $problem = $_.Exception.Message }
    if ($rejection -eq '') {
        if ($null -ne $problem) { throw "Unexpected schedule rejection: $problem" }
    }
    elseif ($null -eq $problem -or -not $problem.Contains($rejection, [StringComparison]::Ordinal)) {
        throw "Expected schedule rejection '$rejection', received '$problem'."
    }
    $script:scheduleChecks++
}

Check-WorkloadSchedule @(8192,32768,65536,131072,180000) @(1,2,4,8) ''
Check-WorkloadSchedule @(1,1048576) @(64,1) ''
Check-WorkloadSchedule @(4096,4096) @(1) 'Duplicate context target'
Check-WorkloadSchedule @(4096,8192) @(1,4,1) 'Duplicate concurrency level'
Check-WorkloadSchedule @(1,2) @(1) 'same exact workload'
Check-WorkloadSchedule @(4096,4097) @(1) 'same exact workload'
Check-WorkloadSchedule @(1048577) @(1) '1048576'
Check-WorkloadSchedule @(0) @(1) '1048576'
Check-WorkloadSchedule @(4096) @(65) 'from 1 through 64'
Check-WorkloadSchedule @(4096) @(0) 'from 1 through 64'
Check-WorkloadSchedule @() @(1) 'Specify 1 to 32'
Check-WorkloadSchedule @(4096) @() 'Specify 1 to 32'
Check-WorkloadSchedule @(1..33) @(1) 'Specify 1 to 32'
if ((New-ContextPrompt 4096 102) -cne (New-ContextPrompt 4097 102) -or
    (New-ContextPrompt 4096 102) -ceq (New-ContextPrompt 8192 102)) {
    throw 'Schedule expectations must agree with the exact emitted prompt body.'
}
$scheduleChecks++

$admission = $text.IndexOf('New-CompetitiveInvocationSchedule $ContextTargets $Concurrency $MaxOutputTokens', [StringComparison]::Ordinal)
$validation = $text.IndexOf('Assert-CompetitiveWorkloadSchedule $contexts $parallelism $outputLimit', [StringComparison]::Ordinal)
$transport = $text.IndexOf('if (-not (''PaRuXCompetitiveHttpBench'' -as [type]))', [StringComparison]::Ordinal)
$createOutput = $text.IndexOf('New-Item -ItemType Directory -Force -Path $OutputDirectory', [StringComparison]::Ordinal)
if ($validation -lt 0 -or $admission -le $validation -or $transport -le $admission -or $createOutput -le $transport) {
    throw 'The benchmark must reject an ambiguous schedule before transport preparation or output.'
}
$scheduleChecks++
Write-Host "PASS: $scheduleChecks bounded exact workload-schedule checks."

$clockStart = $text.IndexOf('// A standard dispatched SSE message', [StringComparison]::Ordinal)
$clockEnd = $text.IndexOf('public static class PaRuXCompetitiveHttpBench', [StringComparison]::Ordinal)
if ($clockStart -lt 0 -or $clockEnd -le $clockStart) { throw 'Visible frame clock not found.' }
# Compile only the inert production clock, with no transport type or benchmark entrypoint.
if (-not ('PaRuXVisibleFrameClock' -as [type])) {
    $clockSource = $text.Substring($clockStart, $clockEnd - $clockStart).Replace('internal sealed class', 'public sealed class')
    Add-Type -TypeDefinition ("using System; using System.Linq; using System.Text; using System.Text.Json;`n" + $clockSource)
}

$clockChecks = 0
$clockFailures = 0
function New-ModelClock([string]$model = 'fixture') {
    $clockType = [PaRuXVisibleFrameClock]
    # Test-only compatibility for differential runs against the pre-binding code.
    if ($null -eq $clockType.GetConstructor([type[]]@([string]))) {
        return [Activator]::CreateInstance($clockType)
    }
    return [Activator]::CreateInstance($clockType, [object[]]@($model))
}
function Check-Clock($case, [string[]]$lines, [long]$first, [long]$last, [bool]$complete) {
    $clock = New-ModelClock
    $tick = 0
    foreach ($line in $lines) { $clock.ObserveLine($line, ++$tick) }
    if ($clock.FirstTicks -ne $first -or $clock.LastTicks -ne $last -or $clock.Complete -ne $complete) {
        throw "$case failed: $($clock.FirstTicks) $($clock.LastTicks) $($clock.Complete)"
    }
    $script:clockChecks++
}

$one = 'data: {"choices":[{"index":0,"delta":{"role":"assistant","content":"one"}}]}'
$two = 'data: {"choices":[{"delta":{"content":"two"}}]}'
Check-Clock 'one line without dispatch' @($one) -1 -1 $false
Check-Clock 'joined multiline dispatch counts once' @('data: {"choices":[', 'data: {"index":0,"delta":{"content":"one"}}]}', '') 3 3 $true
Check-Clock 'two exact visible dispatches' @($one,'','event: message',$two,'') 2 5 $true
Check-Clock 'custom, metadata, usage, annotation and finish do not advance' @(
    $one,'','event: diagnostic',$two,'',
    'data: {"choices":[{"index":0,"delta":{"annotation":{"content":"not visible"}}}]}', '',
    'data: {"choices":[{"index":0,"finish_reason":"stop"}]}', '',
    'data: {"usage":{"content":"not the selected delta","prompt_tokens":40,"completion_tokens":3,"total_tokens":43},"choices":[]}', '') 2 2 $true
Check-Clock 'later complete visible before incomplete EOF tail stays unusable' @($one,'',$two,'',$two) 2 4 $false
Check-Clock 'malformed JSON cannot recertify earlier and later valid frames' @(
    $one,'','data: {"choices":[{"delta":{"content":"fake"}}]} trailing','',$two,'') 2 6 $false
Check-Clock 'two JSON values in one event cannot create a timing observation' @($one,$two,'') -1 -1 $false
Check-Clock 'choice other than zero cannot create a visible time' @('data: {"choices":[{"index":1,"delta":{"content":"wrong"}}]}','') -1 -1 $false
Check-Clock 'aggregate across choices cannot create a visible time' @('data: {"choices":[{"delta":{"content":"one"}},{"delta":{"content":"two"}}]}','') -1 -1 $false
Check-Clock 'duplicated or case-aliased content cannot pick a winner' @(
    'data: {"choices":[{"delta":{"content":"one","Content":"two"}}]}','') -1 -1 $false
Check-Clock 'non-assistant content cannot advance visible time' @(
    'data: {"choices":[{"delta":{"role":"tool","content":"not visible"}}]}','') -1 -1 $false
Check-Clock 'hidden reasoning or mixed hidden and text cannot certify visible usage' @(
    'data: {"choices":[{"delta":{"thinking":"not visible","content":"ambiguous"}}]}','') -1 -1 $false
Check-Clock 'null and empty known output placeholders preserve ordinary content' @(
    'data: {"choices":[{"delta":{"content":null,"reasoning":null}}]}','',
    'data: {"choices":[{"delta":{"content":"one","thinking":"","tool_calls":[]}}]}','') 4 4 $true
Check-Clock 'oversized accumulated dispatch cannot certify timing' @(
    'data: ' + ('x' * 131072), 'data: x', '') -1 -1 $false
if ((-not $text.Contains('visibleFrames.ObserveLine(line, Stopwatch.GetTimestamp() - requestOrigin)') -and
    -not $text.Contains('visibleFrames.ObserveLine(line, watch.ElapsedTicks)')) -or
    -not $text.Contains('result.VisibleTimingComplete = visibleFrames.CanCertifyWinner')) { throw 'Transport is not using the visible dispatch clock.' }
$clockChecks++

function Check-Proof($case, [string[]]$lines, [bool]$qualified) {
    $clock = New-ModelClock
    $tick = 0
    foreach ($line in $lines) {
        if ($line -ceq $one) { $line = $line.Replace('{"choices"', '{"model":"fixture","choices"') }
        $clock.ObserveLine($line, ++$tick)
    }
    if ($clock.CanCertifyWinner -ne $qualified) { throw "$case failed: $($clock.CanCertifyWinner)" }
    if ($qualified -and ($clock.PromptTokens -ne 40 -or $clock.CompletionTokens -ne 3 -or $clock.FinishReason -cne 'stop')) {
        throw "$case did not have the exact expected counts and finish."
    }
    $script:clockChecks++
}
$finish = 'data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}'
$usage = 'data: {"choices":[],"usage":{"prompt_tokens":40,"completion_tokens":3,"total_tokens":43}}'
$head = @($one,'',$two,'')
$terminal = @($finish,'',$usage,'')
Check-Proof 'valid same response with normal finish and usage' ($head + $terminal + @('data: [DONE]','')) $true
Check-Proof 'clean EOF after dispatched finish and usage' ($head + $terminal) $true
$errorPayload = 'data: {"message":"synthetic provider failure"}'
Check-Proof 'a dispatched provider error cannot be repaired by valid subsequent evidence' (
    @('event: error',$errorPayload,'') + $head + $terminal) $false
Check-Proof 'a provider error after otherwise valid usage disqualifies the cell' (
    $head + $terminal + @('event: error',$errorPayload,'')) $false
Check-Proof 'an explicit error remains disqualifying after DONE' (
    $head + $terminal + @('data: [DONE]','','event: error',$errorPayload,'')) $false
Check-Proof 'a data-bearing error at EOF cannot be ignored as diagnostics' (
    $head + $terminal + @('event: error',$errorPayload)) $false
Check-Proof 'a case-aliased named error cannot certify a win' (
    $head + $terminal + @('event: Error',$errorPayload,'')) $false
Check-Proof 'a dispatched empty named error still disqualifies the cell' (
    $head + $terminal + @('event: error','data:','')) $false
Check-Proof 'a label without a data field is not a dispatched error' (
    $head + $terminal + @('event: error','')) $true
Check-Proof 'an unrelated custom diagnostic still cannot change valid evidence' (
    $head + $terminal + @('event: diagnostic',$errorPayload,'')) $true
Check-Clock 'an error payload never advances the visible clock' @(
    $one,'','event: error',$two,'') 2 2 $false
Check-Proof 'canonical counts joined across usage fields' ($head + @($finish,'','data: {"choices":[],"usage":{',
    'data: "prompt_tokens":40,"completion_tokens":3,"total_tokens":43}}','')) $true
Check-Proof 'usage appearing only in a custom event' ($head + @($finish,'','event: diagnostic',$usage,'')) $false
Check-Proof 'finish appearing only in a custom event' ($head + @('event: diagnostic',$finish,'',$usage,'')) $false
Check-Proof 'usage in an undispatched EOF message' ($head + @($finish,'',$usage)) $false
Check-Proof 'finish in an undispatched EOF message' ($head + @($usage,'',$finish)) $false
Check-Proof 'DONE alone cannot invent a normal finish' ($head + @($usage,'','data: [DONE]','')) $false
Check-Proof 'successful same response with alternate provider model midstream' @(
    ($one.Replace('{"choices"', '{"model":"fixture","choices"')),'',
    ($two.Replace('{"choices"', '{"model":"other","choices"')),'',$finish,'',$usage,'') $false
$withId = @($one,$two,$finish,$usage | ForEach-Object { $_.Replace('{"choices"', '{"id":"fixture","choices"') })
$withId[0] = $withId[0].Replace('{"id"', '{"model":"fixture","id"')
Check-Proof 'optional same completion ID' @($withId[0],'',$withId[1],'',$withId[2],'',$withId[3],'') $true
Check-Proof 'usage only tied to a foreign completion ID' @(
    $withId[0],'',$withId[1],'',$withId[2],'',($withId[3].Replace('fixture','foreign')),'') $false
Check-Proof 'bad, aliased or inconsistent counts' ($head + @($finish,'',($usage.Replace('"total_tokens":43','"TOTAL_TOKENS":42')),'')) $false
Check-Proof 'duplicate standard usage cannot overwrite the first report' ($head + $terminal + @($usage,'')) $false
Check-Proof 'visible output after the exact finish invalidates prior counters' ($head + $terminal + @($two,'')) $false
Check-Proof 'nested hidden reasoning tokens are not comparable visible work' ($head + @($finish,'',
    ($usage.Replace('"total_tokens":43','"total_tokens":43,"completion_tokens_details":{"reasoning_tokens":1}')),'')) $false
Check-Proof 'finish and usage can share one exact standard terminal choice' ($head + @(
    'data: {"choices":[{"finish_reason":"stop"}],"usage":{"prompt_tokens":40,"completion_tokens":3,"total_tokens":43}}','')) $true

# Keep the exact same visible frames, interval and reported completion total.
# Only admissibility of recognized non-comparable usage accounting changes.
function Check-VisibleUsage([string]$label, [string]$extra, [bool]$qualified, [string]$location) {
    $clock = New-ModelClock
    $fragment = if ($location -ceq 'details') { ',"completion_tokens_details":{' + $extra + '}' }
        else { ',' + $extra }
    $wireUsage = $usage.Replace('"total_tokens":43', '"total_tokens":43' + $fragment)
    $tick = 0
    foreach ($line in @(
        ($one.Replace('{"choices"', '{"model":"fixture","choices"')),'',$two,'',$finish,'',$wireUsage,'')) {
        $clock.ObserveLine($line, ++$tick)
    }
    try {
        if ($clock.FirstTicks -ne 2 -or $clock.LastTicks -ne 4 -or $clock.CanCertifyWinner -ne $qualified) {
            throw "Unexpected frames or qualification: $($clock.FirstTicks) $($clock.LastTicks) $($clock.CanCertifyWinner)."
        }
        if ($qualified -and ($clock.CompletionTokens -ne 3 -or
            (Get-ObservedVisibleDecodeTps $clock.FirstTicks $clock.LastTicks $tick $clock.CompletionTokens) -ne 1000.0)) {
            throw 'Valid usage changed the completion total or visible decode calculation.'
        }
        $script:clockChecks++
    } catch {
        Write-Host "FAIL ${label}: $_"
        $script:clockFailures++
    }
}
foreach ($location in @('usage', 'details')) {
    foreach ($field in @('reasoning_tokens','audio_tokens','accepted_prediction_tokens','rejected_prediction_tokens')) {
        $canonical = '"' + $field + '":'
        $alias = '"' + $field.ToUpperInvariant() + '":'
        Check-VisibleUsage "$location $field zero" ($canonical + '0') $true $location
        Check-VisibleUsage "$location $field null" ($canonical + 'null') $true $location
        foreach ($invalid in @('1','-1','2147483648','0.0','"0"','false','{}')) {
            Check-VisibleUsage "$location $field invalid $invalid" ($canonical + $invalid) $false $location
        }
        Check-VisibleUsage "$location $field case alias" ($alias + '0') $false $location
        Check-VisibleUsage "$location $field case duplicate" ($canonical + '0,' + $alias + 'null') $false $location
        Check-VisibleUsage "$location $field exact duplicate" ($canonical + '0,' + $canonical + 'null') $false $location
    }
    Check-VisibleUsage "$location unknown extension untouched" '"vendor_extension":{"reasoning_tokens":19}' $true $location
}

function Check-ModelProof($case, [string[]]$lines, [bool]$qualified, [string]$expected = 'fixture') {
    $clock = New-ModelClock $expected
    $tick = 0
    foreach ($line in $lines) { $clock.ObserveLine($line, ++$tick) }
    if ($clock.CanCertifyWinner -ne $qualified) {
        Write-Host "FAIL ${case}: model proof was $($clock.CanCertifyWinner)"
        $script:clockFailures++
    } else {
        $script:clockChecks++
    }
}
# Alternate answer surfaces cannot make an exact streamed delta comparable.
# The diagnostic clock still sees the same two ordinary visible frames.
function Check-AlternateAnswer([string]$label, [string]$fragment, [bool]$qualified, [bool]$atFinish = $false) {
    $clock = New-ModelClock
    $firstFrame = $one.Replace('{"choices"', '{"model":"fixture","choices"')
    $finishFrame = $finish
    if ($atFinish) { $finishFrame = $finishFrame.Replace('"delta":{}', $fragment + ',"delta":{}') }
    else { $firstFrame = $firstFrame.Replace('"index":0', '"index":0,' + $fragment) }
    $tick = 0
    foreach ($line in @($firstFrame,'',$two,'',$finishFrame,'',$usage,'')) {
        $clock.ObserveLine($line, ++$tick)
    }
    if ($clock.CanCertifyWinner -ne $qualified -or $clock.FirstTicks -ne 2 -or $clock.LastTicks -ne 4 -or
        $clock.ModelEvidence -cne 'matched' -or $clock.FinishReason -cne 'stop' -or $clock.CompletionTokens -ne 3) {
        Write-Host "FAIL ${label}: diagnostic timing or comparison eligibility changed"
        $script:clockFailures++
    } else {
        $script:clockChecks++
    }
}
Check-AlternateAnswer 'choice null alternate-answer placeholders' '"message":null,"text":null' $true
Check-AlternateAnswer 'terminal null alternate-answer placeholders' '"message":null,"text":null' $true $true
Check-AlternateAnswer 'unrelated nested extension is not an alternate answer' '"provider_note":{"message":"diagnostic","text":"metadata"}' $true
Check-AlternateAnswer 'choice alternate nonstream assistant message' '"message":{"role":"assistant","content":"another answer"}' $false
Check-AlternateAnswer 'choice alternate legacy completion text' '"text":"another answer"' $false
Check-AlternateAnswer 'choice alternate legacy completion repeats selected delta' '"text":"one"' $false
Check-AlternateAnswer 'choice alternate legacy completion is nonnull empty string' '"text":""' $false
Check-AlternateAnswer 'choice case-aliased null alternate answer' '"Message":null' $false
Check-AlternateAnswer 'choice duplicated null alternate answer' '"text":null,"text":null' $false
Check-AlternateAnswer 'terminal alternate nonstream message' '"message":{"role":"assistant","content":"another answer"}' $false $true
Check-AlternateAnswer 'terminal duplicated case-alias alternate answer' '"message":null,"Message":null' $false $true

$matchFirst = $one.Replace('{"choices"', '{"model":"fixture","choices"')
$foreignFirst = $one.Replace('{"choices"', '{"model":"different","choices"')
$aliasedModel = $one.Replace('{"choices"', '{"Model":"fixture","choices"')
Check-ModelProof 'exact requested model on selected answer' (@($matchFirst,'',$two,'') + $terminal) $true
Check-ModelProof 'requested model on the exact verified usage receipt' ($head + @($finish,'',($usage.Replace('{"choices"', '{"model":"fixture","choices"')),'')) $true
Check-ModelProof 'valid typed timing without a reported model cannot win' ($head + $terminal) $false
Check-ModelProof 'consistently different provider model cannot win' (@($foreignFirst,'',$two,'') + $terminal) $false
Check-ModelProof 'different case is a different model ID' (@($matchFirst,'',$two,'') + $terminal) $false 'Fixture'
Check-ModelProof 'matching model in metadata alone is not a model attestation' (@('data: {"model":"fixture"}','') + $head + $terminal) $false
Check-ModelProof 'matching role-only model packet is not a model attestation' (@('data: {"model":"fixture","choices":[{"delta":{"role":"assistant"}}]}','') + $head + $terminal) $false
Check-ModelProof 'model field alias cannot certify the evidence' (@($aliasedModel,'',$two,'') + $terminal) $false
Check-ModelProof 'incompatible usage model invalidates otherwise exact evidence' (@($matchFirst,'',$two,'',$finish,'',($usage.Replace('{"choices"', '{"model":"different","choices"')),'')) $false


function Check-CacheProof([string]$label, [string]$field, $expected) {
    try {
        $clock = New-ModelClock
        $tick = 0
        foreach ($line in @($matchFirst,'',$two,'',$finish,'',($usage.Replace('"total_tokens":43','"total_tokens":43' + $field)),'')) {
            $clock.ObserveLine($line, ++$tick)
        }
        if (-not $clock.CanCertifyWinner -or $null -eq $clock.PSObject.Properties['CachedPromptTokens'] -or
            $clock.CachedPromptTokens -cne $expected -or $clock.PromptTokens -ne 40) {
            throw 'Unexpected same-usage prompt cache evidence.'
        }
        $script:clockChecks++
    } catch {
        Write-Host "FAIL ${label}: $_"
        $script:clockFailures++
    }
}
Check-CacheProof 'same-report explicit zero cache is known' ',"prompt_tokens_details":{"cached_tokens":0}' 0
Check-CacheProof 'same-report positive subset is known' ',"prompt_tokens_details":{"cached_tokens":40}' 40
Check-CacheProof 'missing prompt cache detail remains unknown' '' $null
Check-CacheProof 'oversized prompt subset remains unknown' ',"prompt_tokens_details":{"cached_tokens":41}' $null
Check-CacheProof 'negative prompt subset remains unknown' ',"prompt_tokens_details":{"cached_tokens":-1}' $null
Check-CacheProof 'string prompt cache detail remains unknown' ',"prompt_tokens_details":{"cached_tokens":"0"}' $null
Check-CacheProof 'aliased prompt cache property remains unknown' ',"prompt_tokens_details":{"Cached_Tokens":0}' $null
Check-CacheProof 'duplicate prompt cache property remains unknown' ',"prompt_tokens_details":{"cached_tokens":0,"cached_tokens":1}' $null
Check-CacheProof 'duplicate prompt cache container remains unknown' ',"prompt_tokens_details":{"cached_tokens":0},"Prompt_Tokens_Details":{"cached_tokens":1}' $null
Check-CacheProof 'ambiguous cache containers still ignore unrelated nested vendor audio' ',"prompt_tokens_details":{"cached_tokens":0},"Prompt_Tokens_Details":{"provider_note":{"audio_tokens":3}}' $null

# Hold model, timings and text identical. Only known input audio work must
# invalidate the same usage receipt for this frozen text-only request.
function Read-TextUsageClock([string]$model, [string]$answer, [string]$audioDetail) {
    $clock = [PaRuXVisibleFrameClock]::new($model, $answer)
    $prefix = 'data: ' + (@{model=$model;choices=@(@{delta=@{content=$answer.Substring(0,1)}})} | ConvertTo-Json -Compress -Depth 8)
    $remainder = 'data: ' + (@{model=$model;choices=@(@{delta=@{content=$answer.Substring(1)}})} | ConvertTo-Json -Compress -Depth 8)
    $observedUsage = 'data: {"choices":[],"usage":{"prompt_tokens":8192,"completion_tokens":100,"total_tokens":8292,"prompt_tokens_details":{"cached_tokens":0' +
        $audioDetail + '}}}'
    $tick = 0
    foreach ($line in @($prefix,'',$remainder,'',$finish,'',$observedUsage,'')) {
        $clock.ObserveLine($line, ++$tick)
    }
    return $clock
}
function Check-TextPromptAudio([string]$detail, [bool]$qualified) {
    $clock = Read-TextUsageClock 'fixture' '1,2' $detail
    if ($clock.CanCertifyWinner -ne $qualified -or -not $clock.ExactVisibleOutput -or
        $clock.ModelEvidence -cne 'matched' -or $clock.FirstTicks -ne 2 -or $clock.LastTicks -ne 4 -or
        ($qualified -and ($clock.CachedPromptTokens -ne 0 -or $clock.PromptTokens -ne 8192 -or
            $clock.CompletionTokens -ne 100 -or $clock.VerifiedFirstVisiblePrefixUtf8Bytes -ne 1)) -or
        (-not $qualified -and $null -ne $clock.VerifiedFirstVisiblePrefixUtf8Bytes)) {
        Write-Host "FAIL prompt audio details '${detail}': visible evidence or qualification disagreed."
        $script:clockFailures++
    } else { $script:clockChecks++ }
}
Check-TextPromptAudio '' $true
Check-TextPromptAudio ',"audio_tokens":0' $true
Check-TextPromptAudio ',"audio_tokens":null' $true
Check-TextPromptAudio ',"provider_note":{"audio_tokens":20}' $true
foreach ($value in @('1','-1','0.0','2147483648','"0"','false','{}','[]')) {
    Check-TextPromptAudio (',"audio_tokens":' + $value) $false
}
Check-TextPromptAudio ',"Audio_Tokens":0' $false
Check-TextPromptAudio ',"audio_tokens":0,"Audio_Tokens":0' $false
Check-TextPromptAudio ',"audio_tokens":0,"audio_tokens":0' $false
# Deliberately close the canonical details object and introduce a second
# top-level spelling. Neither object alone owns this recognized audio field.
Check-TextPromptAudio '},"Prompt_Tokens_Details":{"cached_tokens":0,"audio_tokens":1' $false
Check-TextPromptAudio '},"prompt_tokens_details":{"cached_tokens":0,"Audio_Tokens":1' $false
Check-TextPromptAudio '},"Prompt_Tokens_Details":{"cached_tokens":0,"audio_tokens":0' $false


function Check-FiniteReference([string]$case, [string[]]$fragments, [bool]$qualified) {
    $clockType = [PaRuXVisibleFrameClock]
    $constructor = $clockType.GetConstructor([type[]]@([string], [string]))
    $clock = if ($null -eq $constructor) { New-ModelClock } else {
        $constructor.Invoke(@('fixture', '1,2,3,4'))
    }
    $tick = 0
    foreach ($fragment in $fragments) {
        $line = 'data: ' + (@{model='fixture';choices=@(@{delta=@{content=$fragment}})} | ConvertTo-Json -Compress -Depth 8)
        $clock.ObserveLine($line, ++$tick)
        $clock.ObserveLine('', ++$tick)
    }
    foreach ($line in $terminal) { $clock.ObserveLine($line, ++$tick) }
    if ($clock.CanCertifyWinner -ne $qualified) {
        Write-Host "FAIL ${case}: finite output proof was $($clock.CanCertifyWinner)"
        $script:clockFailures++
    } else { $script:clockChecks++ }
}
Check-FiniteReference 'complete finite reply across distinct frames' @('1,2,', '3,4') $true
Check-FiniteReference 'exact decoded reply split at a comma' @('1', ',2,3', ',4') $true
Check-FiniteReference 'truncated text reporting stop and correct usage' @('1,2,', '3') $false
Check-FiniteReference 'wrong integer order with correct usage' @('1,2,', '4,3') $false
Check-FiniteReference 'extra prose followed by the expected list' @('Here: ', '1,2,3,4') $false
Check-FiniteReference 'exact prefix with trailing extra comma' @('1,2,3', ',4,') $false
Check-FiniteReference 'exact prefix with invisible extra spacing' @('1,2,3', ',4 ') $false

function Check-PrefixWitness([string]$case, [string]$answer, [string[]]$lines, $expected) {
    $clock = [PaRuXVisibleFrameClock]::new('fixture', $answer)
    $tick = 0
    foreach ($line in $lines) { $clock.ObserveLine($line, ++$tick) }
    if ($clock.VerifiedFirstVisiblePrefixUtf8Bytes -cne $expected) {
        Write-Host "FAIL ${case}: bound prefix was $($clock.VerifiedFirstVisiblePrefixUtf8Bytes)"
        $script:clockFailures++
    } else { $script:clockChecks++ }
}

$escaped = 'data: {"model":"fixture","choices":[{"delta":{"content":"\u0031"}}]}'
$rest = 'data: {"choices":[{"delta":{"content":",2"}}]}'
$full = 'data: {"model":"fixture","choices":[{"delta":{"content":"1,2"}}]}'
Check-PrefixWitness 'decoded escape length is the actual first accepted text, never raw syntax' '1,2' (@($escaped,'',$rest,'') + $terminal) 1
Check-PrefixWitness 'first event can include multiple answer characters' '1,2' (
    @('data: {"model":"fixture","choices":[', 'data: {"delta":{"content":"1,"}}]}','',
      'data: {"choices":[{"delta":{"content":"2"}}]}','') + $terminal) 2
Check-PrefixWitness 'UTF-8 byte extent does not confuse UTF-16 code units with bytes' 'é👣x' (
    @('data: {"model":"fixture","choices":[{"delta":{"content":"é👣"}}]}','',
      'data: {"choices":[{"delta":{"content":"x"}}]}','') + $terminal) 6
Check-PrefixWitness 'a role event and a nonstandard output event do not set the boundary' '1,2' (
    @('data: {"model":"fixture","choices":[{"delta":{"role":"assistant"}}]}','','event: progress',$full,'',$escaped,'',$rest,'') + $terminal) 1
Check-PrefixWitness 'one full visible frame has no nonterminal prefix' '1,2' (@($full,'') + $terminal) $null
Check-PrefixWitness 'wrong full answer cannot claim an accepted prefix' '1,3' (@($escaped,'',$rest,'') + $terminal) $null
Check-PrefixWitness 'later error retires previously observed prefix' '1,2' (@($escaped,'',$rest,'') + $terminal + @('event: error','data: synthetic','')) $null
Check-PrefixWitness 'hidden reasoning is not measurable visible prefix evidence' '1,2' (
    @('data: {"model":"fixture","choices":[{"delta":{"content":"1","reasoning_content":"synthetic"}}]}','',$rest,'') + $terminal) $null
Check-PrefixWitness 'tool output is not measurable visible prefix evidence' '1,2' (
    @('data: {"model":"fixture","choices":[{"delta":{"content":"1","tool_calls":[{}]}}]}','',$rest,'') + $terminal) $null
Check-PrefixWitness 'no completed usage means no certified prefix' '1,2' @($escaped,'',$rest,'',$finish,'') $null

$sequencePolicy = Get-Command Get-ReferenceSequenceLength -ErrorAction SilentlyContinue
if ($null -eq $sequencePolicy) {
    $clockFailures += 3
} else {
    foreach ($case in @(@(64,12), @(512,102), @(4096,819))) {
        $count = Get-ReferenceSequenceLength $case[0]
        $prompt = New-ContextPrompt 8192 $count
        if ($count -ne $case[1] -or $prompt -notlike "*stop after $count.*" -or $prompt -like '*until the output limit*') {
            throw 'The benchmark must preserve a finite stop workload with output-cap headroom.'
        }
        $clockChecks++
    }
}

$start = $text.IndexOf('$cells=New-Object', [StringComparison]::Ordinal)
$end = $text.IndexOf('# The per-request rows are the evidence', $start, [StringComparison]::Ordinal)
if ($end -lt 0) { $end = $text.IndexOf('$losses=@(', $start, [StringComparison]::Ordinal) }
if ($start -lt 0 -or $end -le $start) { throw 'Cell summary block not found.' }
$build = [scriptblock]::Create($text.Substring($start, $end - $start) + "`n" + '$cells.ToArray()')

$frozenPromptDigests = Get-FrozenPromptDigests @(8192) 512
$defaultFixtureDigest = $frozenPromptDigests[8192]
function Row($stack, $run, $slot, $parallel, $phase = 'measurement') {
    $better = $stack -eq 'PaRuX'
    $first = if ($better) { 5.0 } else { 6.0 }
    $decode = if ($better) { 15.0 } else { 14.0 }
    $last = $first + 99000.0 / $decode
    $batchRate = if ($better) { 30.0 } else { 28.0 }
    [pscustomobject]@{
        stack = $stack; run = $run; requestIndex = $slot; contextTargetTokens = 8192; concurrency = $parallel; phase = $phase; promptContentSha256 = $defaultFixtureDigest
        model = if ($better) { 'parux-fixture' } else { 'competitor-fixture' }; responseModelEvidence = 'matched'
        success = $true; comparable = $true; promptTokens = 8192; completionTokens = 100
        tokenSource = 'openai-usage'; ttftMs = $first; lastVisibleMs = $last; endToEndMs = $last + 20
        decodeTokensPerSecond = $decode; aggregateBatchTokensPerSecond = $batchRate
        effectivePromptTokensPerSecond = 100; visibleTimingComplete = $true
        winnerComparable = $true; exactVisibleOutput = $true; firstVisiblePrefixUtf8Bytes = 1; winnerFinishReason = 'stop'; winnerTtftMs = $first;
        winnerPromptTokens = 8192; winnerCachedPromptTokens = 0; winnerCompletionTokens = 100; winnerDecodeTps = $decode
        winnerBatchMs = 100000.0 * $parallel / $batchRate; winnerBatchTps = $batchRate
        clientBatchId = ('{0:x8}{1:x8}{2:x8}{3:x8}' -f $run, $parallel, [int]$better, [int]($phase -ceq 'warmup'))
        clientBatchElapsedTicks = 1000L; clientDispatchOffsetTicks = (10L * $slot); clientLastVisibleOffsetTicks = 800L
    }
}
function Cohort([int]$runs = 2, [int]$parallel = 2) {
    foreach ($stack in @('PaRuX','Competitor')) {
        foreach ($round in 1..$runs) {
            foreach ($slot in 1..$parallel) { Row $stack $round $slot $parallel }
        }
    }
}

# Compare the actual indexed block with the full pre-index linear selection,
# not a second hand-written evaluator. Build one interleaved fixture that can
# rank one cell while preserving missing, phase and duplicate-slot diagnoses.
$indexedBuilder = $build
$keyLookup = @'
$key = '{0}/{1}/{2}' -f $stack,$context,$c
            $stackCell = $null
            if (-not $cellRowIndex.TryGetValue($key, [ref]$stackCell)) { $stackCell = @() }
'@.TrimEnd()
if (-not $build.ToString().Contains($keyLookup)) { throw 'Indexed cell lookup not found in the report.' }
$linearBuilder = [scriptblock]::Create($build.ToString().Replace('$cellRowIndex = Get-CompetitiveCellRowIndex $all', '').Replace($keyLookup,
    '$stackCell=@($all|Where-Object{$_.stack -eq $stack -and $_.contextTargetTokens -eq $context -and $_.concurrency -eq $c})'))

function Check-IndexedCellReport {
    $ContextTargets = @(8192, 32768, 65536); $Concurrency = @(2, 1)
    $MaxOutputTokens = 512; $RunsPerCell = 2; $WarmupRuns = 1
    $PaRuXModel = 'parux-fixture'; $CompetitorModel = 'competitor-fixture'
    $frozenPromptDigests = Get-FrozenPromptDigests $ContextTargets $MaxOutputTokens
    $all = [Collections.Generic.List[object]]::new()
    foreach ($stack in @('paRuX', 'Competitor')) {
        foreach ($target in @(65536, 32768, 8192)) {
            foreach ($phase in @('measurement', 'warmup')) {
                $runs = if ($phase -ceq 'warmup') { 1 } else { 2 }
                foreach ($run in 1..$runs) {
                    foreach ($slot in @(2, 1)) {
                        $item = Row $stack $run $slot 2 $phase
                        $item.contextTargetTokens = $target
                        $item.promptContentSha256 = $frozenPromptDigests[$target]
                        if ($target -eq 32768 -and $phase -ceq 'warmup' -and $stack -ieq 'PaRuX' -and $slot -eq 1) {
                            $item.phase = 'unknown-phase'
                        }
                        if ($target -eq 65536 -and $phase -ceq 'measurement' -and $stack -ieq 'PaRuX' -and $slot -eq 1) {
                            $item.requestIndex = 2
                        }
                        $all.Add($item)
                    }
                }
            }
        }
    }
    $candidate = @(& $indexedBuilder)
    $linear = @(& $linearBuilder)
    if ((ConvertTo-Json -InputObject $candidate -Depth 16 -Compress) -cne
        (ConvertTo-Json -InputObject $linear -Depth 16 -Compress) -or $candidate.Count -ne 6 -or
        -not $candidate[0].paRuXWin -or $candidate[1].pairingEvidence.measurement.code -cne 'unexpected_slot_count' -or
        $candidate[2].pairingEvidence.warmup.code -cne 'unexpected_request_phase' -or
        $candidate[4].pairingEvidence.measurement.code -cne 'duplicate_slot') {
        throw 'Indexed materialization changed the ordered cell report or its evidence admission.'
    }
}
Check-IndexedCellReport
$clockChecks++

$failed = $clockFailures; $passed = $clockChecks
function Check($case, $all, $wantWin, $wantInconclusive, $RunsPerCell = 2, $parallel = 2, $wantTie = $false, $MaxOutputTokens = 512, $WarmupRuns = 0, $conditioning = $null,
    $warmupCode = $null, $measurementCode = $null, $measurementSlot = $null, $measurementStack = $null) {
    $ContextTargets = @(8192); $Concurrency = @($parallel)
    $PaRuXModel = 'parux-fixture'; $CompetitorModel = 'competitor-fixture'
    $frozenPromptDigests = Get-FrozenPromptDigests $ContextTargets $MaxOutputTokens
    if ($MaxOutputTokens -ne 512) {
        foreach ($row in $all) {
            if ($row.promptContentSha256 -ceq $defaultFixtureDigest) { $row.promptContentSha256 = $frozenPromptDigests[8192] }
        }
    }
    try {
        $summary = @(& $build)
        $actualTie = $summary.Count -eq 1 -and $null -ne $summary[0].PSObject.Properties['tied'] -and $summary[0].tied
        if ($summary.Count -ne 1 -or $summary[0].paRuXWin -ne $wantWin -or
            $summary[0].inconclusive -ne $wantInconclusive -or $actualTie -ne $wantTie -or
            ($null -ne $conditioning -and ($null -eq $summary[0].PSObject.Properties['conditioning'] -or
                $summary[0].conditioning -cne $conditioning)) -or
            ($null -ne $warmupCode -and $summary[0].pairingEvidence.warmup.code -cne $warmupCode) -or
            ($null -ne $measurementCode -and $summary[0].pairingEvidence.measurement.code -cne $measurementCode) -or
            ($null -ne $measurementSlot -and
                ('{0}/{1}' -f $summary[0].pairingEvidence.measurement.round, $summary[0].pairingEvidence.measurement.requestIndex) -cne $measurementSlot) -or
            ($null -ne $measurementStack -and $summary[0].pairingEvidence.measurement.stack -cne $measurementStack)) {
            throw "Unexpected summary: $($summary | ConvertTo-Json -Compress -Depth 4)"
        }
        Write-Host "PASS $case"
        $script:passed++
    }
    catch {
        Write-Host "FAIL ${case}: $_"
        $script:failed++
    }
}

# Apply the actual clock's certificate boundary to one slot of a
# matched cohort. All other scalar totals/cache/scheduling evidence is the same.
$canonicalAnswer = Get-ReferenceVisibleOutput (Get-ReferenceSequenceLength 512)
foreach ($audio in @(',"audio_tokens":0', ',"audio_tokens":1')) {
    $rows = @(Cohort)
    $sample = $rows[5]
    $clock = Read-TextUsageClock $sample.model $canonicalAnswer $audio
    $sample.winnerComparable = $clock.CanCertifyWinner -and $null -ne $clock.CachedPromptTokens
    $sample.firstVisiblePrefixUtf8Bytes = $clock.VerifiedFirstVisiblePrefixUtf8Bytes
    $sample.exactVisibleOutput = $clock.ExactVisibleOutput
    $sample.responseModelEvidence = $clock.ModelEvidence
    if ($audio -ceq ',"audio_tokens":0') {
        Check 'ordinary zero prompt audio still permits the completely paired cell' $rows $true $false -measurementCode 'matched'
    } else {
        Check 'matching totals cannot certify a text-only cell with explicit prompt audio' $rows $false $true `
            -measurementCode 'first_visible_prefix_unverified' -measurementStack 'Competitor' -measurementSlot '1/2'
    }
}

foreach ($scenario in @('legacy-missing','uppercase','foreign-stack','equal-but-wrong','wrong-context')) {
    $rows = @(Cohort)
    switch ($scenario) {
        'legacy-missing' { $rows[5].PSObject.Properties.Remove('promptContentSha256') }
        'uppercase' { $rows[5].promptContentSha256 = $defaultFixtureDigest.ToUpperInvariant() }
        'foreign-stack' { $rows[5].promptContentSha256 = ('f' * 64) }
        'equal-but-wrong' { foreach ($row in $rows) { $row.promptContentSha256 = ('f' * 64) } }
        'wrong-context' { $otherFixture = Get-FrozenPromptDigests @(16384) 512; $rows[5].promptContentSha256 = $otherFixture[16384] }
    }
    $firstStack = if ($scenario -ceq 'equal-but-wrong') { 'PaRuX' } else { 'Competitor' }
    $observedSlot = if ($scenario -ceq 'equal-but-wrong') { '1/1' } else { '1/2' }
    Check "frozen prompt mismatch ($scenario)" $rows $false $true -measurementCode 'fixture_prompt_unverified' -measurementStack $firstStack -measurementSlot $observedSlot
}
$rows = @(Cohort) + @((Row 'PaRuX' 1 1 2 'warmup'), (Row 'PaRuX' 1 2 2 'warmup'),
    (Row 'Competitor' 1 1 2 'warmup'), (Row 'Competitor' 1 2 2 'warmup'))
$rows[-1].promptContentSha256 = 'f' * 64
Check 'unknown warmup prompt with matching measurements cannot certify a win' $rows $false $true -WarmupRuns 1 -warmupCode 'fixture_prompt_unverified' -measurementCode 'matched'

function Equal-MetricCohort {
    $rows = @(Cohort)
    for ($i = 0; $i -lt 4; $i++) {
        foreach ($key in @('winnerTtftMs','lastVisibleMs','endToEndMs','winnerDecodeTps','winnerBatchMs','winnerBatchTps')) {
            $rows[$i].$key = $rows[$i + 4].$key
        }
    }
    return $rows
}
$rows = @(Equal-MetricCohort)
Check 'full metric equality is a conclusive tie, not a win' $rows $false $false -wantTie $true
$rows = @(Equal-MetricCohort)
foreach ($row in $rows[0..3]) { $row.winnerTtftMs -= 0.25; $row.lastVisibleMs -= 0.25 }
Check 'a strict TTFT gain with the two other metrics equal is a win' $rows $true $false
foreach ($row in $rows[0..3]) { $row.winnerBatchMs *= 2; $row.winnerBatchTps /= 2 }
Check 'a strict TTFT gain cannot compensate for a batch throughput regression' $rows $false $false
$rows = @(Equal-MetricCohort)
foreach ($row in $rows[0..3]) { $row.winnerTtftMs -= 1.0 / 4096; $row.lastVisibleMs -= 1.0 / 4096 }
Check 'a real sub-millisecond TTFT improvement is not a rounded display tie' $rows $true $false

$rows = @(Equal-MetricCohort)
foreach ($row in $rows[0..3]) {
    $row.winnerTtftMs -= 0.25
    $row.lastVisibleMs = $row.winnerTtftMs + 99000.0 / 13.9998
    $row.endToEndMs = $row.lastVisibleMs + 20
}
Check 'a decode regression below display precision still blocks a TTFT win' $rows $false $false

$rows = @(Equal-MetricCohort)
foreach ($row in $rows[0..3]) {
    $row.winnerTtftMs -= 0.25
    $row.lastVisibleMs -= 0.25
    $row.winnerBatchMs = 200000.0 / 27.9998
}
Check 'a batch regression below display precision still blocks a TTFT win' $rows $false $false

$rows = @(Equal-MetricCohort)
$rows[0].responseModelEvidence = 'missing'
Check 'identical numeric values without full model evidence are inconclusive, not tied' $rows $false $true

Check 'complete matched evidence; PaRuX dominates' @(Cohort) $true $false -warmupCode 'not_requested' -measurementCode 'matched'

$rows = @(Cohort)
$rows[1].clientDispatchOffsetTicks = 801L
$rows[1].clientLastVisibleOffsetTicks = 990L
Check 'nominal same-round slots dispatched after all earlier visible output cannot win' $rows $false $true -measurementCode 'no_shared_client_visible_interval' -measurementStack 'PaRuX'
$rows[1].clientDispatchOffsetTicks = 800L
Check 'touching client clocks have no positive common window' $rows $false $true -measurementCode 'no_shared_client_visible_interval'
$rows[1].clientDispatchOffsetTicks = 799L
Check 'strictly positive all-slot client window is eligible' $rows $true $false -measurementCode 'matched'

$rows = @(Cohort -parallel 4)
$rows[0].clientLastVisibleOffsetTicks = 39L
Check 'some early/late slots overlap but no all-four window' $rows $false $true -parallel 4 -measurementCode 'no_shared_client_visible_interval'

$rows = @(Cohort)
$rows[1].clientBatchId = $rows[2].clientBatchId
Check 'a slot borrowed from another clock cannot complete a batch' $rows $false $true -measurementCode 'client_batch_overlap_unverified' -measurementStack 'PaRuX'
$rows[1].clientBatchId = $rows[0].clientBatchId
$rows[4].clientBatchId = $rows[0].clientBatchId
$rows[5].clientBatchId = $rows[0].clientBatchId
Check 'the same observed clock cannot attest two different stacks' $rows $false $true -measurementCode 'client_batch_overlap_unverified' -measurementStack 'Competitor'

$rows = @(Cohort)
$rows[1].clientBatchElapsedTicks = 1001L
Check 'conflicting batch clock extent is unverified' $rows $false $true -measurementCode 'client_batch_overlap_unverified'
$rows[1].clientBatchElapsedTicks = 1000L
$rows[1].clientLastVisibleOffsetTicks = 1001L
Check 'a visible timestamp outside its clock extent cannot qualify' $rows $false $true -measurementCode 'client_batch_overlap_unverified'
$rows[1].clientLastVisibleOffsetTicks = '800'
Check 'numeric strings do not certify a monotonic offset' $rows $false $true -measurementCode 'client_batch_overlap_unverified'
$rows[1].clientLastVisibleOffsetTicks = $null
Check 'unverified visible endpoint is not filled by reported EOF' $rows $false $true -measurementCode 'client_batch_overlap_unverified'
foreach ($row in $rows) {
    $row.PSObject.Properties.Remove('clientBatchId')
    $row.PSObject.Properties.Remove('clientBatchElapsedTicks')
    $row.PSObject.Properties.Remove('clientDispatchOffsetTicks')
    $row.PSObject.Properties.Remove('clientLastVisibleOffsetTicks')
}
Check 'old multicall evidence remains diagnostic instead of a v17 win' $rows $false $true -measurementCode 'client_batch_overlap_unverified'
$rows = @(Cohort -parallel 1)
foreach ($row in $rows) {
    $row.PSObject.Properties.Remove('clientBatchId')
    $row.winnerBatchMs *= 3
    $row.winnerBatchTps = Round3 (Get-WinnerBatchTps $row.winnerCompletionTokens $row.winnerBatchMs)
}
Check 'ordinary single-call cells do not require concurrent witness' $rows $true $false -parallel 1

$rows = @(Cohort) + @(foreach($stack in @('PaRuX','Competitor')) { foreach($slot in 1..2) { Row $stack 1 $slot 2 'warmup' } })
$rows[-1].clientDispatchOffsetTicks = 820L
$rows[-1].clientLastVisibleOffsetTicks = 960L
Check 'sequential warmup cannot qualify an otherwise valid measurement' $rows $false $true -WarmupRuns 1 -warmupCode 'no_shared_client_visible_interval' -measurementCode 'matched'

$cacheRows = @(Cohort); foreach($row in $cacheRows) { $row.winnerCachedPromptTokens = 4096 }
Check 'positive cache work matches for every measured slot' $cacheRows $true $false
$cacheRows[5].winnerCachedPromptTokens = 0
Check 'equal total tokens with different cached work is inconclusive' $cacheRows $false $true -measurementCode 'cached_prompt_tokens_differ' -measurementSlot '1/2'
$cacheRows[5].winnerCachedPromptTokens = $null
Check 'no reported cache proof is not known zero' $cacheRows $false $true -measurementCode 'request_not_comparable' -measurementSlot '1/2' -measurementStack 'Competitor'
$cacheRows[5].winnerCachedPromptTokens = '4096'
Check 'a string cache count does not certify matched work' $cacheRows $false $true
$cacheRows[5].winnerCachedPromptTokens = 8193
Check 'cache amount above exact prompt count cannot certify matched work' $cacheRows $false $true
$cacheRows[5].winnerCachedPromptTokens = -1
Check 'negative cache amount cannot certify matched work' $cacheRows $false $true


$warm = @(foreach($stack in @('PaRuX','Competitor')) { foreach($slot in 1..2) { Row $stack 1 $slot 2 'warmup' } })
Check 'requested warmup slots cannot be silently omitted' @(Cohort) $false $true -WarmupRuns 1 -warmupCode 'unexpected_slot_count' -measurementCode 'matched'
Check 'matched warmup and measurement cohorts remain separate' (@(Cohort) + $warm) $true $false -WarmupRuns 1 -conditioning 'requested_warmup_verified' -warmupCode 'matched' -measurementCode 'matched'
Check 'zero requested warmups is unconditioned, not cold' @(Cohort) $true $false -conditioning 'unconditioned'
Check 'unexpected warmup with zero configured remains inconclusive' (@(Cohort) + $warm) $false $true -conditioning 'inconclusive' -warmupCode 'unrequested_warmup' -measurementCode 'matched'
Check 'one requested warmup slot missing remains inconclusive' (@(Cohort) + $warm[0..2]) $false $true -WarmupRuns 1 -conditioning 'inconclusive'
$warm[3].exactVisibleOutput = $false
Check 'warmup wrong output cannot condition the measured cohort' (@(Cohort) + $warm) $false $true -WarmupRuns 1 -conditioning 'inconclusive'
$warm[3].exactVisibleOutput = $true
$warm[3].winnerPromptTokens++
Check 'warmup mismatch cannot certify an otherwise matched measurement' (@(Cohort) + $warm) $false $true -WarmupRuns 1 -conditioning 'inconclusive' -warmupCode 'prompt_tokens_differ' -measurementCode 'matched'
$warm[3].winnerPromptTokens--
foreach($fixture in $warm) {
    # Warmup latency heavily favors the competitor but must not affect the measured win.
    if ($fixture.stack -eq 'PaRuX') {
        $fixture.winnerTtftMs += 50; $fixture.lastVisibleMs += 50
        $fixture.endToEndMs += 50; $fixture.winnerBatchMs += 50
        $fixture.winnerBatchTps = [Math]::Round(200000.0 / $fixture.winnerBatchMs, 3)
    }
}
Check 'warmup latency never affects measured winner metrics' (@(Cohort) + $warm) $true $false -WarmupRuns 1 -conditioning 'requested_warmup_verified'
$unknown = @(Cohort); $unknown[0].phase = 'old-cache'
Check 'unknown phase cannot certify a measured winner' $unknown $false $true -conditioning 'inconclusive' -warmupCode 'unexpected_request_phase' -measurementCode 'unexpected_slot_count'

function Check-PairedTails([string]$case, $all, [int]$WarmupRuns, [bool]$admitted) {
    $ContextTargets = @(8192); $Concurrency = @(2); $RunsPerCell = 2; $MaxOutputTokens = 512
    $PaRuXModel = 'parux-fixture'; $CompetitorModel = 'competitor-fixture'
    try {
        $summary = @(& $build)
        if ($summary.Count -ne 1 -or $null -eq $summary[0].PSObject.Properties['pairedTailLatency']) {
            throw 'The benchmark did not emit the paired tail field.'
        }
        $tails = $summary[0].pairedTailLatency
        if ($admitted) {
            # Three identical observations and one high slot. Interpolate only
            # those four measured observations; slower warmup is separate.
            if ($null -eq $tails -or -not $summary[0].paRuXWin -or $tails.parux.sampleCount -ne 4 -or
                $tails.competitor.sampleCount -ne 4 -or $tails.parux.p95VisibleTtftMs -ne 13.5 -or
                $tails.parux.p99VisibleTtftMs -ne 14.7 -or $tails.parux.p95EndToEndMs -ne 6633.5 -or
                $tails.parux.p99EndToEndMs -ne 6634.7 -or $tails.competitor.p95VisibleTtftMs -ne 6.0 -or
                $tails.competitor.p99EndToEndMs -ne 7097.429) {
                throw 'Paired tails did not use all and only the paired measurements.'
            }
        } elseif ($null -ne $tails -or -not $summary[0].inconclusive) {
            throw 'Diagnostic subsets cannot emit a paired tail comparison.'
        }
        Write-Host "PASS $case"
        $script:passed++
    } catch {
        Write-Host "FAIL ${case}: $_"
        $script:failed++
    }
}

$tailRows = @(Cohort)
$tailRows[3].winnerTtftMs += 10; $tailRows[3].lastVisibleMs += 10; $tailRows[3].endToEndMs += 10
Check-PairedTails 'paired tails show the complete measured latency and exclude warmup without changing the winner' ($tailRows + $warm) 1 $true
Check-PairedTails 'invalid warmup with otherwise valid measurements cannot emit paired tails' ($tailRows + $warm[0..2]) 1 $false
$tailRows[5].winnerPromptTokens++
Check-PairedTails 'a mismatched measured slot leaves the paired tails unconfirmed' ($tailRows + $warm) 1 $false

Check 'exact cap with a natural stop remains eligible' @(Cohort) $true $false -MaxOutputTokens 100
Check 'equal over-budget completion usage cannot earn a win' @(Cohort) $false $true -MaxOutputTokens 99
$rows = @(Cohort); $rows[5].exactVisibleOutput = $false
Check 'wrong reference answer cannot win with matching reported token counts' $rows $false $true
$rows = @(Cohort); $rows[5].exactVisibleOutput = 'true'
Check 'a regular true string is not a typed visible output proof' $rows $false $true
$rows = @(Cohort); [Array]::Reverse($rows)
Check 'slot presentation order does not matter' $rows $true $false
$rows = @(Cohort); foreach ($r in $rows) { if ($r.stack -eq 'PaRuX') { $r.winnerTtftMs += 2; $r.lastVisibleMs += 2; $r.endToEndMs += 2 } }
Check 'complete matched evidence; real loss is conclusive' $rows $false $false
$rows = @(Cohort); $rows[5].winnerPromptTokens++
Check 'unequal prompt workload' $rows $false $true -measurementCode 'prompt_tokens_differ' -measurementSlot '1/2'

$rows = @(Cohort); $rows[5].firstVisiblePrefixUtf8Bytes = 11
Check 'unequal first accepted prefix blocks a favorable timing comparison with identical output and usage' $rows $false $true -measurementCode 'first_visible_prefix_bytes_differ' -measurementSlot '1/2'
$rows = @(Cohort); $rows[1].firstVisiblePrefixUtf8Bytes = $rows[5].firstVisiblePrefixUtf8Bytes = 11
Check 'different prefix sizes across slots are allowed when exact paired prefixes match' $rows $true $false
foreach ($badPrefix in @($null, '1', 1L, 0, -1, 2000, (Get-ReferenceVisibleOutput 102).Length)) {
    $rows = @(Cohort); $rows[5].firstVisiblePrefixUtf8Bytes = $badPrefix
    Check "missing or invalid first visible prefix remains diagnostic: $badPrefix" $rows $false $true -measurementCode 'first_visible_prefix_unverified' -measurementStack 'Competitor' -measurementSlot '1/2'
}
$rows = @(Cohort); $rows[5].PSObject.Properties.Remove('firstVisiblePrefixUtf8Bytes')
Check 'legacy evidence without a prefix cannot earn a win and remains diagnostic' $rows $false $true -measurementCode 'first_visible_prefix_unverified' -measurementStack 'Competitor'
$prefixWarm = @(foreach ($stack in @('PaRuX','Competitor')) { foreach ($slot in 1..2) { Row $stack 1 $slot 2 'warmup' } })
$prefixWarm[3].firstVisiblePrefixUtf8Bytes = 9
Check 'unequal first visible boundary in warmup does not condition matched measurements' (@(Cohort) + $prefixWarm) $false $true -WarmupRuns 1 -conditioning 'inconclusive' -warmupCode 'first_visible_prefix_bytes_differ' -measurementCode 'matched'
$rows = @(Cohort); $rows[5].winnerCompletionTokens++
$rows[5].winnerDecodeTps = Round3 (Get-ObservedVisibleDecodeTps $rows[5].winnerTtftMs $rows[5].lastVisibleMs $rows[5].endToEndMs $rows[5].winnerCompletionTokens)
$rows[4].winnerBatchTps = $rows[5].winnerBatchTps = Round3 (Get-WinnerBatchTps 201 $rows[5].winnerBatchMs)
Check 'different completion counts cannot compare even when each own rate is valid' $rows $false $true -measurementCode 'completion_tokens_differ' -measurementSlot '1/2'
$rows = @(Cohort); $rows[5].winnerCompletionTokens++
Check 'unequal completion workload' $rows $false $true
$rows = @(Cohort); $rows[5].winnerCompletionTokens++; $rows[4].winnerCompletionTokens--
Check 'equal batch token totals conceal unequal individual slots' $rows $false $true
$rows = @(Cohort); $rows[5].requestIndex = 1
Check 'duplicate competitor slot' $rows $false $true -measurementCode 'unmatched_or_duplicate_slot' -measurementSlot '1/1' -measurementStack 'Competitor'
$rows = @(Cohort); $rows[1].requestIndex = 1
Check 'duplicate PaRuX slot' $rows $false $true -measurementCode 'duplicate_slot' -measurementSlot '1/1' -measurementStack 'PaRuX'
$rows = @(Cohort); $rows[1].run = 3
Check 'unexpected round' $rows $false $true
$rows = @(Cohort); $rows[1].requestIndex = 3
Check 'unexpected request slot' $rows $false $true
$rows = @(Cohort)
Check 'missing competitor slot is not 100 percent evidence' $rows[0..6] $false $true -measurementCode 'unexpected_slot_count' -measurementStack 'Competitor'
Check 'extra competitor slot' ($rows + $rows[-1]) $false $true
$rows = @(Cohort -runs 20 -parallel 5); $rows[10].winnerComparable = $false
Check '99 percent qualifying evidence omits a scheduled request' $rows $false $true 20 5
$rows = @(Cohort); $rows[5].winnerBatchTps = $null
Check 'batch rate absent' $rows $false $true
$rows = @(Cohort); $rows[5].winnerBatchTps = 27.1
Check 'inconsistent batch-level observation within one round' $rows $false $true
$rows = @(Cohort); $rows[5].winnerTtftMs = $null
Check 'TTFT absent' $rows $false $true
$rows = @(Cohort); $rows[5].winnerDecodeTps = 0
Check 'zero decode rate' $rows $false $true
$rows = @(Cohort); $rows[5].winnerTtftMs = [double]::PositiveInfinity
Check 'nonfinite TTFT' $rows $false $true
$rows = @(Cohort); $rows[5].winnerDecodeTps = [double]::NaN
Check 'NaN decode' $rows $false $true
$rows = @(Cohort); $rows[5].tokenSource = 'unavailable'; $rows[5].comparable = $false
$rows[5].promptTokens = 10; $rows[5].completionTokens = 999; $rows[5].aggregateBatchTokensPerSecond = 900
Check 'legacy diagnostics do not affect a real standard-dispatched proof' $rows $true $false
$rows = @(Cohort); $rows[1].winnerPromptTokens = $rows[5].winnerPromptTokens = 0
Check 'equally missing prompt work is not a matched measurement' $rows $false $true
$rows = @(Cohort); $rows[1].winnerCompletionTokens = $rows[5].winnerCompletionTokens = 1
Check 'one token permits no after-first-token decode' $rows $false $true
$rows = @(Cohort); $rows[1].winnerCompletionTokens = $rows[5].winnerCompletionTokens = 101
foreach ($i in 1,5) { $rows[$i].winnerDecodeTps = [Math]::Round(100000.0 / ($rows[$i].lastVisibleMs - $rows[$i].winnerTtftMs), 3) }
foreach ($i in 0,1,4,5) { $rows[$i].winnerBatchTps = [Math]::Round(201000.0 / $rows[$i].winnerBatchMs, 3) }
Check 'different workloads between rounds allowed when respective slots match' $rows $true $false

$rows = @(Cohort); $rows[5].responseModelEvidence = 'missing'
Check 'typed timing without an exact response model cannot certify a mandatory cell' $rows $false $true
$rows = @(Cohort); $rows[5].model = 'parux-fixture'
Check 'a response from a different configured slot model cannot certify the cell' $rows $false $true
$rows = @(Cohort); $rows[5].winnerComparable = $false
Check 'ambiguous dispatch cannot qualify despite finite timing diagnostics' $rows $false $true
$rows = @(Cohort); $rows[5].lastVisibleMs = $rows[5].winnerTtftMs
Check 'a buffered reply and later EOF cannot produce a visible decode interval' $rows $false $true
$rows = @(Cohort); $rows[5].lastVisibleMs = $null
Check 'missing last visible frame remains inconclusive' $rows $false $true
$rows = @(Cohort); $rows[5].lastVisibleMs = [double]::NaN
Check 'nonfinite last visible timing remains inconclusive' $rows $false $true
$rows = @(Cohort); $rows[5].lastVisibleMs = $rows[5].endToEndMs + 1
Check 'last visible frame after EOF is not credible' $rows $false $true
$rows = @(Cohort); $rows[5].winnerDecodeTps = 99
Check 'claimed rate must match the measured visible interval' $rows $false $true
$rows = @(Cohort); $rows[5].endToEndMs += 10
Check 'a late usage trailer does not change the visible decode proxy' $rows $true $false

$rows = @(Cohort); $rows[5].winnerFinishReason = $null
Check 'legacy finish and counts cannot rescue missing typed finish' $rows $false $true
$rows = @(Cohort); $rows[4].winnerBatchTps = $rows[5].winnerBatchTps = 77
Check 'same reported batch rate must equal own exact token sum divided by elapsed time' $rows $false $true -measurementCode 'inconsistent_batch' -measurementStack 'Competitor'
$rows = @(Cohort); $rows[5].winnerBatchMs += 1
Check 'two requests in one batch must reference the same elapsed time' $rows $false $true
$rows = @(Cohort); $rows[5].endToEndMs = $rows[5].winnerBatchMs + 1
Check 'a request cannot finish after its own batch' $rows $false $true
$rows = @(Cohort)
$rows[5].winnerPromptTokens++
$rows[5] | Add-Member -NotePropertyName error -NotePropertyValue 'private-raw-diagnostic-fixture'
$fixed = Get-PairedCellEvidenceIssue $rows[0..3] $rows[4..7] 2 2 'parux-fixture' 'competitor-fixture' 512 $defaultFixtureDigest
$fixedWire = $fixed | ConvertTo-Json -Compress
if ($fixedWire -cne '{"code":"prompt_tokens_differ","round":1,"requestIndex":2}') {
    throw 'The phase reason must disclose only fixed classification and scheduled coordinates.'
}
$passed++

# Exercise actual row/batch projection only, never RunMany or the benchmark entrypoint.
$rowStart = $text.IndexOf('                # Keep the independent whole-request batch diagnostic', [StringComparison]::Ordinal)
$rowEnd = $text.IndexOf("            }`n        }`n    }`n    # `$rows.ToArray()", $rowStart, [StringComparison]::Ordinal)
if ($rowStart -lt 0 -or $rowEnd -le $rowStart) { throw 'Actual batch-row projection not found.' }
$project = [scriptblock]::Create($text.Substring($rowStart, $rowEnd - $rowStart))
function Project-Batch([bool]$secondProof, [int]$MaxOutputTokens = 512, $secondCached = 0) {
    $rows = [System.Collections.Generic.List[object]]::new()
    $name = 'PaRuX'; $endpoint = 'redacted fixture'; $model = 'fixture'; $context = 40; $c = 2; $run = 1; $prompt = 'fixture'
    $phase = 'measurement'
    $batchWatch = [pscustomobject]@{ Elapsed = [TimeSpan]::FromSeconds(10) }
    $results = @(for ($sample=0; $sample -lt 2; $sample++) {
        $proof = $sample -eq 0 -or $secondProof
        [pscustomobject]@{
            Success=$true; Comparable=$true; Error=''; InconclusiveReason=''; FinishReason='stop'
            PromptContentSha256=$defaultFixtureDigest
            ClientBatchId=('a' * 32); ClientBatchElapsedTicks=1000L; ClientDispatchOffsetTicks=(10L * $sample)
            ClientLastVisibleOffsetTicks=if ($proof) { 800L } else { $null }
            ReasoningObserved=$false; ReasoningTokens=0; OutputCharacters=10; TtftMs=400
            LastVisibleMs=3000; EndToEndMs=4000; WinnerFirstVisibleMs=1000
            VisibleTimingComplete=$proof; ExactVisibleOutput=$proof; VerifiedFirstVisiblePrefixUtf8Bytes=if ($proof) { 1 } else { $null }
            ResponseModelEvidence=if ($proof) { 'matched' } else { 'missing' }
            WinnerFinishReason='stop'; WinnerPromptTokens=40; WinnerCachedPromptTokens=if ($sample -eq 0) { 0 } else { $secondCached }; WinnerCompletionTokens=3
            PromptTokens=45; CompletionTokens=50; TokenSource='openai-usage'
        }
    })
    & $project
    return $rows.ToArray()
}
$proofRows = @(Project-Batch $true)
if ($proofRows.Count -ne 2 -or -not $proofRows[0].winnerComparable -or -not $proofRows[1].winnerComparable -or
    $proofRows[0].winnerBatchTps -ne 0.6 -or $proofRows[0].aggregateBatchTokensPerSecond -ne 10 -or
    $proofRows[0].winnerDecodeTps -ne 1 -or $proofRows[0].winnerPromptTokens -ne 40 -or
    $proofRows[0].promptContentSha256 -cne $defaultFixtureDigest -or $proofRows[0].firstVisiblePrefixUtf8Bytes -ne 1) {
    throw 'The actual row/batch projection must use the exact stream counts for winner rates only.'
}
if ($text.Contains('clientBatchId=$r.ClientBatchId') -and ($proofRows[1].clientBatchId -cne ('a' * 32) -or
    $proofRows[1].clientBatchElapsedTicks -cne 1000L -or $proofRows[1].clientDispatchOffsetTicks -cne 10L -or
    $proofRows[1].clientLastVisibleOffsetTicks -cne 800L)) {
    throw 'The actual row/batch projection did not retain the exact client clock bounds.'
}
$missingProofRows = @(Project-Batch $false)
if ($missingProofRows.Count -ne 2 -or $missingProofRows[0].winnerComparable -or $missingProofRows[1].winnerComparable -or
    $null -ne $missingProofRows[0].winnerBatchTps -or $null -ne $missingProofRows[1].firstVisiblePrefixUtf8Bytes -or
    $missingProofRows[0].aggregateBatchTokensPerSecond -ne 10) {
    throw 'One missing standard request proof must withhold the whole winner batch and preserve the legacy batch.'
}
$capRows = @(Project-Batch $true 3)
if ($capRows.Count -ne 2 -or -not $capRows[0].winnerComparable -or -not $capRows[1].winnerComparable) {
    throw 'Usage exactly at the output limit must still qualify with a natural stop.'
}
$oversizedRows = @(Project-Batch $true 2)
if ($oversizedRows.Count -ne 2 -or @($oversizedRows | Where-Object {
    $_.winnerComparable -or $null -ne $_.winnerBatchTps -or $null -ne $_.winnerDecodeTps -or
    $_.winnerCompletionTokens -ne 3 -or $_.aggregateBatchTokensPerSecond -ne 10 -or
    $_.inconclusiveReason -ne 'reported completion usage exceeded the requested output token limit'
}).Count -ne 0) {
    throw 'Out-of-budget usage must retain raw diagnostics and withhold all winner metrics.'
}
$passed += 4
try {
    $uncertainCacheRows = @(Project-Batch $true 512 $null)
    if (-not $text.Contains('result.WinnerCachedPromptTokens = visibleFrames.CachedPromptTokens') -or
        $uncertainCacheRows.Count -ne 2 -or $uncertainCacheRows[1].winnerComparable -or
        $uncertainCacheRows[0].winnerCachedPromptTokens -ne 0 -or
        $null -ne $uncertainCacheRows[1].winnerCachedPromptTokens -or
        $uncertainCacheRows[1].aggregateBatchTokensPerSecond -ne 10) {
        throw 'The row projection must keep cache provenance separate from unqualified timing diagnostics.'
    }
    $passed++
} catch {
    Write-Host "FAIL cache provenance in actual row projection: $_"
    $failed++
}

$fast = Get-ObservedVisibleDecodeTps 10.0 10.5 500.0 3
if ($fast -ne 4000) { throw 'Sub-millisecond visible intervals must not be floored to synthetic 1 ms.' }
$late = Get-ObservedVisibleDecodeTps 10.0 10.5 900.0 3
if ($late -ne $fast) { throw 'A later end/usage trailer must not change the visible rate.' }
if ($null -ne (Get-ObservedVisibleDecodeTps 10.0 10.0 900.0 3)) {
    throw 'One visible timestamp and much later EOF must not synthesize a decode rate.'
}
$passed += 3

# Run only the production orchestration block, with local recorder functions
# in place of matrix execution and the operator's manual pause.
$dispatchStart = $text.IndexOf('Write-Host ("Stack order:', [StringComparison]::Ordinal)
$dispatchEnd = $text.IndexOf('# Reserve output names without replacement.', [StringComparison]::Ordinal)
if ($dispatchStart -lt 0 -or $dispatchEnd -le $dispatchStart) { throw 'Counterbalanced stack scheduling is missing.' }
$dispatch = [scriptblock]::Create($text.Substring($dispatchStart, $dispatchEnd - $dispatchStart))
function Check-StackDispatch([bool]$CompetitorFirst, [bool]$PauseBetweenStacks) {
    $expected = if ($CompetitorFirst) { @('Competitor', 'PaRuX') } else { @('PaRuX', 'Competitor') }
    $calls = [System.Collections.Generic.List[string]]::new()
    $notices = [System.Collections.Generic.List[string]]::new()
    function Invoke-StackMatrixChecked($name, $endpoint, $header, $token, $model) {
        $calls.Add($name)
        $expectedValues = if ($name -ceq 'PaRuX') {
            @('https://left.fixture','left-header','left-placeholder','left-model')
        } else { @('https://right.fixture','right-header','right-placeholder','right-model') }
        if ((@($endpoint,$header,$token,$model) -join '|') -cne ($expectedValues -join '|')) {
            throw 'Reversing the stacks must not reverse provider-specific arguments.'
        }
        foreach ($phase in @('warmup', 'measurement')) { [pscustomobject]@{stack=$name;phase=$phase} }
    }
    function Read-Host { $calls.Add('pause') }
    function Write-Host([string]$Object, $ForegroundColor) { $notices.Add($Object) }
    $parux = 'https://left.fixture'; $competitor = 'https://right.fixture'
    $PaRuXAuthHeader = 'left-header'; $CompetitorAuthHeader = 'right-header'
    $PaRuXToken = 'left-placeholder'; $CompetitorToken = 'right-placeholder'
    $PaRuXModel = 'left-model'; $CompetitorModel = 'right-model'
    $all = @()
    $stackOrder = (New-CompetitiveInvocationSchedule @(8192) @(1) 512 1 1 $CompetitorFirst).stackOrder
    . $dispatch
    $expectedCalls = if ($PauseBetweenStacks) { @($expected[0], 'pause', $expected[1]) } else { $expected }
    $expectedRows = @($expected | ForEach-Object { ($_ + ":warmup"); ($_ + ":measurement") })
    $actualRows = @($all | ForEach-Object { $_.stack + ':' + $_.phase })
    if (($calls -join '|') -cne ($expectedCalls -join '|') -or
        ($stackOrder -join '|') -cne ($expected -join '|') -or
        ($actualRows -join '|') -cne ($expectedRows -join '|') -or
        -not $notices[0].StartsWith("Stack order: " + $expected[0] + ", then " + $expected[1], [StringComparison]::Ordinal)) {
        throw 'The benchmark did not complete two separate full ordered passes.'
    }
    if ($PauseBetweenStacks -and -not $notices[-1].StartsWith(
        $expected[0] + ' pass complete. Stop/unload ' + $expected[0] + ' GPU inference, start/load ' + $expected[1], [StringComparison]::Ordinal)) {
        throw 'Manual handoff prompted for the wrong first or second stack.'
    }
}
foreach ($reverse in @($false, $true)) {
    foreach ($pause in @($false, $true)) {
        Check-StackDispatch $reverse $pause
        $passed++
    }
}
Write-Host 'PASS both full pass orders, with and without the manual handoff.'

# Evaluate the actual report accounting and final gate without running the
# benchmark entrypoint, writing outputs or issuing any requests.
$reportStart = $text.IndexOf('$losses=@(', [StringComparison]::Ordinal)
$reportEnd = $text.IndexOf('$json=Join-Path', $reportStart, [StringComparison]::Ordinal)
if ($reportEnd -lt 0) { $reportEnd = $text.IndexOf('$stamp=Get-Date', $reportStart, [StringComparison]::Ordinal) }
if ($reportStart -lt 0 -or $reportEnd -le $reportStart) { throw 'Report accounting block not found.' }
$reportBuilder = [scriptblock]::Create($text.Substring($reportStart, $reportEnd - $reportStart) + [Environment]::NewLine + '$summary')
$gateStart = $text.IndexOf('if($FailIfPaRuXLosesMandatoryCell -and', [StringComparison]::Ordinal)
if ($gateStart -lt 0) { throw 'Mandatory runtime gate not found.' }
$checkRuntimeGate = [scriptblock]::Create($text.Substring($gateStart))

function Check-Report($case, [object[]]$observedCells, [int]$wins, [int]$losses, [int]$unknown, [bool]$gate, [int]$ties = 0,
    [string]$left = 'http://localhost:9001', [string]$right = 'http://localhost:9002',
    [string]$pairingCode = '') {
    try {
        $cells = [System.Collections.Generic.List[object]]::new()
        foreach ($cell in $observedCells) { $cells.Add($cell) }
        $started = [DateTime]::UtcNow
        $PauseBetweenStacks = $false; $ContextTargets = @(8192); $Concurrency = @(1)
        $stackOrder = @('PaRuX', 'Competitor')
        $MaxOutputTokens = 128; $RunsPerCell = 2; $WarmupRuns = 0
        $frozenPromptDigests = Get-FrozenPromptDigests $ContextTargets $MaxOutputTokens
        $PaRuXAuthHeader = 'fixture'; $CompetitorAuthHeader = 'fixture'
        $evidenceRunId = '20261216T011400Z-0123456789abcdef0123456789abcdef'
        $rawCsvName = "competitive-inference-requests-$evidenceRunId.csv"
        $rawCsvSha256 = ('a' * 64)
        $normalizer = Get-Command Normalize-Endpoint -ErrorAction SilentlyContinue
        $parux = if ($null -ne $normalizer) { Normalize-Endpoint $left } else { $left }
        $competitor = if ($null -ne $normalizer) { Normalize-Endpoint $right } else { $right }
        $summary = & $reportBuilder
        $wire = $summary | ConvertTo-Json -Depth 8 | ConvertFrom-Json
        if ($wire.schemaVersion -ge 11 -and ($wire.evidenceRunId -cne $evidenceRunId -or
             $wire.requestEvidence.fileName -cne $rawCsvName -or $wire.requestEvidence.sha256 -cne $rawCsvSha256)) {
            throw 'The summary has no exact private sibling receipt binding.'
        }
        if ($wire.schemaVersion -ne 17 -or
            $wire.fairness.concurrentBatchEvidence -cne 'independent-shared-client-dispatch-to-last-visible-interval' -or
            $wire.fairness.visiblePrefixEvidence -cne 'matched-first-nonterminal-visible-event-utf8-byte-count' -or
            $wire.fairness.samePromptBytes -ne ($observedCells.Count -gt 0 -and $unknown -eq 0) -or
            $wire.fairness.promptContentSchedule.Count -ne 1 -or
            $wire.fairness.promptContentSchedule[0].promptContentSha256 -cne $frozenPromptDigests[8192] -or
            $wire.fairness.promptContentEvidence -cne 'sha256-of-decoded-utf8-single-synthetic-user-message') {
            throw 'The v17 report must specify client overlap, paired visible prefix and exact schedule without claiming provider execution or input identity.'
        }
        if ($pairingCode) {
            $observedPairing = $wire.fairness.PSObject.Properties['endpointPairingCode']
            if ($null -eq $observedPairing -or $observedPairing.Value -cne $pairingCode) {
                throw 'Expected exact endpoint pairing code was unavailable.'
            }
        }
        $actualTies = if ($null -ne $wire.PSObject.Properties['tiedCells']) { $wire.tiedCells } else { 0 }
        if ($wire.mandatoryCells -ne $observedCells.Count -or $wire.paRuXWins -ne $wins -or
            $wire.paRuXLosses -ne $losses -or $actualTies -ne $ties -or $wire.inconclusiveCells -ne $unknown -or
            $wire.bestInClassRuntimeGatePassed -ne $gate -or
            $wire.mandatoryCells -ne ($wire.paRuXWins + $wire.paRuXLosses + $actualTies + $wire.inconclusiveCells)) {
            throw "Unexpected accounting: $($wire.paRuXWins) wins, $($wire.paRuXLosses) losses, $actualTies tied, $($wire.inconclusiveCells) inconclusive, gate=$($wire.bestInClassRuntimeGatePassed)"
        }
        $FailIfPaRuXLosesMandatoryCell = $true
        $threw = $false
        try { & $checkRuntimeGate }
        catch {
            if (-not $_.Exception.Message.StartsWith('Competitive runtime gate failed or was inconclusive')) { throw }
            $threw = $true
        }
        if ($threw -eq $gate) { throw "Mandatory runtime gate throw=$threw, expected pass=$gate." }
        Write-Host "PASS $case"
        $script:passed++
    }
    catch {
        Write-Host "FAIL ${case}: $_"
        $script:failed++
    }
}

$won = [pscustomobject]@{paRuXWin=$true; tied=$false; inconclusive=$false}
$lost = [pscustomobject]@{paRuXWin=$false; tied=$false; inconclusive=$false}
$tied = [pscustomobject]@{paRuXWin=$false; tied=$true; inconclusive=$false}
$unknown = [pscustomobject]@{paRuXWin=$false; tied=$false; inconclusive=$true}
Check-Report 'mixed report separates wins losses ties and inconclusive' @($won,$lost,$tied,$unknown) 1 1 1 $false -ties 1
Check-Report 'tie-only report has no measured loss but fails mandatory gate' @($tied) 0 0 0 $false -ties 1
Check-Report 'one win cannot compensate for a tied cell' @($won,$tied) 1 0 0 $false -ties 1
Check-Report 'inconclusive-only report has no measured loss but fails mandatory gate' @($unknown) 0 0 1 $false
Check-Report 'one win cannot compensate for an inconclusive cell' @($won,$unknown) 1 0 1 $false
Check-Report 'complete conclusive loss data stays a loss' @($lost) 0 1 0 $false
Check-Report 'all conclusive wins pass the mandatory gate' @($won,$won) 2 0 0 $true
Check-Report 'same completion target retains diagnostic wins without proving the campaign' @($won) 1 0 0 $false `
    -left 'http://localhost:9001' -right 'http://localhost:9001' -pairingCode 'same_endpoint'
Check-Report 'loopback spelling, trailing slash and explicit default port cannot certify independence' @($won) 1 0 0 $false `
    -left 'HTTP://LOCALHOST/' -right 'http://127.0.0.1:80/V1/CHAT/COMPLETIONS' -pairingCode 'same_endpoint'
Check-Report 'IPv4-mapped loopback cannot certify a second endpoint' @($won) 1 0 0 $false `
    -left 'http://[::ffff:127.0.0.1]:9001' -right 'http://localhost:9001/v1/chat/completions/' -pairingCode 'same_endpoint'
Check-Report 'an ambiguous query does not certify target independence' @($won) 1 0 0 $false `
    -left 'http://localhost:9001' -right 'http://localhost:9002?mode=fixture' -pairingCode 'endpoint_identity_unverified'
Check-Report 'different routing paths cannot certify two targets on one loopback listener' @($won) 1 0 0 $false `
    -left 'http://localhost:9001/left' -right 'http://127.0.0.1:9001/right' -pairingCode 'same_endpoint'
Check-Report 'different schemes on one effective loopback port cannot certify two targets' @($won) 1 0 0 $false `
    -left 'http://[::ffff:127.0.0.1]:443/left' -right 'https://localhost./right' -pairingCode 'same_endpoint'
Check-Report 'distinct effective loopback ports still distinguish targets, not runtimes' @($won) 1 0 0 $true `
    -left 'http://localhost/left' -right 'https://127.0.0.1/right' -pairingCode 'distinct_endpoints_not_runtime_attestation'
Check-Report 'non-loopback route comparison is unchanged and does not resolve addresses' @($won) 1 0 0 $true `
    -left 'http://reference-a.invalid:9001/left' -right 'http://reference-a.invalid:9001/right' -pairingCode 'distinct_endpoints_not_runtime_attestation'
Check-Report 'an empty matrix is never proof' @() 0 0 0 $false

# Execute the exact writer and invocation stem blocks over inert rows only.
$rawStart = $text.IndexOf('$evidenceRunId = $started.', [StringComparison]::Ordinal)
if ($rawStart -lt 0 -or $rawStart -ge $start) { throw 'Raw evidence must be admitted before pairing and report assembly.' }
$rawEnd = $text.IndexOf('# Mandatory cells are paired', $rawStart, [StringComparison]::Ordinal)
if ($rawEnd -le $rawStart) { throw 'The independently identifiable CSV admission block is missing.' }
$reportWriteEnd = $text.IndexOf("Write-Host ''", $reportEnd, [StringComparison]::Ordinal)
$writeReport = [scriptblock]::Create($text.Substring($reportEnd, $reportWriteEnd - $reportEnd))
$writeRaw = [scriptblock]::Create($text.Substring($rawStart, $rawEnd - $rawStart) +
    [Environment]::NewLine + '[pscustomobject]@{id=$evidenceRunId; path=$csv; hash=$rawCsvSha256}')
$testDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('px-competitive-receipt-' + [Guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($testDirectory)
try {
    $OutputDirectory = $testDirectory
    $started = [DateTime]::new(2026, 12, 16, 1, 14, 0, [DateTimeKind]::Utc)
    $all = @([pscustomobject]@{run=1; caption='Accento è, and a comma'})
    $first = & $writeRaw
    $all = @([pscustomobject]@{run=2; caption='Independent'})
    $second = & $writeRaw
    if ($first.id -ceq $second.id -or $first.path -ceq $second.path -or
         $first.hash -ceq $second.hash -or $first.id -cnotmatch '^20261216T011400Z-[0-9a-f]{32}$') {
        throw 'Same-second fixture invocations did not keep independent evidence.'
    }
    $firstRows = @(Import-Csv -LiteralPath $first.path)
    if ($firstRows.Count -ne 1 -or $firstRows[0].caption -cne 'Accento è, and a comma' -or
         $first.hash -cne (Get-FileHash -LiteralPath $first.path).Hash.ToLowerInvariant()) {
        throw 'The first CSV bytes, decoding or receipt hash changed.'
    }
    $refused = $false
    try { Write-CompetitiveEvidenceFile $first.path { 'Do not replace' } }
    catch [System.IO.IOException] { $refused = $true }
    if (-not $refused -or $first.hash -cne (Get-FileHash -LiteralPath $first.path).Hash.ToLowerInvariant()) {
        throw 'A conflicting evidence write replaced or changed the first file.'
    }
    $evidenceRunId = $first.id
    $rawCsvName = [IO.Path]::GetFileName($first.path)
    $rawCsvSha256 = $first.hash
    $cells = [System.Collections.Generic.List[object]]::new()
    $PauseBetweenStacks = $false; $ContextTargets = @(8192); $Concurrency = @(1)
    $stackOrder = @('Competitor', 'PaRuX')
    $MaxOutputTokens = 128; $RunsPerCell = 2; $WarmupRuns = 0
    $frozenPromptDigests = Get-FrozenPromptDigests $ContextTargets $MaxOutputTokens
    $PaRuXAuthHeader = 'fixture'; $CompetitorAuthHeader = 'fixture'
    $parux = 'http://localhost:9001/v1/chat/completions'
    $competitor = 'http://localhost:9002/v1/chat/completions'
    $summary = & $reportBuilder
    & $writeReport
    $summaryPath = Join-Path $OutputDirectory "competitive-inference-$($first.id).json"
    $bound = Get-Content -Raw -LiteralPath $summaryPath | ConvertFrom-Json
    if ($bound.bestInClassRuntimeGatePassed -or ($bound.fairness.stackOrder -join '|') -cne 'Competitor|PaRuX' -or
        $bound.requestEvidence.fileName -cne $rawCsvName -or
        $bound.requestEvidence.sha256 -cne (Get-FileHash -LiteralPath $first.path).Hash.ToLowerInvariant() -or
        [System.IO.Directory]::GetFiles($testDirectory).Count -ne 3) {
        throw 'The standalone report did not bind the exact raw CSV, or produced extra evidence.'
    }
    Write-Host 'PASS independent same-second raw receipts and no-clobber writes'
    $passed++
}
finally {
    [System.IO.Directory]::Delete($testDirectory, $true)
}
Write-Host "$passed/$($passed + $failed)"
if ($failed) { exit 1 }
