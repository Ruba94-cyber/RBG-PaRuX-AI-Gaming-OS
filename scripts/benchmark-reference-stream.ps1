#requires -Version 7.4
<#
Reference-grade OpenAI-compatible streaming benchmark.
Never treats SSE chunks as tokens. Exact decode tok/s requires visible output, a non-truncated
finish reason, explicit usage, explicit zero reasoning-token usage, no reasoning deltas,
and the requested model ID reported by the provider in the same response.
Responses that do not satisfy those conditions are INCONCLUSIVE, never estimated.
AssertProvider requires an operator-attested parity manifest: artifact bytes are locally re-hashed
and each provider must attest endpointSha256 as the SHA-256 of the UTF-8 normalized chat request URL
(canonical base URL with /v1/chat/completions appended). Distinct verified URLs do not prove which
artifact a third-party runtime loaded, or that distinct URLs reach physically independent providers.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string[]]$Cases,
    [Parameter(Mandatory = $true)] [string]$ModelIdentity,
    [string]$ParuxToken = '',
    [string]$Prompt = 'Explain how a hash table handles collisions, using exactly five concise sentences.',
    [string]$SystemPrompt = '',
    [string]$DeveloperPrompt = '',
    [int]$MaxTokens = 256,
    [ValidateRange(0.0, 2.0)] [double]$Temperature = 0,
    [ValidateRange(0.0, 1.0)] [double]$TopP = 1.0,
    [ValidateRange(-2.0, 2.0)] [double]$FrequencyPenalty = 0,
    [ValidateRange(-2.0, 2.0)] [double]$PresencePenalty = 0,
    [int]$Repetitions = 5,
    [ValidateSet('none', 'low', 'medium', 'high')] [string]$ReasoningEffort = 'none',
    [ValidateRange(1, 3600)] [int]$TimeoutSeconds = 120,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\reference-stream-benchmark'),
    [string]$ParityManifestPath = '',
    [string]$AssertProvider = '',
    [ValidateRange(0.0, 5.0)] [double]$TolerancePercent = 2.0,
    [ValidateRange(0.1, 5.0)] [double]$MinimumVisibleLatencyGainPercent = 2.0,
    [switch]$StatisticsSelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'benchmark-endpoint-policy.ps1')
Add-Type -AssemblyName System.Net.Http
if ($Repetitions -lt 2) { throw 'Repetitions must be at least 2.' }
if ($MaxTokens -lt 16) { throw 'MaxTokens must be at least 16.' }
if ([string]::IsNullOrWhiteSpace($ModelIdentity)) { throw 'ModelIdentity is required.' }
if (-not [string]::IsNullOrWhiteSpace($AssertProvider) -and $Repetitions -lt 20) {
    throw 'AssertProvider requires at least 20 repeated measurements; fewer runs are smoke-only and cannot support p95 claims.'
}
if (-not [string]::IsNullOrWhiteSpace($AssertProvider) -and [string]::IsNullOrWhiteSpace($ParityManifestPath)) {
    throw 'AssertProvider requires -ParityManifestPath; caller-supplied model identity alone cannot establish comparable performance.'
}
if ($TolerancePercent -lt 0 -or $TolerancePercent -gt 5) {
    throw 'TolerancePercent must be between 0 and 5; larger tolerances cannot establish a meaningful speed advantage.'
}

function Has-Property([object]$Object, [string]$Name) {
    return $null -ne $Object -and $null -ne $Object.PSObject.Properties[$Name]
}

function Percentile([double[]]$Values, [double]$P) {
    if ($null -eq $Values -or $Values.Count -eq 0) { return $null }
    $sorted = @($Values | Sort-Object)
    if ($P -eq 50 -and $sorted.Count % 2 -eq 0) {
        return ([double]$sorted[$sorted.Count / 2 - 1] + [double]$sorted[$sorted.Count / 2]) / 2
    }
    $index = [Math]::Min($sorted.Count - 1, [Math]::Max(0, [int][Math]::Ceiling(($P / 100.0) * $sorted.Count) - 1))
    return [double]$sorted[$index]
}

function Parse-Case([string]$Spec) {
    $eq = $Spec.IndexOf('=')
    if ($eq -le 0) { throw 'Invalid benchmark case. Expected name=baseUrl|modelId.' }
    $name = $Spec.Substring(0, $eq).Trim()
    if ($name -notmatch '^[A-Za-z0-9_.-]+$') { throw 'Invalid benchmark case name.' }
    $rest = $Spec.Substring($eq + 1)
    $bar = $rest.IndexOf('|')
    if ($bar -le 0 -or $bar -ge ($rest.Length - 1)) { throw 'Invalid benchmark case. Expected name=baseUrl|modelId.' }
    return [pscustomobject]@{
        Name = $name
        BaseUrl = Resolve-BenchmarkBaseUrl -Name $name -RawUrl $rest.Substring(0, $bar).Trim()
        Model = $rest.Substring($bar + 1).Trim()
    }
}

function Headers-For([string]$Name, [string]$Token) {
    $headers = @{}
    if ($Name -eq 'parux' -and -not [string]::IsNullOrWhiteSpace($Token)) { $headers['X-PaRuX-Token'] = $Token }
    return $headers
}

# Use the same canonical final URI for the witness and for the request itself.
function Get-ReferenceChatUri([object]$Case) {
    return [uri]("$($Case.BaseUrl)/v1/chat/completions")
}

# Decode only a dispatched OpenAI SSE message with one JSON document.
# Standard data fields may span lines; the transport is supplied separately
# so this exact evidence path can be tested without sockets.
function Read-ReferenceSseEvidence([System.IO.TextReader]$Reader,
    [System.Diagnostics.Stopwatch]$Clock, [int]$TokenLimit, [int]$DeadlineSeconds, [string]$ExpectedModel = '') {
    $outcome = @{
        firstMs = $null; lastVisibleMs = $null; completionTokens = $null; reasoningTokens = $null
        completionTokensAfterFinish = $false; reasoningTokensAfterFinish = $false
        promptTokens = $null; promptUsageConflict = $false; canonicalPromptModelObserved = $false
        reasoningObserved = $false; finishReason = $null; usageConflict = $false; invalidStream = $false
        modelIdentityRequired = $ExpectedModel.Length -gt 0; matchingModelObserved = $false; modelIdentityConflict = $false
        completionIdentityObserved = $false; completionIdentityConflict = $false
        text = [System.Text.StringBuilder]::new()
    }
    $observedCompletionId = $null
    $missingCompletionId = $false
    $eventName = ''
    $fields = 0
    $maximumFields = 32
    $maximumEventCharacters = 128 * 1024
    $overflow = $false
    $pendingData = [System.Text.StringBuilder]::new()
    while ($true) {
        $remainingMs = [int][Math]::Ceiling($DeadlineSeconds * 1000 - $Clock.Elapsed.TotalMilliseconds)
        if ($remainingMs -le 0) { throw 'Streaming request exceeded its total deadline.' }
        $read = $Reader.ReadLineAsync()
        if (-not $read.Wait($remainingMs)) { throw 'Streaming request exceeded its total deadline.' }
        $line = $read.GetAwaiter().GetResult()
        if ($null -eq $line) {
            if ($fields -ne 0) { $outcome.invalidStream = $true }
            break
        }
        if ($line.Length -ne 0) {
            if ($line -ceq 'event') { $eventName = '' }
            elseif ($line.StartsWith('event:', [StringComparison]::Ordinal)) {
                $eventName = $line.Substring(6) -creplace '^ ', ''
            }
            elseif ($line -ceq 'data' -or $line.StartsWith('data:', [StringComparison]::Ordinal)) {
                $offset = if ($line.Length -gt 4) { 5 } else { 4 }
                if ($offset -lt $line.Length -and $line[$offset] -ceq ' ') { $offset++ }
                $length = $line.Length - $offset
                $newline = if ($fields -gt 0) { 1 } else { 0 }
                if ($fields -ge $maximumFields -or $length -gt ($maximumEventCharacters - $pendingData.Length - $newline)) {
                    $overflow = $true
                }
                if (-not $overflow) {
                    if ($newline -eq 1) { $null = $pendingData.Append([char]10) }
                    $null = $pendingData.Append($line, $offset, $length)
                }
                $fields = [Math]::Min($maximumFields + 1, 1 + $fields)
            }
            continue
        }

        $message = $eventName -ceq '' -or $eventName -ceq 'message'
        if ($eventName -ceq 'error' -and $fields -gt 0) { $outcome.invalidStream = $true }
        $eventName = ''
        $eventFields = $fields
        $eventOverflow = $overflow
        $data = if ($message -and $eventFields -gt 0 -and -not $eventOverflow) { $pendingData.ToString().Trim() } else { '' }
        $fields = 0
        $overflow = $false
        $null = $pendingData.Clear()
        if (-not $message -or $eventFields -eq 0) { continue }
        if ($eventOverflow -or $data.Length -eq 0) { $outcome.invalidStream = $true; continue }
        if ($data -ceq '[DONE]') { break }

        try {
            Assert-UnambiguousParityJson $data
            $chunk = ConvertFrom-Json -InputObject $data -Depth 20 -ErrorAction Stop
            if ($chunk -isnot [pscustomobject]) { $outcome.invalidStream = $true; continue }
        } catch { $outcome.invalidStream = $true; continue }
        if ((Has-Property $chunk 'error') -and $null -ne $chunk.error) {
            $outcome.invalidStream = $true
            continue
        }

        $matchesModel = $false
        if ($outcome.modelIdentityRequired -and (Has-Property $chunk 'model')) {
            if ($chunk.PSObject.Properties['model'].Name -cne 'model') { $outcome.promptUsageConflict = $true }
            if ($chunk.model -is [string] -and
                [string]::Equals($chunk.model, $ExpectedModel, [StringComparison]::Ordinal)) {
                $matchesModel = $true
            } else { $outcome.modelIdentityConflict = $true }
        }

        $choice = $null
        if (Has-Property $chunk 'choices') {
            $choices = $chunk.choices
            # This request uses the default one completion. Counters covering
            # more choices, or a different index, cannot price the visible sample.
            if ($choices -isnot [array] -or $choices.Count -gt 1) {
                $outcome.invalidStream = $true
                continue
            }
            if ($choices.Count -eq 1) {
                $choice = $choices[0]
                if ($choice -isnot [pscustomobject] -or
                    ((Has-Property $choice 'index') -and
                        (-not (Test-ExactStreamCounter $choice.index) -or $choice.index -ne 0))) {
                    $outcome.invalidStream = $true
                    continue
                }
            }
        }
        # Exact model names do not distinguish two replies from the same
        # model. Bind all dispatched choice and non-null usage evidence to one
        # completion when the provider supplies an ID; metadata-only events do
        # not supply or borrow an ID. Legacy fully ID-less streams remain
        # transport-bound, but mixed identified/unidentified evidence cannot win.
        if ($null -ne $choice -or ((Has-Property $chunk 'usage') -and $null -ne $chunk.usage)) {
            if (Has-Property $chunk 'id') {
                $idProperty = $chunk.PSObject.Properties['id']
                $id = $idProperty.Value
                if ($idProperty.Name -cne 'id' -or $id -isnot [string] -or
                    $id.Length -lt 1 -or $id.Length -gt 256 -or $id -match '[\s\p{Cc}]') {
                    $outcome.completionIdentityConflict = $true
                } elseif ($null -eq $observedCompletionId) {
                    $observedCompletionId = $id
                    $outcome.completionIdentityObserved = $true
                } elseif (-not [string]::Equals($observedCompletionId, $id, [StringComparison]::Ordinal)) {
                    $outcome.completionIdentityConflict = $true
                }
            } else {
                $missingCompletionId = $true
            }
        }
        $delta = $null
        if (Has-Property $choice 'delta') { $delta = $choice.delta }
        if ($null -ne $delta -and $delta -isnot [pscustomobject]) {
            $outcome.invalidStream = $true
            continue
        }
        $content = if ((Has-Property $delta 'content') -and $delta.content -is [string]) { $delta.content } else { '' }
        if ((Has-Property $delta 'content') -and $null -ne $delta.content -and $delta.content -isnot [string]) {
            $outcome.invalidStream = $true
        }
        foreach ($field in @('refusal', 'audio')) {
            if (-not (Has-Property $delta $field) -or $null -eq $delta.$field) { continue }
            $unpriced = $delta.$field
            # A role-only delta and empty placeholders are compatible; actual
            # refusal/audio or malformed data are not visible text token evidence.
            if ($unpriced -is [string] -and $unpriced.Length -eq 0) { continue }
            if ($unpriced -is [array] -and $unpriced.Count -eq 0) { continue }
            if ($unpriced -is [pscustomobject] -and @($unpriced.PSObject.Properties).Count -eq 0) { continue }
            $outcome.invalidStream = $true
        }
        $reasoning = $false
        foreach ($field in @('reasoning', 'reasoning_content', 'thinking')) {
            if (-not (Has-Property $delta $field) -or $null -eq $delta.$field) { continue }
            if ($delta.$field -isnot [string]) { $outcome.invalidStream = $true }
            elseif ($delta.$field.Length -ne 0) { $reasoning = $true }
        }
        $toolOutput = $false
        foreach ($field in @('tool_calls', 'function_call')) {
            if (-not (Has-Property $delta $field) -or $null -eq $delta.$field) { continue }
            $tool = $delta.$field
            # Only shape-correct empty placeholders can witness absence.
            # PowerShell truthiness alone accepts malformed false/zero values
            # and even a single null array element as if no tool was reported.
            if ($field -ceq 'tool_calls' -and $tool -is [array] -and $tool.Count -eq 0) { continue }
            if ($field -ceq 'function_call' -and $tool -is [pscustomobject] -and
                @($tool.PSObject.Properties).Count -eq 0) { continue }
            $toolOutput = $true
        }
        if ($content.Length -gt 0 -or $reasoning -or $toolOutput) {
            # A count/finish observed before more generated output is not the final
            # evidence; a new report must account for the longer reply itself.
            $outcome.completionTokens = $null
            $outcome.reasoningTokens = $null
            $outcome.completionTokensAfterFinish = $false
            $outcome.reasoningTokensAfterFinish = $false
            $outcome.finishReason = $null
        }
        if ($toolOutput) { $outcome.invalidStream = $true }
        if ($reasoning) { $outcome.reasoningObserved = $true }
        if ($content.Length -gt 0) {
            $visibleMs = $Clock.Elapsed.TotalMilliseconds
            if ($null -eq $outcome.firstMs) { $outcome.firstMs = $visibleMs }
            $outcome.lastVisibleMs = $visibleMs
            $null = $outcome.text.Append($content)
        }
        if ((Has-Property $choice 'finish_reason') -and $null -ne $choice.finish_reason) {
            $reported = $choice.finish_reason
            if ($reported -isnot [string] -or [string]::IsNullOrWhiteSpace($reported) -or
                ($null -ne $outcome.finishReason -and $outcome.finishReason -cne $reported)) {
                $outcome.invalidStream = $true
            } else { $outcome.finishReason = $reported }
        }

        if ($matchesModel -and ($content.Length -gt 0 -or
                ((Has-Property $choice 'finish_reason') -and $choice.finish_reason -is [string] -and
                    -not [string]::IsNullOrWhiteSpace($choice.finish_reason)) -or
                ((Has-Property $chunk 'usage') -and (Has-Property $chunk.usage 'completion_tokens')))) {
            $outcome.matchingModelObserved = $true
            if ($chunk.PSObject.Properties['model'].Name -ceq 'model') { $outcome.canonicalPromptModelObserved = $true }
        }

        if (Has-Property $chunk 'usage') {
            $usage = $chunk.usage
            # Input accounting is independent of later generated output. Accept only
            # canonical provider usage; never reconstruct it from total/completion counts.
            # Missing and canonical null usage placeholders are not observations.
            $usageProperty = $chunk.PSObject.Properties['usage']
            if ($usageProperty.Name -cne 'usage' -or ($null -ne $usage -and $usage -isnot [pscustomobject])) {
                $outcome.promptUsageConflict = $true
            } elseif (Has-Property $usage 'prompt_tokens') {
                $promptProperty = $usage.PSObject.Properties['prompt_tokens']
                $reportedPrompt = $promptProperty.Value
                if ($promptProperty.Name -cne 'prompt_tokens' -or
                    -not (Test-ExactStreamCounter $reportedPrompt) -or $reportedPrompt -lt 1 -or
                    ($null -ne $outcome.promptTokens -and $outcome.promptTokens -ne $reportedPrompt)) {
                    $outcome.promptUsageConflict = $true
                } else { $outcome.promptTokens = [int]$reportedPrompt }
            }
            if (Has-Property $usage 'completion_tokens') {
                $reported = $usage.completion_tokens
                if (-not (Test-ExactStreamCounter $reported) -or $reported -gt $TokenLimit -or
                    ($null -ne $outcome.completionTokens -and $outcome.completionTokens -ne $reported)) {
                    $outcome.usageConflict = $true
                } else {
                    $outcome.completionTokens = [int]$reported
                    # Early repeats still detect contradictions, but only a
                    # report on or after the finish can price this output.
                    if ($null -ne $outcome.finishReason) { $outcome.completionTokensAfterFinish = $true }
                }
            }
            if ((Has-Property $usage 'completion_tokens_details') -and
                (Has-Property $usage.completion_tokens_details 'reasoning_tokens')) {
                $reported = $usage.completion_tokens_details.reasoning_tokens
                if (-not (Test-ExactStreamCounter $reported) -or
                    ($null -ne $outcome.reasoningTokens -and $outcome.reasoningTokens -ne $reported)) {
                    $outcome.usageConflict = $true
                } else {
                    $outcome.reasoningTokens = [int]$reported
                    # Early repeats still detect contradictions, but only a
                    # report on or after the finish can price this output.
                    if ($null -ne $outcome.finishReason) { $outcome.reasoningTokensAfterFinish = $true }
                }
            }
        }
    }
    if ($outcome.completionIdentityObserved -and $missingCompletionId) {
        $outcome.completionIdentityConflict = $true
    }
    return $outcome
}

function Invoke-ReferenceRun([object]$Case, [hashtable]$Headers, [string]$PromptText, [int]$TokenLimit) {
    $messages = [System.Collections.Generic.List[object]]::new()
    if (-not [string]::IsNullOrEmpty($SystemPrompt)) { $messages.Add(@{ role = 'system'; content = $SystemPrompt }) }
    if (-not [string]::IsNullOrEmpty($DeveloperPrompt)) { $messages.Add(@{ role = 'developer'; content = $DeveloperPrompt }) }
    $messages.Add(@{ role = 'user'; content = $PromptText })
    $payload = @{
        model = $Case.Model
        messages = @($messages.ToArray())
        max_tokens = $TokenLimit
        temperature = $Temperature
        top_p = $TopP
        frequency_penalty = $FrequencyPenalty
        presence_penalty = $PresencePenalty
        reasoning_effort = $ReasoningEffort
        stream = $true
        stream_options = @{ include_usage = $true }
    } | ConvertTo-Json -Depth 8 -Compress

    $request = [System.Net.Http.HttpRequestMessage]::new('POST', (Get-ReferenceChatUri $Case))
    foreach ($key in $Headers.Keys) { $null = $request.Headers.TryAddWithoutValidation($key, [string]$Headers[$key]) }
    $request.Content = [System.Net.Http.StringContent]::new($payload, [System.Text.Encoding]::UTF8, 'application/json')
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseProxy = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds($TimeoutSeconds)
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $response = $client.SendAsync($request, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        try {
            if (-not $response.IsSuccessStatusCode) {
                # Do not expose or buffer an untrusted failure body after receiving headers.
                throw "HTTP $([int]$response.StatusCode)."
            }
            $stream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
            try {
                $reader = [System.IO.StreamReader]::new($stream)
                try {
                    $evidence = Read-ReferenceSseEvidence $reader $clock $TokenLimit $TimeoutSeconds ([string]$Case.Model)
                } finally { $reader.Dispose() }
            } finally { $stream.Dispose() }
        } finally { $response.Dispose() }
    } finally {
        $clock.Stop()
        $request.Dispose()
        $client.Dispose()
    }

    return Build-ReferenceSample $evidence $clock
}

function Build-ReferenceSample([hashtable]$Evidence, [System.Diagnostics.Stopwatch]$Clock) {
    $firstMs = $evidence.firstMs
    $lastVisibleMs = $evidence.lastVisibleMs
    $reportedCompletionTokens = $evidence.completionTokens
    $reportedReasoningTokens = $evidence.reasoningTokens
    $completionTokens = if ($evidence.completionTokensAfterFinish) { $reportedCompletionTokens } else { $null }
    $reasoningTokens = if ($evidence.reasoningTokensAfterFinish) { $reportedReasoningTokens } else { $null }
    $reasoningObserved = $evidence.reasoningObserved
    $finishReason = $evidence.finishReason
    $text = $evidence.text
    if ($null -eq $firstMs -or $null -eq $lastVisibleMs) { throw 'No streamed visible content delta was observed.' }
    $decodeSeconds = [Math]::Max(0.001, ($clock.Elapsed.TotalMilliseconds - [double]$firstMs) / 1000.0)
    $inconclusiveReason = $null
    if ($evidence.invalidStream) {
        $completionTokens = $null
        $reasoningTokens = $null
        $inconclusiveReason = 'provider stream did not contain unambiguous dispatched evidence'
    } elseif ($evidence.completionIdentityConflict) {
        $completionTokens = $null
        $reasoningTokens = $null
        $inconclusiveReason = 'provider stream mixed or did not consistently identify its completion evidence'
    } elseif ($evidence.modelIdentityRequired -and
            ($evidence.modelIdentityConflict -or -not $evidence.matchingModelObserved)) {
        $completionTokens = $null
        $reasoningTokens = $null
        $inconclusiveReason = if ($evidence.modelIdentityConflict) {
            'provider response model disagreed with the requested model ID or was malformed'
        } else { 'provider response did not identify the requested model in completion evidence' }
    } elseif ($evidence.usageConflict -or ($null -ne $reportedCompletionTokens -and $null -ne $reportedReasoningTokens -and
            $reportedReasoningTokens -gt $reportedCompletionTokens)) {
        $completionTokens = $null
        $reasoningTokens = $null
        $inconclusiveReason = 'provider usage contains malformed or contradictory counters'
    } elseif ([string]::IsNullOrWhiteSpace($finishReason)) {
        $inconclusiveReason = 'finish_reason was not observed'
    } elseif ($finishReason -eq 'length') {
        $inconclusiveReason = 'finish_reason=length; output was budget-truncated'
    } elseif ($finishReason -cne 'stop') {
        $inconclusiveReason = 'finish_reason is not supported as successful visible completion'
    } elseif ($reasoningObserved) {
        $inconclusiveReason = 'reasoning deltas were observed; visible decode interval is not comparable to total completion usage'
    } elseif ($null -eq $reasoningTokens) {
        $inconclusiveReason = 'usage did not explicitly report reasoning_tokens=0'
    } elseif ([int]$reasoningTokens -ne 0) {
        $inconclusiveReason = 'usage reports hidden reasoning tokens'
    } elseif ($null -eq $completionTokens -or [int]$completionTokens -le 1) {
        $inconclusiveReason = 'exact completion token usage is missing or too small'
    }

    $exactRate = $null
    if ($null -eq $inconclusiveReason) {
        $exactRate = ([int]$completionTokens - 1) / $decodeSeconds
    }
    return [pscustomobject]@{
        comparable = ($null -eq $inconclusiveReason)
        inconclusiveReason = $inconclusiveReason
        responseModelEvidence = if (-not $evidence.modelIdentityRequired) { 'not-checked' }
            elseif ($evidence.modelIdentityConflict) { 'contradictory' }
            elseif ($evidence.matchingModelObserved) { 'matched' }
            else { 'not-observed' }
        responseCompletionEvidence = if ($evidence.completionIdentityConflict) { 'contradictory' }
            elseif ($evidence.completionIdentityObserved) { 'matched' }
            else { 'transport-bound' }
        totalMs = [Math]::Round($clock.Elapsed.TotalMilliseconds, 2)
        ttftMs = [Math]::Round([double]$firstMs, 2)
        lastVisibleMs = [Math]::Round([double]$lastVisibleMs, 2)
        # No prompt credit from a foreign, unidentified or invalid stream, or from
        # an ambiguous prompt observation. Output-only diagnostics retain their own rules.
        promptTokens = if ($evidence.modelIdentityRequired -and $evidence.canonicalPromptModelObserved -and
            -not $evidence.modelIdentityConflict -and -not $evidence.invalidStream -and
            -not $evidence.promptUsageConflict -and -not $evidence.completionIdentityConflict) { $evidence.promptTokens } else { $null }
        completionTokens = $completionTokens
        completionTokensPerSecondEndToEnd = if ($null -eq $completionTokens) { $null } else {
            [Math]::Round($completionTokens / [Math]::Max(.001, $clock.Elapsed.TotalSeconds), 2)
        }
        reasoningObserved = $reasoningObserved
        reasoningTokens = $reasoningTokens
        finishReason = $finishReason
        output = $text.ToString()
        outputChars = $text.Length
        charsPerSecond = [Math]::Round(($text.Length / $decodeSeconds), 2)
        exactTokensPerSecond = if ($null -eq $exactRate) { $null } else { [Math]::Round($exactRate, 2) }
    }
}

function Test-ExactStreamCounter([object]$Value) {
    return $null -ne $Value -and $Value.GetType().FullName -in @('System.Int32', 'System.Int64') -and
        $Value -ge 0 -and $Value -le [int]::MaxValue
}

function Measure-PairedReportedWorkload([object[]]$Subject, [object[]]$Peer, [int]$Expected, [string]$Counter) {
    $notProven = @{ state = 'unconfirmed'; count = $null }
    if ($Expected -le 0 -or $null -eq $Subject -or $null -eq $Peer -or
        $Subject.Count -ne $Expected -or $Peer.Count -ne $Expected) { return $notProven }

    $byRound = [Collections.Generic.Dictionary[int, int]]::new()
    foreach ($sample in $Subject) {
        if (-not (Has-Property $sample 'repetition') -or -not (Has-Property $sample $Counter) -or
            -not (Test-ExactStreamCounter $sample.repetition) -or $sample.repetition -lt 1 -or $sample.repetition -gt $Expected -or
            -not (Test-ExactStreamCounter $sample.$Counter) -or $sample.$Counter -lt 1 -or
            -not $byRound.TryAdd([int]$sample.repetition, [int]$sample.$Counter)) { return $notProven }
    }
    $mismatches = 0
    foreach ($sample in $Peer) {
        if (-not (Has-Property $sample 'repetition') -or -not (Has-Property $sample $Counter) -or
            -not (Test-ExactStreamCounter $sample.repetition) -or
            -not (Test-ExactStreamCounter $sample.$Counter) -or $sample.$Counter -lt 1) { return $notProven }
        $count = 0
        if (-not $byRound.Remove([int]$sample.repetition, [ref]$count)) { return $notProven }
        if ($count -ne $sample.$Counter) { $mismatches++ }
    }
    if ($byRound.Count -ne 0) { return $notProven }
    return @{ state = $(if ($mismatches -eq 0) { 'matched-token-count' } else { 'different-token-count' }); count = $mismatches }
}

function Measure-PairedCompletionWorkload([object[]]$Subject, [object[]]$Peer, [int]$Expected) {
    return Measure-PairedReportedWorkload $Subject $Peer $Expected 'completionTokens'
}

function Measure-PairedPromptWorkload([object[]]$Subject, [object[]]$Peer, [int]$Expected) {
    return Measure-PairedReportedWorkload $Subject $Peer $Expected 'promptTokens'
}

$parsed = @($Cases | ForEach-Object { Parse-Case $_ })
if (@($parsed.Name | ForEach-Object { $_.ToLowerInvariant() } | Select-Object -Unique).Count -ne $parsed.Count) { throw 'Case names must be unique.' }
$parityEvidence = $null
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

$report = [ordered]@{
    schemaVersion = 5
    generatedUtc = (Get-Date).ToUniversalTime().ToString('o')
    modelIdentity = $ModelIdentity
    modelIdentitySource = 'caller-supplied identity label; underlying artifact/revision parity is not independently verified'
    parityEvidence = $parityEvidence
    prompt = $Prompt
    requestProfile = [ordered]@{
        systemPrompt = $SystemPrompt
        developerPrompt = $DeveloperPrompt
        userPrompt = $Prompt
        tools = @()
        temperature = $Temperature
        topP = $TopP
        frequencyPenalty = $FrequencyPenalty
        presencePenalty = $PresencePenalty
        reasoningEffort = $ReasoningEffort
        maxTokens = $MaxTokens
        stream = $true
        includeUsage = $true
    }
    maxTokens = $MaxTokens
    repetitions = $Repetitions
    latencyEvidence = if ($Repetitions -ge 20) { 'repeated-sample-size' } else { 'smoke-only' }
    reasoningEffort = $ReasoningEffort
    providerSchedule = [ordered]@{
        strategy = 'paired-round-robin'
        firstRequestOrder = @($parsed | ForEach-Object { $_.Name })
        repeatedRoundStartRotates = $true
    }
    machine = [ordered]@{
        os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        processorCount = [Environment]::ProcessorCount
    }
    providers = [ordered]@{}
}

# Do not condition the confidence sample on favorable observable rounds.
# A missing, non-positive or malformed latency invalidates the entire metric.
function Get-CompletePairedLatencyImprovements([object[]]$Subject, [object[]]$Peer, [int]$Expected, [string]$Metric) {
    if ($Expected -le 0 -or $Subject.Count -ne $Expected -or $Peer.Count -ne $Expected) { return }
    $subjectByRound = [Collections.Generic.Dictionary[int, double]]::new()
    $peerByRound = [Collections.Generic.Dictionary[int, double]]::new()
    $byRound = $subjectByRound
    foreach ($runs in @($Subject, $Peer)) {
        foreach ($run in $runs) {
            if (-not (Has-Property $run 'repetition') -or -not (Has-Property $run $Metric) -or
                -not (Test-ExactStreamCounter $run.repetition) -or $run.repetition -lt 1 -or $run.repetition -gt $Expected) { return }
            $value = $run.PSObject.Properties[$Metric].Value
            if ($value -isnot [double] -or -not [double]::IsFinite($value) -or $value -le 0 -or
                -not $byRound.TryAdd([int]$run.repetition, $value)) { return }
        }
        $byRound = $peerByRound
    }
    $improvements = [double[]]::new($Expected)
    for ($round = 1; $round -le $Expected; $round++) {
        $reference = $peerByRound[$round]
        $improvement = 100.0 * ($reference - $subjectByRound[$round]) / $reference
        if (-not [double]::IsFinite($improvement)) { return }
        $improvements[$round - 1] = $improvement
    }
    return ,$improvements
}

function Get-MedianBootstrapConfidenceInterval([double[]]$Values, [int]$Seed, [int]$BootstrapSamples = 4000) {
    if ($null -eq $Values -or $Values.Count -lt 20) { return $null }
    $random = New-Object System.Random($Seed)
    $medians = New-Object 'double[]' $BootstrapSamples
    for ($sampleIndex = 0; $sampleIndex -lt $BootstrapSamples; $sampleIndex++) {
        $resample = New-Object 'double[]' $Values.Count
        for ($index = 0; $index -lt $Values.Count; $index++) {
            $resample[$index] = $Values[$random.Next(0, $Values.Count)]
        }
        $medians[$sampleIndex] = [double](Percentile $resample 50)
    }
    return [ordered]@{
        pointEstimate = [Math]::Round((Percentile $Values 50), 2)
        lower95 = [double](Percentile $medians 2.5)
        lower95Display = [Math]::Round((Percentile $medians 2.5), 2)
        upper95 = [double](Percentile $medians 97.5)
        upper95Display = [Math]::Round((Percentile $medians 97.5), 2)
        method = 'paired percentile bootstrap confidence interval of median within-round relative improvement'
        confidenceLevel = 0.95
        bootstrapSamples = $BootstrapSamples
        pairedSamples = $Values.Count
    }
}

function Test-MinimumVisibleLatencyGain([object]$Confidence, [double]$RequiredGainPercent) {
    return $null -ne $Confidence -and [double]$Confidence.lower95 -ge $RequiredGainPercent
}

if ($StatisticsSelfTest) {
    $belowThreshold = [ordered]@{ lower95 = 1.995 }
    $atThreshold = [ordered]@{ lower95 = 2.0 }
    # A true tie uses the real confidence calculation, not wall-clock HTTP fixture noise.
    $equalLatency = Get-MedianBootstrapConfidenceInterval -Values ([double[]]::new(20)) -Seed 137
    if ($equalLatency.pairedSamples -ne 20 -or $equalLatency.lower95 -ne 0.0 -or $equalLatency.upper95 -ne 0.0) {
        throw 'Bootstrap tie self-test failed: twenty exact zero differences must have zero bounds.'
    }
    if (Test-MinimumVisibleLatencyGain $belowThreshold 2.0) { throw 'Bootstrap threshold self-test failed: 1.995% must not meet a 2% minimum.' }
    if (-not (Test-MinimumVisibleLatencyGain $atThreshold 2.0)) { throw 'Bootstrap threshold self-test failed: an exact 2% lower bound must meet a 2% minimum.' }
    if (Test-MinimumVisibleLatencyGain $equalLatency 0.1) { throw 'Bootstrap threshold self-test failed: a tie must not meet a positive minimum.' }
    Write-Host 'PASS bootstrap threshold and zero-gain self-test.' -ForegroundColor Green
    exit 0
}

function Get-Sha256File([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
        $stream.Dispose()
    }
}

function Get-Sha256Bytes([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-ManifestInteger([object]$Value, [string]$Name, [long]$Minimum, [long]$Maximum) {
    if ($null -eq $Value -or $Value.GetType().FullName -notin @('System.Int32', 'System.Int64')) {
        throw "Parity manifest $Name must be a JSON integer number."
    }
    [long]$integer = $Value
    if ($integer -lt $Minimum -or $integer -gt $Maximum) {
        throw "Parity manifest $Name must be between $Minimum and $Maximum."
    }
    return [int]$integer
}

# PowerShell's ConvertFrom-Json can collapse repeated properties before callers
# see them. Walk the exact decoded bytes first; aliases and witness field names
# must not have competing values under PowerShell's case-insensitive lookup.
function Assert-ParityJsonUniqueProperties([System.Text.Json.JsonElement]$Element) {
    if ($Element.ValueKind -eq [System.Text.Json.JsonValueKind]::Object) {
        $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($property in $Element.EnumerateObject()) {
            if (-not $names.Add($property.Name)) { throw 'Parity manifest contains a repeated JSON property.' }
            Assert-ParityJsonUniqueProperties $property.Value
        }
    } elseif ($Element.ValueKind -eq [System.Text.Json.JsonValueKind]::Array) {
        foreach ($item in $Element.EnumerateArray()) { Assert-ParityJsonUniqueProperties $item }
    }
}

function Assert-UnambiguousParityJson([string]$Text) {
    $options = [System.Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 32
    try { $document = [System.Text.Json.JsonDocument]::Parse($Text, $options) }
    catch { throw 'Parity manifest is malformed JSON or exceeds the supported nesting limit.' }
    try { Assert-ParityJsonUniqueProperties $document.RootElement }
    finally { $document.Dispose() }
}

function Read-BoundedParityBytes([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $length = $stream.Length
        if ($length -lt 1 -or $length -gt 1MB) { throw 'Parity manifest size must be between 1 byte and 1 MiB.' }
        $bytes = [byte[]]::new([int]$length)
        $stream.ReadExactly($bytes, 0, $bytes.Length)
        if ($stream.ReadByte() -ne -1) { throw 'Parity manifest changed while being read.' }
        return ,$bytes
    } finally { $stream.Dispose() }
}

function Read-ParityManifest([string]$Path, [object[]]$CasesToCheck, [int]$RunCount) {
    $script:ParityArtifactSnapshots = @()
    $script:ParityManifestResolvedPath = $null
    $script:ParityManifestInitialSha256 = $null
    if ([string]::IsNullOrWhiteSpace($Path)) {
        return [ordered]@{
            status = 'not-provided'
            speedAssertionEligible = $false
            reason = 'No artifact/runtime parity manifest was supplied.'
            providerEvidence = [ordered]@{}
            manifestSha256 = $null
            verifiedBy = $null
            verifiedUtc = $null
            runtimeAssociationIndependentlyVerified = $false
            endpointWitnessesVerified = $false
            distinctNormalizedEndpoints = $false
            postRunIntegrityVerified = $null
        }
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Parity manifest not found: $Path" }

    $resolvedManifestPath = (Resolve-Path -LiteralPath $Path).Path
    $manifestBytes = Read-BoundedParityBytes $resolvedManifestPath
    try { $manifestText = [System.Text.UTF8Encoding]::new($false, $true).GetString($manifestBytes) }
    catch { throw 'Parity manifest is not valid UTF-8.' }
    if ($manifestText.Length -gt 0 -and [int][char]$manifestText[0] -eq 0xFEFF) {
        $manifestText = $manifestText.Substring(1)
    }
    Assert-UnambiguousParityJson $manifestText
    try { $manifest = $manifestText | ConvertFrom-Json -Depth 32 }
    catch { throw 'Parity manifest is not valid JSON.' }
    $script:ParityManifestResolvedPath = $resolvedManifestPath
    $script:ParityManifestInitialSha256 = Get-Sha256Bytes $manifestBytes
    if ($manifest.schemaVersion -ne 1) { throw 'Parity manifest schemaVersion must be 1.' }
    if ([string]::IsNullOrWhiteSpace([string]$manifest.verifiedBy)) { throw 'Parity manifest requires verifiedBy.' }
    try {
        $verifiedUtc = [DateTimeOffset]::Parse(
            [string]$manifest.verifiedUtc,
            [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::RoundtripKind)
    } catch { throw 'Parity manifest verifiedUtc must be an ISO-8601 timestamp.' }
    $age = [DateTimeOffset]::UtcNow - $verifiedUtc.ToUniversalTime()
    if ($age.TotalMinutes -lt -5 -or $age.TotalHours -gt 4) {
        throw 'Parity manifest must be current (no more than 4 hours old and no more than 5 minutes in the future).'
    }
    if (-not (Has-Property $manifest 'providers') -or $null -eq $manifest.providers) {
        throw 'Parity manifest requires a providers object.'
    }

    $providerEvidence = [ordered]@{}
    $artifactHashByPath = @{}
    $reference = $null
    $endpointKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $endpointWitnessesVerified = $true
    foreach ($case in $CasesToCheck) {
        $endpoint = (Get-ReferenceChatUri $case).AbsoluteUri
        $null = $endpointKeys.Add($endpoint)
        $actualEndpointHash = Get-Sha256Bytes ([System.Text.Encoding]::UTF8.GetBytes($endpoint))
        $entryProperty = $manifest.providers.PSObject.Properties[[string]$case.Name]
        if ($null -eq $entryProperty) { throw "Parity manifest is missing provider '$($case.Name)'." }
        $entry = $entryProperty.Value
        if ([string]$entry.apiModelId -cne [string]$case.Model) {
            throw "Parity manifest API model for '$($case.Name)' does not match the requested model id."
        }
        if ([string]::IsNullOrWhiteSpace([string]$entry.artifactPath) -or
            -not (Test-Path -LiteralPath ([string]$entry.artifactPath) -PathType Leaf)) {
            throw "Parity manifest artifactPath for '$($case.Name)' must name an existing model file."
        }
        $artifactPath = (Resolve-Path -LiteralPath ([string]$entry.artifactPath)).Path
        if (-not $artifactHashByPath.ContainsKey($artifactPath)) {
            $artifactHashByPath[$artifactPath] = Get-Sha256File $artifactPath
        }
        $actualArtifactHash = [string]$artifactHashByPath[$artifactPath]
        if ([string]$entry.artifactSha256 -notmatch '^[A-Fa-f0-9]{64}$' -or
            -not [string]::Equals([string]$entry.artifactSha256, $actualArtifactHash, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Parity manifest artifact SHA-256 for '$($case.Name)' does not match the file on disk."
        }
        if ([string]$entry.runtimeSettingsSha256 -notmatch '^[A-Fa-f0-9]{64}$') {
            throw "Parity manifest runtimeSettingsSha256 for '$($case.Name)' must be a SHA-256 value."
        }
        if ([string]$entry.chatTemplateSha256 -notmatch '^[A-Fa-f0-9]{64}$') {
            throw "Parity manifest chatTemplateSha256 for '$($case.Name)' must be a SHA-256 value."
        }
        foreach ($integerField in @('contextTokens', 'parallel', 'warmupRequests')) {
            if (-not (Has-Property $entry $integerField)) {
                throw "Parity manifest $integerField for '$($case.Name)' must be a JSON integer number."
            }
        }
        $contextTokens = Get-ManifestInteger $entry.contextTokens "contextTokens for '$($case.Name)'" 1 4194304
        $parallel = Get-ManifestInteger $entry.parallel "parallel for '$($case.Name)'" 1 128
        $warmupRequests = Get-ManifestInteger $entry.warmupRequests "warmupRequests for '$($case.Name)'" 1 10000
        if ($entry.warmStateConfirmed -ne $true) {
            throw "Parity manifest must attest a confirmed warm state and at least one prior warm-up request for '$($case.Name)'."
        }
        if ([string]::IsNullOrWhiteSpace([string]$entry.verificationNote)) {
            throw "Parity manifest requires a verificationNote for '$($case.Name)'."
        }

        $claimedEndpointHash = $null
        if (Has-Property $entry 'endpointSha256') { $claimedEndpointHash = $entry.endpointSha256 }
        $endpointWitnessVerified = $claimedEndpointHash -is [string] -and $claimedEndpointHash -cmatch '^[A-Fa-f0-9]{64}$' -and
            [string]::Equals($claimedEndpointHash, $actualEndpointHash, [StringComparison]::OrdinalIgnoreCase)
        $endpointWitnessesVerified = $endpointWitnessesVerified -and $endpointWitnessVerified

        $normalized = [ordered]@{
            endpointWitnessVerified = $endpointWitnessVerified
            endpointSha256 = if ($endpointWitnessVerified) { $actualEndpointHash } else { $null }
            apiModelId = [string]$case.Model
            artifactSha256 = $actualArtifactHash
            runtimeSettingsSha256 = ([string]$entry.runtimeSettingsSha256).ToLowerInvariant()
            chatTemplateSha256 = ([string]$entry.chatTemplateSha256).ToLowerInvariant()
            contextTokens = $contextTokens
            parallel = $parallel
            warmStateConfirmed = $true
            warmupRequests = $warmupRequests
        }
        if ($null -eq $reference) { $reference = $normalized }
        else {
            foreach ($field in @('artifactSha256', 'runtimeSettingsSha256', 'chatTemplateSha256', 'contextTokens', 'parallel', 'warmStateConfirmed', 'warmupRequests')) {
                if ([string]$normalized[$field] -cne [string]$reference[$field]) {
                    throw "Parity manifest mismatch: provider '$($case.Name)' differs in '$field'; competitive performance is inconclusive."
                }
            }
        }
        $providerEvidence[$case.Name] = $normalized
        $script:ParityArtifactSnapshots += [pscustomobject]@{
            Provider = [string]$case.Name
            Path = $artifactPath
            Sha256 = $actualArtifactHash
        }
    }

    $distinctNormalizedEndpoints = $endpointKeys.Count -eq $CasesToCheck.Count
    return [ordered]@{
        status = 'operator-attested'
        speedAssertionEligible = ($CasesToCheck.Count -ge 2 -and $RunCount -ge 20 -and
            $endpointWitnessesVerified -and $distinctNormalizedEndpoints)
        reason = if ($CasesToCheck.Count -lt 2) {
            'At least two providers are required.'
        } elseif ($RunCount -lt 20) {
            'At least 20 measured repetitions are required; this run is smoke-only.'
        } elseif (-not $distinctNormalizedEndpoints) {
            'Multiple provider labels share a normalized chat endpoint; this run is diagnostic only.'
        } elseif (-not $endpointWitnessesVerified) {
            'A provider lacks a matching endpointSha256 witness; this run is diagnostic only.'
        } else { $null }
        providerEvidence = $providerEvidence
        manifestSha256 = $script:ParityManifestInitialSha256
        verifiedBy = [string]$manifest.verifiedBy
        verifiedUtc = $verifiedUtc.ToUniversalTime().ToString('o')
        runtimeAssociationIndependentlyVerified = $false
        endpointWitnessesVerified = $endpointWitnessesVerified
        distinctNormalizedEndpoints = $distinctNormalizedEndpoints
        postRunIntegrityVerified = $null
        scope = 'The harness checks matching declared parity, artifact hashes and endpoint witnesses. It cannot independently prove a third-party process loaded the listed file or that distinct URLs reach physically independent providers.'
    }
}

function Update-ParityIntegrity([System.Collections.IDictionary]$Evidence) {
    if ($Evidence.status -ne 'operator-attested') { return }
    $failures = [System.Collections.Generic.List[string]]::new()
    try {
        $currentManifestHash = Get-Sha256Bytes (Read-BoundedParityBytes $script:ParityManifestResolvedPath)
        if (-not [string]::Equals($currentManifestHash, $script:ParityManifestInitialSha256, [StringComparison]::OrdinalIgnoreCase)) {
            $failures.Add('The parity manifest changed during the benchmark.')
        }
    } catch { $failures.Add('The parity manifest could not be re-read after measurement.') }
    foreach ($snapshot in $script:ParityArtifactSnapshots) {
        try {
            $currentArtifactHash = Get-Sha256File $snapshot.Path
            if (-not [string]::Equals($currentArtifactHash, $snapshot.Sha256, [StringComparison]::OrdinalIgnoreCase)) {
                $failures.Add("Provider '$($snapshot.Provider)' model-file bytes changed during the benchmark.")
            }
        } catch { $failures.Add("Provider '$($snapshot.Provider)' model file could not be re-hashed after measurement.") }
    }
    $Evidence.postRunIntegrityVerified = ($failures.Count -eq 0)
    $Evidence.manifestBytesStable = ($failures -notcontains 'The parity manifest changed during the benchmark.' -and
        $failures -notcontains 'The parity manifest could not be re-read after measurement.')
    $Evidence.artifactBytesStable = -not ($failures | Where-Object { $_ -match 'model-file bytes changed|model file could not be re-hashed' })
    if ($failures.Count -gt 0) {
        $Evidence.status = 'invalidated-during-run'
        $Evidence.speedAssertionEligible = $false
        $Evidence.reason = $failures -join ' '
    }
}

function Assert-ParityEligibility([object]$Evidence) {
    if (-not $Evidence.speedAssertionEligible) {
        throw ('AssertProvider requires a valid parity manifest covering at least two providers with distinct attested chat endpoints. ' + $Evidence.reason)
    }
}

$parityEvidence = Read-ParityManifest -Path $ParityManifestPath -CasesToCheck $parsed -RunCount $Repetitions
if (-not [string]::IsNullOrWhiteSpace($AssertProvider)) { Assert-ParityEligibility $parityEvidence }
$paruxEndpoint = $parsed | Where-Object { $_.Name -ieq 'parux' } | Select-Object -First 1
$token = if ($null -ne $paruxEndpoint) {
    Resolve-BenchmarkPaRuXToken -BaseUrl $paruxEndpoint.BaseUrl -Provided $ParuxToken
} else { '' }
$report['parityEvidence'] = $parityEvidence
$report['speedAssertion'] = [ordered]@{
    mode = 'speed-only; output quality is not scored by this harness'
    subjectProvider = if ([string]::IsNullOrWhiteSpace($AssertProvider)) { $null } else { $AssertProvider }
    allowedRegressionPercent = $TolerancePercent
    requiredVisibleLatencyGainPercent = $MinimumVisibleLatencyGainPercent
    visibleLatencyWinRule = 'Each paired round must have matching positive exact reported prompt and completion token counts. At least one paired median TTFT or median last-visible improvement must have a 95% bootstrap lower confidence bound at or above the required gain.'
    confidenceMethod = 'paired percentile bootstrap of median within-round relative improvement'
    bootstrapSamples = 4000
    result = if ([string]::IsNullOrWhiteSpace($AssertProvider)) { 'not-requested' } else { 'pending' }
    comparisons = @()
    failures = @()
}

$measurements = [ordered]@{}
foreach ($case in $parsed) {
    $measurements[$case.Name] = [pscustomobject]@{
        Case = $case
        Headers = (Headers-For $case.Name $token)
        First = $null
        Runs = [System.Collections.Generic.List[object]]::new()
        Error = $null
    }
}

# Collect each provider's initial observation before any provider gets repeated warm requests.
foreach ($case in $parsed) {
    $measurement = $measurements[$case.Name]
    Write-Host "== first request: $($case.Name) · $($case.Model)" -ForegroundColor Cyan
    try {
        $measurement.First = Invoke-ReferenceRun $case $measurement.Headers $Prompt $MaxTokens
    } catch {
        $measurement.Error = "Initial request failed: $($_.Exception.Message)"
        Write-Warning "$($case.Name): $($measurement.Error)"
    }
}

# Rotate the starting provider on every repeated round. This balances which endpoint goes first
# while keeping one request in flight at a time. The endpoints must still be configured so their
# simultaneous resident-model footprint is representative and does not force paging or swapping.
for ($round = 0; $round -lt $Repetitions; $round++) {
    for ($offset = 0; $offset -lt $parsed.Count; $offset++) {
        $position = ($round + $offset) % $parsed.Count
        $case = $parsed[$position]
        $measurement = $measurements[$case.Name]
        if (-not [string]::IsNullOrWhiteSpace([string]$measurement.Error)) { continue }
        try {
            $sample = Invoke-ReferenceRun $case $measurement.Headers $Prompt $MaxTokens
            $sample | Add-Member -NotePropertyName repetition -NotePropertyValue ($round + 1)
            $sample | Add-Member -NotePropertyName schedulePosition -NotePropertyValue ($offset + 1)
            $measurement.Runs.Add($sample)
        } catch {
            $measurement.Error = "Repeated request $($round + 1) failed: $($_.Exception.Message)"
            Write-Warning "$($case.Name): $($measurement.Error)"
        }
    }
}

foreach ($case in $parsed) {
    $measurement = $measurements[$case.Name]
    $runs = @($measurement.Runs.ToArray())
    if (-not [string]::IsNullOrWhiteSpace([string]$measurement.Error) -or $runs.Count -ne $Repetitions) {
        $providerError = if (-not [string]::IsNullOrWhiteSpace([string]$measurement.Error)) {
            [string]$measurement.Error
        } else {
            "Only $($runs.Count) of $Repetitions repeated requests completed."
        }
        $report.providers[$case.Name] = [ordered]@{
            reachable = $false
            model = $case.Model
            error = $providerError
            requestedRuns = $Repetitions
            completedRuns = $runs.Count
            firstRequestMs = if ($null -eq $measurement.First) { $null } else { $measurement.First.totalMs }
            runs = $runs
        }
        continue
    }

    $first = $measurement.First
    $ttft = [double[]]@($runs | ForEach-Object { $_.ttftMs })
    $lastVisible = [double[]]@($runs | ForEach-Object { $_.lastVisibleMs })
    $chars = [double[]]@($runs | ForEach-Object { $_.charsPerSecond })
    $endToEndTokens = [double[]]@($runs | Where-Object { $null -ne $_.completionTokensPerSecondEndToEnd } |
        ForEach-Object { $_.completionTokensPerSecondEndToEnd })
    $comparableRuns = @($runs | Where-Object { $_.comparable })
    $exact = [double[]]@($comparableRuns | ForEach-Object { $_.exactTokensPerSecond })
    $allComparable = $comparableRuns.Count -eq $runs.Count
    $report.providers[$case.Name] = [ordered]@{
        reachable = $true
        model = $case.Model
        firstRequestMs = $first.totalMs
        firstRequestComparable = [bool]$first.comparable
        firstRequestInconclusiveReason = $first.inconclusiveReason
        requestedRuns = $Repetitions
        completedRuns = $runs.Count
        allRunsComparable = $allComparable
        comparableRuns = $comparableRuns.Count
        totalRuns = $runs.Count
        medianTtftMs = [Math]::Round((Percentile $ttft 50), 2)
        p95TtftMs = [Math]::Round((Percentile $ttft 95), 2)
        medianLastVisibleMs = [Math]::Round((Percentile $lastVisible 50), 2)
        p95LastVisibleMs = [Math]::Round((Percentile $lastVisible 95), 2)
        medianOutputCharsPerSecond = [Math]::Round((Percentile $chars 50), 2)
        medianCompletionTokensPerSecondEndToEnd = if ($endToEndTokens.Count -eq $runs.Count) {
            [Math]::Round((Percentile $endToEndTokens 50), 2)
        } else { $null }
        exactTokenRateAvailableForAllRuns = $allComparable
        medianDecodeTokensPerSecond = if ($allComparable) { [Math]::Round((Percentile $exact 50), 2) } else { $null }
        runs = $runs
    }
}

Update-ParityIntegrity $parityEvidence
$report['parityEvidence'] = $parityEvidence
$report['speedAssertion'].speedAssertionEligible = [bool]$parityEvidence.speedAssertionEligible -and
    ($parityEvidence.postRunIntegrityVerified -ne $false)

$speedGateFailures = [System.Collections.Generic.List[string]]::new()
$speedComparisons = [System.Collections.Generic.List[object]]::new()
if (-not [string]::IsNullOrWhiteSpace($AssertProvider)) {
    if (-not $report.providers.Contains($AssertProvider)) {
        $speedGateFailures.Add("AssertProvider '$AssertProvider' is missing.")
    } else {
        $subject = $report.providers[$AssertProvider]
        if (-not $subject.reachable) { $speedGateFailures.Add("AssertProvider '$AssertProvider' is unreachable.") }
        if (-not $parityEvidence.speedAssertionEligible -or -not $parityEvidence.postRunIntegrityVerified) {
            $speedGateFailures.Add('Parity evidence was absent, ineligible or changed during the measured run.')
        }
        $factor = 1.0 + ($TolerancePercent / 100.0)
        if ($report.providers.Count -lt 2) { $speedGateFailures.Add('A competitive gate requires at least one competitor.') }
        if ($subject.reachable -and -not $subject.allRunsComparable) {
            $speedGateFailures.Add("$AssertProvider does not have comparable evidence for every measured run.")
        }
        foreach ($name in $report.providers.Keys) {
            if ($name -eq $AssertProvider) { continue }
            $other = $report.providers[$name]
            if (-not $other.reachable) { $speedGateFailures.Add("Competitor $name has no comparable result."); continue }
            if (-not $other.allRunsComparable) { $speedGateFailures.Add("Competitor $name has one or more inconclusive runs."); continue }
            if (-not $subject.reachable) { continue }
            if ($null -eq $subject.medianDecodeTokensPerSecond -or $null -eq $other.medianDecodeTokensPerSecond) {
                $speedGateFailures.Add("Decode comparison with $name lacks exact non-reasoning token evidence.")
                continue
            }
            $workload = Measure-PairedCompletionWorkload $subject.runs $other.runs $Repetitions
            $promptWorkload = Measure-PairedPromptWorkload $subject.runs $other.runs $Repetitions
            if ($workload.state -ne 'matched-token-count' -or $promptWorkload.state -ne 'matched-token-count') {
                $report['speedAssertion'].speedAssertionEligible = $false
                if ($workload.state -ne 'matched-token-count') {
                    $speedGateFailures.Add("Output workload with ${name} is incomparable: paired completion-token counts are $($workload.state).")
                }
                if ($promptWorkload.state -ne 'matched-token-count') {
                    $speedGateFailures.Add("Input workload with ${name} is incomparable: paired prompt-token counts are $($promptWorkload.state).")
                }
                $speedComparisons.Add([ordered]@{
                    competitor = $name
                    pairedCompletionWorkload = $workload
                    pairedPromptWorkload = $promptWorkload
                    subjectMinusCompetitorPercent = $null
                    pairedMedianLatencyImprovement = $null
                })
                continue
            }
            $metrics = @(
                @{ Name = 'medianTtftMs'; Display = 'TTFT'; Direction = 'lower' },
                @{ Name = 'p95TtftMs'; Display = 'p95 TTFT'; Direction = 'lower' },
                @{ Name = 'medianLastVisibleMs'; Display = 'last visible'; Direction = 'lower' },
                @{ Name = 'p95LastVisibleMs'; Display = 'p95 last visible'; Direction = 'lower' },
                @{ Name = 'medianDecodeTokensPerSecond'; Display = 'decode tok/s'; Direction = 'higher' }
            )
            $visibleWin = $false
            $deltas = [ordered]@{}
            foreach ($metric in $metrics) {
                $subjectValue = [double]$subject[$metric.Name]
                $otherValue = [double]$other[$metric.Name]
                if ($otherValue -le 0) { $speedGateFailures.Add("Competitor $name has a non-positive $($metric.Display) measurement."); continue }
                $deltaPercent = if ($metric.Direction -eq 'lower') {
                    100.0 * ($subjectValue - $otherValue) / $otherValue
                } else {
                    100.0 * ($subjectValue - $otherValue) / $otherValue
                }
                $deltas[$metric.Name] = [Math]::Round($deltaPercent, 2)
                if ($metric.Direction -eq 'lower') {
                    if ($subjectValue -gt ($otherValue * $factor)) {
                        $speedGateFailures.Add("$($metric.Display): $AssertProvider $subjectValue vs $name $otherValue")
                    }
                } else {
                    if (($subjectValue * $factor) -lt $otherValue) {
                        $speedGateFailures.Add("$($metric.Display): $AssertProvider $subjectValue vs $name $otherValue")
                    }
                }
            }
            $pairedLatencyConfidence = [ordered]@{}
            foreach ($latencyMetric in @(
                @{ Name = 'ttftMs'; Seed = 260926 },
                @{ Name = 'lastVisibleMs'; Seed = 260927 }
            )) {
                $pairedImprovements = Get-CompletePairedLatencyImprovements $subject.runs $other.runs $Repetitions $latencyMetric.Name
                if ($null -eq $pairedImprovements) {
                    $speedGateFailures.Add("Paired $($latencyMetric.Name) evidence with $name requires a finite positive measurement in every round.")
                }
                $confidence = if ($null -ne $pairedImprovements) {
                    Get-MedianBootstrapConfidenceInterval -Values $pairedImprovements -Seed $latencyMetric.Seed
                }
                $pairedLatencyConfidence[$latencyMetric.Name] = $confidence
                if (Test-MinimumVisibleLatencyGain $confidence $MinimumVisibleLatencyGainPercent) { $visibleWin = $true }
            }
            if (-not $visibleWin) {
                $speedGateFailures.Add("$AssertProvider did not demonstrate a paired median TTFT or last-visible latency improvement over $name whose 95% bootstrap lower bound meets $MinimumVisibleLatencyGainPercent%.")
            }
            $speedComparisons.Add([ordered]@{
                competitor = $name
                pairedCompletionWorkload = $workload
                pairedPromptWorkload = $promptWorkload
                subjectMinusCompetitorPercent = $deltas
                pairedMedianLatencyImprovement = $pairedLatencyConfidence
            })
        }
    }
    $report['speedAssertion'].result = if ($speedGateFailures.Count -eq 0) { 'pass' } else { 'fail' }
    $report['speedAssertion'].comparisons = @($speedComparisons.ToArray())
    $report['speedAssertion'].failures = @($speedGateFailures.ToArray())
}

$jsonPath = Join-Path $OutputDirectory 'reference-stream-benchmark.json'
$report | ConvertTo-Json -Depth 12 | Set-Content -Path $jsonPath -Encoding UTF8
$md = [System.Text.StringBuilder]::new()
$null = $md.AppendLine('# Reference streaming benchmark')
$null = $md.AppendLine()
$null = $md.AppendLine("Model identity label: $ModelIdentity (caller-supplied; it is not proof of parity).")
$null = $md.AppendLine("Parity attestation: $($parityEvidence.status); artifact parity eligible=$($parityEvidence.speedAssertionEligible). The manifest's artifact bytes are re-hashed locally, but provider-to-file loading and physical independence are not independently verified by this harness.")
$null = $md.AppendLine("Speed assertion: $($report.speedAssertion.result); maximum regression=$($report.speedAssertion.allowedRegressionPercent)%; required visible-latency gain=$($report.speedAssertion.requiredVisibleLatencyGainPercent)%.")
$null = $md.AppendLine("Visible-latency win rule: $($report.speedAssertion.visibleLatencyWinRule) The 20-round minimum is a floor, not a guarantee of statistical significance.")
foreach ($comparison in $report.speedAssertion.comparisons) {
    $null = $md.AppendLine("Paired completion workload vs $($comparison.competitor): $($comparison.pairedCompletionWorkload.state).")
    $null = $md.AppendLine("Paired prompt workload vs $($comparison.competitor): $($comparison.pairedPromptWorkload.state). Reported counts do not prove equal tokens or identical effective prompts.")
    if ($comparison.pairedCompletionWorkload.state -ne 'matched-token-count' -or
        $comparison.pairedPromptWorkload.state -ne 'matched-token-count') { continue }
    $null = $md.AppendLine("Speed deltas vs $($comparison.competitor) (subject minus competitor, percent): $($comparison.subjectMinusCompetitorPercent | ConvertTo-Json -Compress).")
    $null = $md.AppendLine("Paired latency improvement confidence evidence: $($comparison.pairedMedianLatencyImprovement | ConvertTo-Json -Depth 5 -Compress).")
}
foreach ($failure in $report.speedAssertion.failures) { $null = $md.AppendLine("Speed gate failure: $failure") }
$null = $md.AppendLine("Request profile: system/developer prompts are included identically when supplied; tools are not used; temperature=$Temperature, top_p=$TopP, frequency_penalty=$FrequencyPenalty, presence_penalty=$PresencePenalty, reasoning=$ReasoningEffort, max_tokens=$MaxTokens.")
$null = $md.AppendLine("Generated: $($report.generatedUtc)")
$null = $md.AppendLine('Provider order: one initial request per provider, then paired requests in round-robin order with a rotating start provider. Endpoints must fit their representative simultaneous resident-model footprint; otherwise the run measures resource contention or swapping, not a clean latency comparison.')
$null = $md.AppendLine()
$null = $md.AppendLine('| Provider | API model | First request ms | Median TTFT ms | p95 TTFT ms | Median last visible ms | p95 last visible ms | Chars/s | End-to-end tok/s | Exact decode tok/s | Comparable |')
$null = $md.AppendLine('|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---|')
foreach ($name in $report.providers.Keys) {
    $entry = $report.providers[$name]
    if (-not $entry.reachable) { $null = $md.AppendLine("| $name | $($entry.model) | error | | | | | | | | no |") ; continue }
    $exactText = if ($null -eq $entry.medianDecodeTokensPerSecond) { 'inconclusive' } else { [string]$entry.medianDecodeTokensPerSecond }
    $comparableText = if ($entry.allRunsComparable) { 'yes' } else { 'no' }
    $null = $md.AppendLine("| $name | $($entry.model) | $($entry.firstRequestMs) | $($entry.medianTtftMs) | $($entry.p95TtftMs) | $($entry.medianLastVisibleMs) | $($entry.p95LastVisibleMs) | $($entry.medianOutputCharsPerSecond) | $($entry.medianCompletionTokensPerSecondEndToEnd) | $exactText | $comparableText |")
}
$null = $md.AppendLine()
$null = $md.AppendLine("First request does not prove a cold model load, and this script does not independently unload or verify a provider's warm/cold cache state. TTFT is request-submit to the first non-empty visible content delta; last-visible is request-submit to the last non-empty visible content delta and is distinct from stream closure. p95 is smoke-only below 20 repeated samples; 20 is a minimum sample-count floor, not a statistical confidence guarantee, and AssertProvider requires at least 20 repetitions. The stream-derived decode rate uses provider-reported token totals, not individual token timestamps. It requires visible output, a dispatched stop finish, consistent integer usage reported on or after the finish for the last generated output, explicit reasoning_tokens=0, no reasoning deltas and the requested model ID observed without contradiction in the same response; otherwise it is withheld as inconclusive. End-to-end token throughput uses only a valid completion total reported on or after the finish. Quality must be assessed separately from the saved outputs; this report alone cannot prove superiority.")
$mdPath = Join-Path $OutputDirectory 'reference-stream-benchmark.md'
$md.ToString() | Set-Content -Path $mdPath -Encoding UTF8

if (-not [string]::IsNullOrWhiteSpace($AssertProvider) -and $speedGateFailures.Count -gt 0) {
    $speedGateFailures | ForEach-Object { Write-Error $_ }
    throw "$AssertProvider did not meet the reference-performance gate. This speed-only gate does not establish output quality or best-in-class status. Optimize and rerun on identical hardware/model settings."
}

Write-Host "JSON: $jsonPath" -ForegroundColor Green
Write-Host "Markdown: $mdPath" -ForegroundColor Green
