#requires -Version 7.3
# The existing cancellable StreamReader.ReadLineAsync overload requires .NET 7.
<#
.PARAMETER ScheduleOnly
    Print the planned matrix as JSON and return before compiling transport,
    contacting providers, prompting for handoff, or creating evidence files.
    Supply the same target, workload, and order arguments planned for the run;
    omit credentials in this mode. This output is NOT RUN, not benchmark evidence.
.EXAMPLE
    ./scripts/benchmark-competitive-inference.ps1 -PaRuXEndpoint http://127.0.0.1:8080 -CompetitorEndpoint http://127.0.0.1:8081 -ScheduleOnly
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$PaRuXEndpoint,
    [Parameter(Mandatory=$true)][string]$CompetitorEndpoint,
    [string]$PaRuXToken = '',
    [string]$CompetitorToken = '',
    [string]$PaRuXAuthHeader = 'X-PaRuX-Token',
    [string]$CompetitorAuthHeader = 'Authorization',
    [string]$PaRuXModel = 'parux-main',
    [string]$CompetitorModel = 'default',
    [int[]]$ContextTargets = @(8192, 32768, 65536, 131072, 180000),
    [int[]]$Concurrency = @(1, 2, 4, 8),
    [ValidateRange(1,20)][int]$RunsPerCell = 3,
    [ValidateRange(0,10)][int]$WarmupRuns = 1,
    [ValidateRange(64,4096)][int]$MaxOutputTokens = 512,
    [ValidateRange(30,3600)][int]$TimeoutSeconds = 900,
    [bool]$PauseBetweenStacks = $true,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\competitive-inference'),
    [switch]$FailIfPaRuXLosesMandatoryCell,
    [switch]$CompetitorFirst,
    [switch]$ScheduleOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# All approximate context labels share one fixed prefix, repeated unit and
# output instruction. The effective repetition count identifies the exact
# prompt bytes for this campaign, not an actual provider token count.
function Get-ReferenceSequenceLength([int]$outputLimit) {
    return [int][Math]::Max(12, [Math]::Floor($outputLimit / 5.0))
}

function Get-ReferenceVisibleOutput([int]$sequenceLength) {
    return ((1..$sequenceLength | ForEach-Object { $_.ToString([System.Globalization.CultureInfo]::InvariantCulture) }) -join ',')
}

function Get-ContextPromptShape([int]$targetTokens, [int]$sequenceLength) {
    $prefix = 'PaRuX competitive long-context benchmark. Preserve beginning marker BEGIN-314159 and ending marker END-271828. '
    $unit = 'Local inference must preserve constraints, evidence, ordering and exact state across a long context. '
    $suffix = " END-271828. Write the integers from 1 through $sequenceLength, inclusive, in increasing order and stop after $sequenceLength. Use commas only as separators, with no spaces, prose or trailing comma."
    $targetChars = [Math]::Max(1024, [long]$targetTokens * 4)
    $available = $targetChars - $prefix.Length - $suffix.Length - 1
    $repetitions = [int][Math]::Max(0, [Math]::Floor($available / $unit.Length))
    return [pscustomobject]@{prefix=$prefix; unit=$unit; suffix=$suffix; repetitions=$repetitions}
}

function New-ContextPrompt([int]$targetTokens, [int]$sequenceLength) {
    $shape = Get-ContextPromptShape $targetTokens $sequenceLength
    $builder = New-Object System.Text.StringBuilder
    [void]$builder.Append($shape.prefix)
    for ($i=0; $i -lt $shape.repetitions; $i++) { [void]$builder.Append($shape.unit) }
    [void]$builder.Append($shape.suffix)
    return $builder.ToString()
}

function Assert-CompetitiveWorkloadSchedule([int[]]$contexts, [int[]]$parallelism, [int]$outputLimit) {
    if ($null -eq $contexts -or $contexts.Count -lt 1 -or $contexts.Count -gt 32 -or
        $null -eq $parallelism -or $parallelism.Count -lt 1 -or $parallelism.Count -gt 64) {
        throw 'Specify 1 to 32 context targets and 1 to 64 distinct concurrency levels.'
    }
    $contextLabels = [System.Collections.Generic.HashSet[int]]::new()
    $effectivePrompts = [System.Collections.Generic.HashSet[int]]::new()
    $sequenceLength = Get-ReferenceSequenceLength $outputLimit
    foreach ($context in $contexts) {
        if ($context -lt 1 -or $context -gt 1048576) {
            throw 'Each approximate context target must be from 1 through 1048576.'
        }
        if (-not $contextLabels.Add($context)) { throw "Duplicate context target: $context." }
        $shape = Get-ContextPromptShape $context $sequenceLength
        if (-not $effectivePrompts.Add($shape.repetitions)) {
            throw "Context target $context generates the same exact workload as an earlier target. Choose more widely spaced targets."
        }
    }
    $concurrencyLevels = [System.Collections.Generic.HashSet[int]]::new()
    foreach ($level in $parallelism) {
        if ($level -lt 1 -or $level -gt 64) { throw 'Each concurrency level must be from 1 through 64.' }
        if (-not $concurrencyLevels.Add($level)) { throw "Duplicate concurrency level: $level." }
    }
}

function Get-FrozenPromptDigests([int[]]$contexts, [int]$outputLimit) {
    $sequenceLength = Get-ReferenceSequenceLength $outputLimit
    $digests = @{}
    foreach ($context in $contexts) {
        $prompt = New-ContextPrompt $context $sequenceLength
        $digests[$context] = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData(
            [Text.Encoding]::UTF8.GetBytes($prompt))).ToLowerInvariant()
    }
    return $digests
}

function Normalize-Endpoint([string]$value) {
    $trimmed = $value.Trim().TrimEnd('/')
    if ($trimmed.EndsWith('/v1/chat/completions', [StringComparison]::OrdinalIgnoreCase)) { return $trimmed }
    return $trimmed + '/v1/chat/completions'
}

# This is a conservative request-target comparison, never a proof of
# independent processes, residency or physical hardware.
function Get-EndpointPairingCode([string]$left, [string]$right) {
    $identities = [System.Collections.Generic.List[string]]::new()
    foreach ($endpoint in @($left, $right)) {
        $uri = $null
        if (-not [Uri]::TryCreate($endpoint, [UriKind]::Absolute, [ref]$uri) -or
            $uri.Scheme -notin @('http','https') -or -not $uri.IdnHost -or
            $uri.UserInfo -or $uri.Query -or $uri.Fragment) { return 'endpoint_identity_unverified' }

        $hostName = $uri.IdnHost.TrimEnd('.').ToLowerInvariant()
        $ip = $null
        if ([Net.IPAddress]::TryParse($hostName, [ref]$ip)) {
            if ($ip.IsIPv4MappedToIPv6) { $ip = $ip.MapToIPv4() }
            $hostName = if ([Net.IPAddress]::IsLoopback($ip)) { 'localhost' } else { $ip.ToString() }
        }
        # The script already recognizes the fixed chat suffix case-insensitively.
        # Keep any preceding routing path case-sensitive.
        $path = $uri.AbsolutePath
        $suffix = '/v1/chat/completions'
        if (-not $path.EndsWith($suffix, [StringComparison]::OrdinalIgnoreCase)) { return 'endpoint_identity_unverified' }
        $path = $path.Substring(0, $path.Length - $suffix.Length) + $suffix
        $identities.Add(($uri.Scheme, $hostName, $uri.Port, $path -join '|'))
    }
    if ($identities[0] -ceq $identities[1]) { return 'same_endpoint' }
    return 'distinct_endpoints_not_runtime_attestation'
}

# Leave a substantial margin for different tokenizers and a natural stop.
# The stop/usage/workload gates are the same; a small cap is not a request
# to keep generating until the server cuts the answer.
# This schedule is authoritative for both local review and actual dispatch.
# Materialize only each axis and the shared round list, not the Cartesian slots.
function New-CompetitiveInvocationSchedule(
    [int[]]$contexts, [int[]]$parallelism, [int]$outputLimit,
    [int]$warmupCount, [int]$measurementCount, [bool]$competitorRunsFirst
) {
    Assert-CompetitiveWorkloadSchedule $contexts $parallelism $outputLimit
    $digests = Get-FrozenPromptDigests $contexts $outputLimit
    $rounds = @(for ($trial = (1 - $warmupCount); $trial -le $measurementCount; $trial++) {
        if ($trial -le 0) { [pscustomobject]@{phase='warmup'; run=($warmupCount + $trial)} }
        else { [pscustomobject]@{phase='measurement'; run=$trial} }
    })
    $stackOrder = if ($competitorRunsFirst) { @('Competitor', 'PaRuX') } else { @('PaRuX', 'Competitor') }
    return [pscustomobject]@{
        stackOrder=$stackOrder; concurrency=@($parallelism); rounds=$rounds; promptDigests=$digests;
        prompts=@(foreach ($context in $contexts) {
            [pscustomobject]@{contextTargetTokens=$context;promptContentSha256=$digests[$context]}
        })
    }
}

$invocationSchedule = New-CompetitiveInvocationSchedule $ContextTargets $Concurrency $MaxOutputTokens `
    $WarmupRuns $RunsPerCell ([bool]$CompetitorFirst)
$parux = Normalize-Endpoint $PaRuXEndpoint
$competitor = Normalize-Endpoint $CompetitorEndpoint
$stackOrder = $invocationSchedule.stackOrder
$frozenPromptDigests = $invocationSchedule.promptDigests

if ($ScheduleOnly) {
    $endpointPairingCode = Get-EndpointPairingCode $parux $competitor
    $requestsPerRoundAndStack = [long]($invocationSchedule.concurrency | Measure-Object -Sum).Sum *
        $invocationSchedule.prompts.Count
    $phaseCounts = @(
        foreach ($phase in @('warmup', 'measurement')) {
            $count = @($invocationSchedule.rounds | Where-Object { $_.phase -ceq $phase }).Count
            [pscustomobject]@{
                phase=$phase; roundsPerCell=$count; requestsPerStack=($requestsPerRoundAndStack * $count);
                requestsAllStacks=($requestsPerRoundAndStack * $count * $stackOrder.Count)
            }
        }
    )
    # Only public synthetic workload digests and non-identifying scheduling parameters.
    # No transport, reported model, endpoint/credential value, prompt or artifact path.
    [pscustomobject]@{
        kind='planned_competitive_inference_schedule'; evidenceStatus='NOT RUN';
        note='Plan only. No requests were made. Distinct endpoint targets do not verify runtime independence, the model loaded, hardware or benchmark results.';
        endpointPairingCode=$endpointPairingCode; stackOrder=$stackOrder;
        manualGpuResidencyHandoff=$PauseBetweenStacks;
        benchmarkTimeoutSeconds=$TimeoutSeconds; maxOutputTokens=$MaxOutputTokens;
        concurrency=$invocationSchedule.concurrency; approximateContextSchedule=$invocationSchedule.prompts;
        cellsPerStack=($invocationSchedule.prompts.Count * $invocationSchedule.concurrency.Count);
        phases=$phaseCounts;
        totalPlannedRequests=([long]($phaseCounts | Measure-Object -Property requestsAllStacks -Sum).Sum)
    } | ConvertTo-Json -Depth 6
    return
}

# External HTTP benchmark. PaRuX does not load competitor code. The OpenAI-compatible endpoints
# receive the same prompt and sampling settings with their respective model IDs. A completed HTTP response is not
# automatically comparable: winner metrics require visible output, a non-length finish reason,
# exact OpenAI usage, attestation of the requested model ID in the same response,
# and no hidden-reasoning ambiguity. Missing evidence is INCONCLUSIVE, never
# estimated as characters/4 and never allowed to promote a winner.
if (-not ('PaRuXCompetitiveHttpBench' -as [type])) {
    # Keep PowerShell's matching reference assemblies. Replacing them with
    # loaded implementation binaries can fail on a fresh PowerShell process.
    Add-Type -Language CSharp -TypeDefinition @'
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public sealed class PaRuXBenchResult
{
    public string PromptContentSha256 { get; set; }
    public string ClientBatchId { get; set; }
    public long ClientBatchElapsedTicks { get; set; }
    public long? ClientDispatchOffsetTicks { get; set; }
    public long? ClientLastVisibleOffsetTicks { get; set; }
    public bool Success { get; set; }
    public bool Comparable { get; set; }
    public string Error { get; set; }
    public string InconclusiveReason { get; set; }
    public string FinishReason { get; set; }
    public bool ReasoningObserved { get; set; }
    public int ReasoningTokens { get; set; }
    public double TtftMs { get; set; }
    public double LastVisibleMs { get; set; }
    public bool VisibleTimingComplete { get; set; }
    public string ResponseModelEvidence { get; set; }
    public bool ExactVisibleOutput { get; set; }
    public int? VerifiedFirstVisiblePrefixUtf8Bytes { get; set; }
    public double WinnerFirstVisibleMs { get; set; }
    public int WinnerPromptTokens { get; set; }
    public int? WinnerCachedPromptTokens { get; set; }
    public int WinnerCompletionTokens { get; set; }
    public string WinnerFinishReason { get; set; }
    public double EndToEndMs { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int OutputCharacters { get; set; }
    public string TokenSource { get; set; }
}

// The witness covers the decoded UTF-8 bytes of the one scheduled user message,
// not JSON escapes, other request members, provider tokenization, or server execution.
public sealed class PaRuXBenchmarkRequest
{
    internal string Body { get; }
    public string PromptContentSha256 { get; }

    private PaRuXBenchmarkRequest(string body, string digest)
    {
        Body = body;
        PromptContentSha256 = digest;
    }

    private static bool HasExactProperties(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        int seen = 0;
        foreach (var member in element.EnumerateObject())
        {
            int index = Array.IndexOf(names, member.Name);
            if (index < 0 || (seen & (1 << index)) != 0) return false;
            seen |= 1 << index;
        }
        return seen == (1 << names.Length) - 1;
    }

    public static PaRuXBenchmarkRequest PrepareScheduled(string body, string frozenFixturePrompt,
        string expectedDigest, string model, int outputLimit)
    {
        using (var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 5 }))
        {
            var root = document.RootElement;
            if (!HasExactProperties(root, "model", "stream", "stream_options", "temperature", "max_tokens", "messages")
                || root.GetProperty("model").ValueKind != JsonValueKind.String
                || !string.Equals(root.GetProperty("model").GetString(), model, StringComparison.Ordinal)
                || root.GetProperty("stream").ValueKind != JsonValueKind.True
                || root.GetProperty("temperature").ValueKind != JsonValueKind.Number
                || root.GetProperty("temperature").GetDouble() != 0
                || root.GetProperty("max_tokens").ValueKind != JsonValueKind.Number
                || !root.GetProperty("max_tokens").TryGetInt32(out int limit) || limit != outputLimit)
                throw InvalidScope();
            var options = root.GetProperty("stream_options");
            var messages = root.GetProperty("messages");
            if (!HasExactProperties(options, "include_usage") || options.GetProperty("include_usage").ValueKind != JsonValueKind.True
                || messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() != 1
                || !HasExactProperties(messages[0], "role", "content")
                || messages[0].GetProperty("role").ValueKind != JsonValueKind.String
                || messages[0].GetProperty("role").GetString() != "user"
                || messages[0].GetProperty("content").ValueKind != JsonValueKind.String)
                throw InvalidScope();
            string actualPrompt = messages[0].GetProperty("content").GetString();
            // The caller supplies only the built-in synthetic schedule. Never hash
            // unrelated/malformed content as a substitute for its exact fixture.
            if (string.IsNullOrEmpty(actualPrompt) || !string.Equals(actualPrompt, frozenFixturePrompt, StringComparison.Ordinal))
                throw InvalidScope();
            string digest = Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(actualPrompt))).ToLowerInvariant();
            if (!string.Equals(digest, expectedDigest, StringComparison.Ordinal))
                throw InvalidScope();
            return new PaRuXBenchmarkRequest(body, digest);
        }
    }

    private static InvalidDataException InvalidScope() =>
        new InvalidDataException("The generated benchmark request does not match the frozen fixture schedule.");
}

// A standard dispatched SSE message may span several data fields. Only an
// unambiguous string in the selected choice's delta.content is timed.
internal sealed class PaRuXVisibleFrameClock
{
    private const int MaximumEventCharacters = 128 * 1024;
    private readonly StringBuilder pending = new StringBuilder();
    private bool hasData;
    private bool overflow;
    private bool ambiguous;
    private string eventName = string.Empty;
    private bool finished;
    private bool done;
    private bool reportedUsage;
    private bool replyWithoutId;
    private string replyId;
    private string usageId;
    private string observedModel;
    private readonly string expectedModel;
    private bool matchedModelEvidence;
    private bool modelConflict;
    private readonly string expectedOutput;
    private int outputOffset;
    private int? firstVisiblePrefixUtf8Bytes;
    private bool outputMismatch;
    public PaRuXVisibleFrameClock(string expectedModel) : this(expectedModel, null) { }
    public PaRuXVisibleFrameClock(string expectedModel, string expectedOutput)
    {
        this.expectedModel = expectedModel;
        this.expectedOutput = expectedOutput;
    }
    public bool ExactVisibleOutput => expectedOutput != null && !outputMismatch && outputOffset == expectedOutput.Length;
    public string ModelEvidence => modelConflict ? "mismatch"
        : matchedModelEvidence ? "matched" : "missing";
    public int PromptTokens { get; private set; }
    public int? CachedPromptTokens { get; private set; }
    public int CompletionTokens { get; private set; }
    public string FinishReason => finished ? "stop" : null;
    public bool CanCertifyWinner => Complete && finished && reportedUsage && ModelEvidence == "matched" &&
        (expectedOutput == null || ExactVisibleOutput) &&
        ((replyId == null && usageId == null) || (!replyWithoutId && replyId != null && replyId == usageId));
    public int? VerifiedFirstVisiblePrefixUtf8Bytes => CanCertifyWinner && ExactVisibleOutput
        ? firstVisiblePrefixUtf8Bytes : null;
    public long FirstTicks { get; private set; } = -1;
    public long LastTicks { get; private set; } = -1;
    public bool Complete => !ambiguous && (!hasData || !(IsStandardEvent || IsErrorEvent));
    private bool IsStandardEvent => eventName.Length == 0 || eventName == "message";
    private bool IsErrorEvent => string.Equals(eventName, "error", StringComparison.OrdinalIgnoreCase);

    public void ObserveLine(string line, long elapsedTicks)
    {
        if (line.Length == 0)
        {
            // A provider can report failure as a named event rather than as
            // a JSON error in a message. Never certify it, even after DONE,
            // and never use its payload for answer timing or usage.
            if (hasData && IsErrorEvent) ambiguous = true;
            else if (hasData && IsStandardEvent)
            {
                if (overflow) ambiguous = true;
                else if (IsVisible(pending.ToString()))
                {
                    if (FirstTicks < 0)
                    {
                        FirstTicks = elapsedTicks;
                        // The decoder has matched this event's actual visible
                        // text against the expected prefix, without keeping it.
                        // A whole answer in the first event has no decode span.
                        if (!ambiguous && expectedOutput != null && !outputMismatch
                            && outputOffset > 0 && outputOffset < expectedOutput.Length)
                            firstVisiblePrefixUtf8Bytes = Encoding.UTF8.GetByteCount(expectedOutput.AsSpan(0, outputOffset));
                    }
                    LastTicks = elapsedTicks;
                }
            }
            pending.Clear();
            hasData = overflow = false;
            eventName = string.Empty;
            return;
        }

        int colon = line.IndexOf(':');
        string field = colon < 0 ? line : line.Substring(0, colon);
        if (field != "event" && field != "data") return;
        int offset = colon < 0 ? line.Length : colon + 1;
        if (offset < line.Length && line[offset] == ' ') offset++;
        int length = line.Length - offset;
        if (field == "event")
        {
            eventName = length <= 7 ? line.Substring(offset) : "#non-message";
            return;
        }
        int newline = hasData ? 1 : 0;
        hasData = true;
        if (overflow || length > MaximumEventCharacters - pending.Length - newline)
        {
            overflow = true;
            return;
        }
        if (newline != 0) pending.Append('\n');
        pending.Append(line, offset, length);
    }

    private bool IsVisible(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;
        if (payload == "[DONE]")
        {
            if (done || !finished || !reportedUsage) return Unconfirm();
            done = true;
            return false;
        }
        if (done) return Unconfirm();
        try
        {
            using (var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 }))
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !TryMember(root, "choices", out var choices)
                    || !TryMember(root, "usage", out var usage) || !TryMember(root, "id", out var id)
                    || !TryMember(root, "model", out var model)
                    || !TryMember(root, "error", out var error) || !Absent(error))
                    return Unconfirm();
                if (choices.ValueKind == JsonValueKind.Undefined) return Absent(usage) ? false : Unconfirm();
                if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 1) return Unconfirm();
                if (choices.GetArrayLength() == 0)
                    return Absent(usage) ? false : CertifyUsage(usage, id, model);
                if (finished || !ObserveIdentity(id, model, isUsage: false)) return Unconfirm();
                JsonElement choice = choices[0];
                if (choice.ValueKind != JsonValueKind.Object || !TryMember(choice, "index", out var index)
                    || (index.ValueKind != JsonValueKind.Undefined
                        && (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int ordinal) || ordinal != 0))
                    || !TryMember(choice, "delta", out var delta) || !TryMember(choice, "finish_reason", out var finish))
                    return Unconfirm();
                // Known nonstream Chat and legacy Completion answers cannot
                // corroborate a single streamed delta. Still observe the delta
                // for diagnostics, but never certify this response for scoring.
                if (!TryMember(choice, "message", out var alternateMessage) || !Absent(alternateMessage)
                    || !TryMember(choice, "text", out var alternateText) || !Absent(alternateText))
                    ambiguous = true;
                if (!Absent(finish))
                {
                    if (finish.ValueKind != JsonValueKind.String || finish.GetString() != "stop") return Unconfirm();
                    finished = true;
                    AttestModel(model);
                }
                if (!Absent(usage)) CertifyUsage(usage, id, model);
                if (Absent(delta)) return false;
                if (delta.ValueKind != JsonValueKind.Object || !TryMember(delta, "content", out var content)
                    || !TryMember(delta, "role", out var role)
                    || (role.ValueKind != JsonValueKind.Undefined && role.ValueKind != JsonValueKind.Null
                        && (role.ValueKind != JsonValueKind.String || role.GetString() != "assistant")))
                    return Unconfirm();
                foreach (string hidden in HiddenFields)
                {
                    if (!TryMember(delta, hidden, out var value)) return Unconfirm();
                    if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined
                        || (value.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(value.GetString()))
                        || (hidden == "tool_calls" && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0))
                        continue;
                    return Unconfirm();
                }
                if (content.ValueKind == JsonValueKind.Undefined || content.ValueKind == JsonValueKind.Null) return false;
                if (content.ValueKind != JsonValueKind.String) return Unconfirm();
                string visible = content.GetString();
                if (string.IsNullOrEmpty(visible)) return false;
                // Compare without retaining provider text. Chunking itself may vary;
                // the complete decoded text must equal the finite reference answer.
                if (expectedOutput != null && !outputMismatch)
                {
                    if (visible.Length > expectedOutput.Length - outputOffset ||
                        string.CompareOrdinal(expectedOutput, outputOffset, visible, 0, visible.Length) != 0)
                        outputMismatch = true;
                    else
                        outputOffset += visible.Length;
                }
                AttestModel(model);
                return true;
            }
        }
        catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException)
        {
            return Unconfirm();
        }
    }

    private bool CertifyUsage(JsonElement usage, JsonElement id, JsonElement model)
    {
        if (!finished || reportedUsage || !ObserveIdentity(id, model, isUsage: true)
            || usage.ValueKind != JsonValueKind.Object || !ReadCount(usage, "prompt_tokens", out int prompt)
            || !ReadCount(usage, "completion_tokens", out int completion) || !ReadCount(usage, "total_tokens", out int total)
            || prompt <= 0 || completion <= 1 || (long)prompt + completion != total
            || !TryMember(usage, "completion_tokens_details", out var details)
            || !OnlyComparableCompletionCounts(usage)
            || (!Absent(details) && (details.ValueKind != JsonValueKind.Object || !OnlyComparableCompletionCounts(details))))
            return Unconfirm();

        reportedUsage = true;
        AttestModel(model);
        PromptTokens = prompt;
        CachedPromptTokens = TryMember(usage, "prompt_tokens_details", out var promptDetails)
            && promptDetails.ValueKind == JsonValueKind.Object
            && ReadCount(promptDetails, "cached_tokens", out int cached) && cached >= 0 && cached <= prompt
            ? cached : (int?)null;
        CompletionTokens = completion;
        return false; // Usage is never visible text.
    }

    // The visible timing interval cannot price a mixed completion. Even
    // accepted predictions can appear in visible output; a nonzero count is
    // excluded from this comparison, never subtracted from provider usage.
    private static bool OnlyComparableCompletionCounts(JsonElement container)
    {
        foreach (string name in NonComparableCompletionCounts)
        {
            if (!TryMember(container, name, out var member)
                || (!Absent(member) && (member.ValueKind != JsonValueKind.Number
                    || !member.TryGetInt32(out int count) || count != 0)))
                return false;
        }
        return true;
    }

    private static readonly string[] NonComparableCompletionCounts =
        { "reasoning_tokens", "audio_tokens", "accepted_prediction_tokens", "rejected_prediction_tokens" };

    private static bool ReadCount(JsonElement container, string name, out int count)
    {
        count = 0;
        return TryMember(container, name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out count);
    }

    private bool ObserveIdentity(JsonElement id, JsonElement model, bool isUsage)
    {
        if (model.ValueKind != JsonValueKind.Undefined)
        {
            string modelId = ReadIdentity(model);
            if (modelId == null || (observedModel != null && observedModel != modelId))
            {
                modelConflict = true;
                return false;
            }
            if (modelId != expectedModel) modelConflict = true;
            observedModel = modelId;
        }
        if (id.ValueKind == JsonValueKind.Undefined)
        {
            if (!isUsage) replyWithoutId = true;
            return true;
        }
        string completionId = ReadIdentity(id);
        if (completionId == null) return false;
        if (isUsage) usageId = completionId;
        else
        {
            if (replyId != null && replyId != completionId) return false;
            replyId = completionId;
        }
        return true;
    }

    // A matching model name in unrelated metadata or role-only scaffolding
    // cannot stand in for the selected answer or its validated usage.
    private void AttestModel(JsonElement model)
    {
        if (model.ValueKind == JsonValueKind.String && !modelConflict
            && string.Equals(model.GetString(), expectedModel, StringComparison.Ordinal))
            matchedModelEvidence = true;
    }

    private static string ReadIdentity(JsonElement member)
    {
        if (member.ValueKind != JsonValueKind.String) return null;
        string value = member.GetString();
        return value != null && value.Length > 0 && value.Length <= 256
            && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? value : null;
    }

    private static bool Absent(JsonElement member) =>
        member.ValueKind == JsonValueKind.Null || member.ValueKind == JsonValueKind.Undefined;

    private static readonly string[] HiddenFields =
        { "reasoning_content", "reasoning", "thinking", "tool_calls", "function_call", "refusal", "audio" };

    private bool Unconfirm()
    {
        ambiguous = true;
        return false;
    }

    private static bool TryMember(JsonElement element, string name, out JsonElement value)
    {
        value = default(JsonElement);
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (value.ValueKind != JsonValueKind.Undefined || !property.NameEquals(name)) return false;
            value = property.Value;
        }
        return true;
    }
}

public static class PaRuXCompetitiveHttpBench
{
    // This bounded synthetic workload requests at most 4096 output tokens.
    // A generous fixed allowance includes framing, usage and diagnostic bytes,
    // while capping unterminated lines and the retained stream at high concurrency.
    private const int MaximumResponseBytes = 4 * 1024 * 1024;

    private sealed class ResponseBudgetExceeded : IOException { }

    private sealed class ResponseBudgetStream : Stream
    {
        private readonly Stream input;
        private int remaining = MaximumResponseBytes;

        public ResponseBudgetStream(Stream input) => this.input = input;
        public int BytesRead => MaximumResponseBytes - remaining;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Account(int count)
        {
            if (count > remaining) throw new ResponseBudgetExceeded();
            remaining -= count;
            return count;
        }

        // At the limit one additional byte distinguishes exact EOF from a
        // truncated prefix. Never let the decoder observe that extra byte.
        public override int Read(byte[] buffer, int offset, int count) =>
            Account(input.Read(buffer, offset, Math.Min(count, remaining + 1)));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            Account(await input.ReadAsync(buffer.Slice(0, Math.Min(buffer.Length, remaining + 1)), token)
                .ConfigureAwait(false));
    }

    private static readonly Regex PromptTokens = new Regex("\\\"prompt_tokens\\\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
    private static readonly Regex CompletionTokens = new Regex("\\\"completion_tokens\\\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
    private static readonly Regex ReasoningTokens = new Regex("\\\"reasoning_tokens\\\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
    private static readonly Regex VisibleContent = new Regex("\\\"content\\\"\\s*:\\s*\\\"((?:\\\\.|[^\\\"])*)\\\"", RegexOptions.Compiled);
    private static readonly Regex ReasoningContent = new Regex("\\\"(?:reasoning_content|reasoning|thinking)\\\"\\s*:\\s*\\\"((?:\\\\.|[^\\\"])*)\\\"", RegexOptions.Compiled);
    private static readonly Regex FinishReason = new Regex("\\\"finish_reason\\\"\\s*:\\s*\\\"([^\\\"]+)\\\"", RegexOptions.Compiled);

    // Distinct configured targets cannot certify independence if requests are
    // silently forwarded to an unreviewed alias. Keep redirects out of evidence.
    internal static HttpClientHandler CreateDirectHandler() =>
        new HttpClientHandler { AllowAutoRedirect = false };

    public static PaRuXBenchResult[] RunMany(string endpoint, string authHeader, string token, PaRuXBenchmarkRequest prepared, int concurrency, int timeoutSeconds, int requestedPromptTokens, string expectedModel, string expectedOutput)
    {
        using (var client = new HttpClient(CreateDirectHandler()))
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            if (!string.IsNullOrWhiteSpace(token))
            {
                if (string.Equals(authHeader, "Authorization", StringComparison.OrdinalIgnoreCase))
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
                else
                    client.DefaultRequestHeaders.TryAddWithoutValidation(authHeader.Trim(), token.Trim());
            }
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            return RunPrepared(client, endpoint, prepared, concurrency, timeoutSeconds,
                requestedPromptTokens, expectedModel, expectedOutput);
        }
    }

    internal static PaRuXBenchResult[] RunPrepared(HttpClient client, string endpoint, PaRuXBenchmarkRequest prepared,
        int concurrency, int timeoutSeconds, int requestedPromptTokens, string expectedModel, string expectedOutput)
    {
        string batchId = Guid.NewGuid().ToString("N");
        long batchOrigin = Stopwatch.GetTimestamp();
        Task<PaRuXBenchResult>[] tasks = Enumerable.Range(0, concurrency)
            .Select(_ => RunOne(client, endpoint, prepared.Body, timeoutSeconds, requestedPromptTokens,
                expectedModel, expectedOutput, batchOrigin)).ToArray();
        PaRuXBenchResult[] rows = Task.WhenAll(tasks).GetAwaiter().GetResult();
        long batchElapsed = Stopwatch.GetTimestamp() - batchOrigin;
        foreach (var row in rows)
        {
            row.PromptContentSha256 = prepared.PromptContentSha256;
            row.ClientBatchId = batchId;
            row.ClientBatchElapsedTicks = batchElapsed;
        }
        return rows;
    }

    private static bool TryReadDiagnosticCount(Regex pattern, string evidence, out int count, out bool observed)
    {
        Match match = pattern.Matches(evidence).Cast<Match>().LastOrDefault();
        count = 0;
        observed = match != null && match.Success;
        if (!observed) return false;
        Group number = match.Groups[1];
        // The loose regex can find a prefix inside an oversized or fractional
        // JSON number. Do not record that prefix as a complete integer.
        int next = number.Index + number.Length;
        while (next < evidence.Length && char.IsWhiteSpace(evidence[next])) next++;
        if (next < evidence.Length && evidence[next] != ',' && evidence[next] != '}') return false;
        return int.TryParse(number.ValueSpan, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out count);
    }

    private static async Task<PaRuXBenchResult> RunOne(HttpClient client, string endpoint, string body, int timeoutSeconds, int requestedPromptTokens, string expectedModel, string expectedOutput, long batchOrigin)
    {
        var result = new PaRuXBenchResult {
            PromptTokens = 0,
            CompletionTokens = 0,
            ReasoningTokens = 0,
            TokenSource = "unavailable",
            ResponseModelEvidence = "missing",
            InconclusiveReason = "request did not complete"
        };
        var visibleFrames = new PaRuXVisibleFrameClock(expectedModel, expectedOutput);
        long rawFirstVisibleTicks = -1;
        long requestOrigin = Stopwatch.GetTimestamp();
        var raw = new StringBuilder();
        int outputCharacters = 0;
        bool reasoningObserved = false;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
                {
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    result.ClientDispatchOffsetTicks = Stopwatch.GetTimestamp() - batchOrigin;
                    using (HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
                    {
                        int statusCode = (int)response.StatusCode;
                        if (statusCode >= 300 && statusCode <= 399)
                        {
                            // Do not read a redirect body or disclose the unreviewed Location.
                            result.InconclusiveReason = "configured benchmark target returned a redirect; no alternate target was contacted";
                            result.Error = "HTTP " + statusCode + ": benchmark redirect not followed";
                            result.EndToEndMs = Stopwatch.GetElapsedTime(requestOrigin).TotalMilliseconds;
                            return result;
                        }
                        if (!response.IsSuccessStatusCode)
                        {
                            // The status already disqualifies this request. Do not consume an
                            // unbounded error body after response headers or include it in evidence.
                            result.InconclusiveReason = "configured benchmark target returned an HTTP error";
                            result.Error = "HTTP " + statusCode + ": benchmark request failed";
                            result.EndToEndMs = Stopwatch.GetElapsedTime(requestOrigin).TotalMilliseconds;
                            return result;
                        }

                        if (response.StatusCode != System.Net.HttpStatusCode.OK
                            || response.Content.Headers.Contains("Content-Range"))
                        {
                            // A syntactically complete receipt from a partial response does
                            // not attest the complete result of the requested inference.
                            result.InconclusiveReason = "configured benchmark target did not return a whole HTTP 200 response";
                            result.Error = "HTTP " + statusCode + ": benchmark response was not a whole result";
                            result.EndToEndMs = Stopwatch.GetElapsedTime(requestOrigin).TotalMilliseconds;
                            return result;
                        }

                        // A whole response can still be a non-streaming representation.
                        // Inspect the raw values so duplicate declarations cannot collapse
                        // into one plausible Content-Type.
                        if (!response.Content.Headers.NonValidated.TryGetValues("Content-Type", out var mediaTypes)
                            || mediaTypes.Count != 1
                            || !MediaTypeHeaderValue.TryParse(mediaTypes.Single(), out var mediaType)
                            || !string.Equals(mediaType.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                        {
                            result.InconclusiveReason = "configured benchmark target did not declare one event-stream response";
                            result.Error = "HTTP 200: benchmark response was not a declared event stream";
                            result.EndToEndMs = Stopwatch.GetElapsedTime(requestOrigin).TotalMilliseconds;
                            return result;
                        }

                        long? declaredLength = null;
                        if (response.Content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths))
                        {
                            if (lengths.Count != 1 || !long.TryParse(lengths.Single(),
                                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                                out long length))
                                throw new InvalidDataException("Invalid benchmark response length.");
                            declaredLength = length;
                        }
                        if (declaredLength > MaximumResponseBytes)
                            throw new ResponseBudgetExceeded();

                        // Allow an optional UTF-8 preamble, but never switch encodings
                        // or repair invalid bytes that could corrupt benchmark evidence.
                        using (Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token)
                            .WaitAsync(timeout.Token).ConfigureAwait(false))
                        using (var bounded = new ResponseBudgetStream(stream))
                        using (var reader = new StreamReader(bounded,
                            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
                            detectEncodingFromByteOrderMarks: false))
                        {
                            while (true)
                            {
                                timeout.Token.ThrowIfCancellationRequested();
                                // A provider can stall before the next newline; use the same
                                // deadline without retaining one delay task for every frame.
                                string line = await reader.ReadLineAsync(timeout.Token).AsTask()
                                    .WaitAsync(timeout.Token).ConfigureAwait(false);
                                timeout.Token.ThrowIfCancellationRequested();
                                if (line == null) break;
                                visibleFrames.ObserveLine(line, Stopwatch.GetTimestamp() - requestOrigin);
                                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                                string data = line.Substring(5).Trim();
                                if (data.Length == 0 || data == "[DONE]") continue;
                                raw.Append(data).Append('\n');

                                foreach (Match fragment in VisibleContent.Matches(data))
                                {
                                    string value = fragment.Groups[1].Value;
                                    if (value.Length == 0) continue;
                                    if (rawFirstVisibleTicks < 0) rawFirstVisibleTicks = Stopwatch.GetTimestamp() - requestOrigin;
                                    outputCharacters += value.Length;
                                }
                                foreach (Match fragment in ReasoningContent.Matches(data))
                                {
                                    if (fragment.Groups[1].Value.Length > 0) reasoningObserved = true;
                                }
                            }
                            if (declaredLength.HasValue && declaredLength.Value != bounded.BytesRead)
                                throw new InvalidDataException("Benchmark response length did not match the body.");
                        }
                    }
                }

                result.Success = true;
                result.EndToEndMs = Stopwatch.GetElapsedTime(requestOrigin).TotalMilliseconds;
                result.TtftMs = rawFirstVisibleTicks >= 0
                    ? 1000.0 * rawFirstVisibleTicks / Stopwatch.Frequency
                    : 0;
                result.WinnerFirstVisibleMs = visibleFrames.FirstTicks >= 0
                    ? 1000.0 * visibleFrames.FirstTicks / Stopwatch.Frequency
                    : 0;
                result.LastVisibleMs = visibleFrames.LastTicks >= 0
                    ? 1000.0 * visibleFrames.LastTicks / Stopwatch.Frequency
                    : 0;
                result.VisibleTimingComplete = visibleFrames.CanCertifyWinner;
                result.ResponseModelEvidence = visibleFrames.ModelEvidence;
                result.ExactVisibleOutput = visibleFrames.ExactVisibleOutput;
                result.VerifiedFirstVisiblePrefixUtf8Bytes = visibleFrames.VerifiedFirstVisiblePrefixUtf8Bytes;
                if (result.VisibleTimingComplete)
                {
                    if (visibleFrames.LastTicks >= 0)
                        result.ClientLastVisibleOffsetTicks = requestOrigin - batchOrigin + visibleFrames.LastTicks;
                    result.WinnerPromptTokens = visibleFrames.PromptTokens;
                    result.WinnerCachedPromptTokens = visibleFrames.CachedPromptTokens;
                    result.WinnerCompletionTokens = visibleFrames.CompletionTokens;
                    result.WinnerFinishReason = visibleFrames.FinishReason;
                }
                result.OutputCharacters = outputCharacters;
                result.ReasoningObserved = reasoningObserved;

                bool unreadableDiagnosticReasoning = false;
                if (result.VisibleTimingComplete)
                {
                    // A strict same-stream receipt already supplies these fields.
                    // Extension events and unrelated JSON members must never
                    // overwrite its counts or timing via the loose diagnostics.
                    result.TtftMs = result.WinnerFirstVisibleMs;
                    result.FinishReason = result.WinnerFinishReason;
                    result.PromptTokens = result.WinnerPromptTokens;
                    result.CompletionTokens = result.WinnerCompletionTokens;
                    result.TokenSource = "openai-usage";
                    result.ReasoningObserved = false;
                    if (result.ExactVisibleOutput)
                        result.OutputCharacters = expectedOutput.Length;
                }
                else
                {
                    // Retain legacy diagnostics, not winner evidence. A value
                    // outside the existing counter domain remains unavailable.
                    string evidence = raw.ToString();
                    Match finish = FinishReason.Matches(evidence).Cast<Match>().LastOrDefault();
                    if (finish != null && finish.Success)
                        result.FinishReason = finish.Groups[1].Value;
                    if (TryReadDiagnosticCount(ReasoningTokens, evidence, out int reasoning, out bool observedReasoning))
                        result.ReasoningTokens = reasoning;
                    else
                        unreadableDiagnosticReasoning = observedReasoning;
                    if (TryReadDiagnosticCount(PromptTokens, evidence, out int prompt, out _)
                        && TryReadDiagnosticCount(CompletionTokens, evidence, out int completion, out _))
                    {
                        result.PromptTokens = prompt;
                        result.CompletionTokens = completion;
                        result.TokenSource = "openai-usage";
                    }
                }

                if (result.OutputCharacters <= 0)
                    result.InconclusiveReason = "no visible content delta was observed";
                else if (string.IsNullOrWhiteSpace(result.FinishReason))
                    result.InconclusiveReason = "finish_reason was not observed";
                else if (string.Equals(result.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
                    result.InconclusiveReason = "finish_reason=length; output was budget-truncated";
                else if (!string.Equals(result.TokenSource, "openai-usage", StringComparison.Ordinal))
                    result.InconclusiveReason = "exact token usage was not reported";
                else if (unreadableDiagnosticReasoning)
                    result.InconclusiveReason = "legacy reasoning token count was outside the diagnostic range";
                else if (result.ReasoningObserved || result.ReasoningTokens > 0)
                    result.InconclusiveReason = "hidden reasoning was observed; visible decode interval is not comparable to total completion usage";
                else if (result.CompletionTokens <= 1)
                    result.InconclusiveReason = "too few exact completion tokens for decode-rate measurement";
                else
                {
                    result.Comparable = true;
                    result.InconclusiveReason = null;
                }
                return result;
            }
            catch (ResponseBudgetExceeded)
            {
                result.InconclusiveReason = "configured benchmark target exceeded the response byte budget";
                result.Error = "Benchmark response exceeded " + MaximumResponseBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes.";
            }
            catch (OperationCanceledException)
            {
                result.Error = "Timed out/cancelled after " + timeoutSeconds + " seconds.";
            }
            catch (Exception ex)
            {
                result.Error = ex.GetType().Name + ": " + ex.Message;
            }
        }
        result.EndToEndMs = Stopwatch.GetElapsedTime(requestOrigin).TotalMilliseconds;
        return result;
    }
}
'@
}


function New-RequestBody([string]$model, [string]$prompt) {
    return (@{
        model = $model; stream = $true; stream_options = @{ include_usage = $true };
        temperature = 0; max_tokens = $MaxOutputTokens;
        messages = @(@{ role = 'user'; content = $prompt })
    } | ConvertTo-Json -Depth 8 -Compress)
}

function Percentile([double[]]$values, [double]$p, [switch]$Unrounded) {
    $data = @($values | Sort-Object)
    if ($data.Count -eq 0) { return $null }
    if ($data.Count -eq 1) { $value = $data[0] }
    else {
        $pos = ([Math]::Max(0,[Math]::Min(100,$p))/100.0)*($data.Count-1)
        $lo=[int][Math]::Floor($pos); $hi=[int][Math]::Ceiling($pos)
        $value = if ($lo -eq $hi) { $data[$lo] } else { $data[$lo]+(($data[$hi]-$data[$lo])*($pos-$lo)) }
    }
    if ($Unrounded) { return $value }
    return [Math]::Round($value,3)
}
function Mean([double[]]$values, [switch]$Unrounded) {
    if ($values.Count -eq 0) { return $null }
    $value = ($values | Measure-Object -Average).Average
    if ($Unrounded) { return $value }
    return [Math]::Round($value,3)
}

# [Math]::Round has no overload for every numeric type PowerShell may hand it, and the resulting
# "Argument types do not match" surfaced attributed to the function's closing line, hiding which
# measurement produced it. Round through a double, and let a missing measurement stay missing.
function Round3($value) {
    if ($null -eq $value) { return $null }
    return [Math]::Round([double]$value, 3)
}

# Reported completion tokens divided by the observed visible span is a client-side
# proxy. A buffered/single-frame reply has no after-first-frame span; EOF and any
# terminal usage trailer are separate observations, never a replacement interval.
function Get-ObservedVisibleDecodeTps($firstMs, $lastMs, $endMs, $completionTokens) {
    if ($null -eq $firstMs -or $null -eq $lastMs -or $null -eq $endMs -or $completionTokens -le 1) { return $null }
    if ([double]::IsNaN($firstMs) -or [double]::IsNaN($lastMs) -or [double]::IsNaN($endMs) -or
        [double]::IsInfinity($firstMs) -or [double]::IsInfinity($lastMs) -or [double]::IsInfinity($endMs) -or
        $firstMs -le 0 -or $lastMs -le $firstMs -or $endMs -lt $lastMs) { return $null }
    $rate = ($completionTokens - 1) / (($lastMs - $firstMs) / 1000.0)
    if ([double]::IsInfinity($rate) -or $rate -le 0) { return $null }
    return $rate
}

function Get-WinnerBatchTps($completionTokens, $milliseconds) {
    if ($completionTokens -le 0 -or $null -eq $milliseconds -or $milliseconds -le 0 -or
        [double]::IsInfinity($milliseconds) -or [double]::IsNaN($milliseconds)) { return $null }
    $rate = $completionTokens / ($milliseconds / 1000.0)
    if ([double]::IsInfinity($rate) -or $rate -le 0) { return $null }
    return $rate
}

function Invoke-StackMatrix([string]$name,[string]$endpoint,[string]$authHeader,[string]$token,[string]$model) {
    $rows = New-Object System.Collections.Generic.List[object]
    $sequenceLength = Get-ReferenceSequenceLength $MaxOutputTokens
    $expectedOutput = Get-ReferenceVisibleOutput $sequenceLength
    foreach ($scheduledPrompt in $invocationSchedule.prompts) {
        $context = $scheduledPrompt.contextTargetTokens
        $prompt = New-ContextPrompt $context $sequenceLength
        $prepared = [PaRuXBenchmarkRequest]::PrepareScheduled(
            (New-RequestBody $model $prompt), $prompt, $scheduledPrompt.promptContentSha256, $model, $MaxOutputTokens)
        foreach ($c in $invocationSchedule.concurrency) {
            Write-Host ("{0}: context≈{1:N0}, concurrency={2}" -f $name,$context,$c)
            # Keep warmup requests as evidence, in a separate phase. A
            # requested but unverifiable warmup cannot certify this measured cell.
            foreach ($round in $invocationSchedule.rounds) {
                $phase = $round.phase
                $run = $round.run
                $batchWatch=[Diagnostics.Stopwatch]::StartNew()
                $results=[PaRuXCompetitiveHttpBench]::RunMany($endpoint,$authHeader,$token,$prepared,$c,$TimeoutSeconds,$context,$model,$expectedOutput)
                $batchWatch.Stop()
                # Keep the independent whole-request batch diagnostic even when
                # a response provides no usable visible-decode span.
                $comparable=@($results | Where-Object { $_.Success -and $_.Comparable })
                # Measure-Object over an empty set has no Sum to read under Set-StrictMode, and the
                # resulting terminating error killed the run before it could report the far more
                # useful fact underneath it: that no request in the cell was comparable, and why.
                $aggregateTokens = if ($comparable.Count -gt 0) {
                    ($comparable | Measure-Object -Property CompletionTokens -Sum).Sum
                } else { 0 }
                if ($comparable.Count -eq 0) {
                    $firstProblem = @($results | Where-Object { $_.Error }) | Select-Object -First 1
                    $detail = if ($firstProblem) { $firstProblem.Error } else { 'no error reported; responses were not comparable' }
                    Write-Host ("  [{0}] context≈{1} concurrency={2}: 0/{3} comparable - {4}" -f $name, $context, $c, $results.Count, $detail)
                }
                $aggregateTps=if($comparable.Count -eq $results.Count -and $batchWatch.Elapsed.TotalSeconds -gt 0){$aggregateTokens/$batchWatch.Elapsed.TotalSeconds}else{$null}
                $winnerBatchMs = $batchWatch.Elapsed.TotalMilliseconds
                $winnerBatchRows = @($results | Where-Object {
                    $_.Success -and $_.VisibleTimingComplete -and $null -ne $_.VerifiedFirstVisiblePrefixUtf8Bytes -and
                        $_.WinnerCompletionTokens -le $MaxOutputTokens -and $null -ne
                        (Get-ObservedVisibleDecodeTps $_.WinnerFirstVisibleMs $_.LastVisibleMs $_.EndToEndMs $_.WinnerCompletionTokens)
                })
                $winnerBatchTps = if ($winnerBatchRows.Count -eq $c -and $winnerBatchMs -gt 0) {
                    Get-WinnerBatchTps (($winnerBatchRows | Measure-Object -Property WinnerCompletionTokens -Sum).Sum) $winnerBatchMs
                } else { $null }
                for($i=0;$i -lt $results.Count;$i++){
                    $r=$results[$i]
                    $winnerDecode=if($r.Success -and $r.VisibleTimingComplete -and $null -ne $r.VerifiedFirstVisiblePrefixUtf8Bytes -and
                        $r.WinnerCompletionTokens -le $MaxOutputTokens){
                        Get-ObservedVisibleDecodeTps $r.WinnerFirstVisibleMs $r.LastVisibleMs $r.EndToEndMs $r.WinnerCompletionTokens
                    }else{$null}
                    # Preserve the old heuristic strictly as a diagnostic, never a winner input.
                    $rawDecode=if($r.Comparable){($r.CompletionTokens-1)/[Math]::Max(0.001,($r.EndToEndMs-$r.TtftMs)/1000.0)}else{$null}
                    # This remains a client-observed prompt/TTFT ratio, never a kernel prefill timer.
                    $effectivePrefill=if($r.Comparable -and $r.TtftMs -gt 0){$r.PromptTokens/($r.TtftMs/1000.0)}else{$null}
                    # One request that cannot be turned into a row must not destroy the whole matrix:
                    # the measurements already taken are still evidence, and the reason belongs in the
                    # output rather than in a terminating error with no request attached to it.
                    try {
                    $rows.Add([pscustomobject]@{
                        stack=$name; endpoint=$endpoint; model=$model; contextTargetTokens=$context;
                        promptCharacters=$prompt.Length; promptContentSha256=$r.PromptContentSha256; concurrency=$c; phase=$phase; run=$run; requestIndex=$i+1;
                        success=[bool]$r.Success; comparable=[bool]$r.Comparable; error=[string]$r.Error;
                        inconclusiveReason=if ($r.VisibleTimingComplete -and $r.WinnerCompletionTokens -gt $MaxOutputTokens) {
                            'reported completion usage exceeded the requested output token limit'
                        } elseif ($r.VisibleTimingComplete -and $null -eq $r.WinnerCachedPromptTokens) {
                            'exact prompt-cache usage was not reported on the verified usage receipt'
                        } elseif ($r.VisibleTimingComplete -and $null -eq $r.VerifiedFirstVisiblePrefixUtf8Bytes) {
                            'first nonterminal visible prefix was not verified'
                        } else { [string]$r.InconclusiveReason }; finishReason=[string]$r.FinishReason;
                        reasoningObserved=[bool]$r.ReasoningObserved; reasoningTokens=$r.ReasoningTokens;
                        outputCharacters=$r.OutputCharacters; ttftMs=if($r.TtftMs -gt 0){$r.TtftMs}else{$null};
                        lastVisibleMs=if($r.LastVisibleMs -gt 0){$r.LastVisibleMs}else{$null};
                        winnerComparable=$null -ne $winnerDecode -and $null -ne $winnerBatchTps -and $null -ne $r.WinnerCachedPromptTokens -and
                            $null -ne $r.VerifiedFirstVisiblePrefixUtf8Bytes;
                        responseModelEvidence=$r.ResponseModelEvidence; exactVisibleOutput=[bool]$r.ExactVisibleOutput;
                        firstVisiblePrefixUtf8Bytes=$r.VerifiedFirstVisiblePrefixUtf8Bytes;
                        clientBatchId=$r.ClientBatchId; clientBatchElapsedTicks=$r.ClientBatchElapsedTicks;
                        clientDispatchOffsetTicks=$r.ClientDispatchOffsetTicks; clientLastVisibleOffsetTicks=$r.ClientLastVisibleOffsetTicks;
                        winnerFinishReason=$r.WinnerFinishReason; winnerTtftMs=$r.WinnerFirstVisibleMs;
                        winnerPromptTokens=$r.WinnerPromptTokens; winnerCachedPromptTokens=$r.WinnerCachedPromptTokens; winnerCompletionTokens=$r.WinnerCompletionTokens;
                        winnerDecodeTps=Round3 $winnerDecode; winnerBatchMs=$winnerBatchMs; winnerBatchTps=Round3 $winnerBatchTps;
                        endToEndMs=$r.EndToEndMs; promptTokens=$r.PromptTokens;
                        completionTokens=$r.CompletionTokens; tokenSource=$r.TokenSource;
                        effectivePromptTokensPerSecond=Round3 $effectivePrefill;
                        decodeTokensPerSecond=Round3 $rawDecode;
                        aggregateBatchTokensPerSecond=Round3 $aggregateTps
                    })
                    }
                    catch {
                        Write-Host ("  [{0}] context≈{1} concurrency={2} request {3}: measurement recorded as unusable - {4}" `
                            -f $name,$context,$c,($i+1),$_.Exception.Message)
                        $rows.Add([pscustomobject]@{
                            stack=$name; endpoint=$endpoint; model=$model; contextTargetTokens=$context;
                            promptCharacters=$prompt.Length; promptContentSha256=$null; concurrency=$c; phase=$phase; run=$run; requestIndex=$i+1;
                            success=$false; comparable=$false; error=[string]$_.Exception.Message;
                            inconclusiveReason='row-construction-failed'; finishReason=''; reasoningObserved=$false;
                            reasoningTokens=$null; outputCharacters=$null; ttftMs=$null; lastVisibleMs=$null; endToEndMs=$null;
                            winnerComparable=$false; responseModelEvidence='missing'; exactVisibleOutput=$false; firstVisiblePrefixUtf8Bytes=$null;
                            clientBatchId=$null; clientBatchElapsedTicks=$null;
                            clientDispatchOffsetTicks=$null; clientLastVisibleOffsetTicks=$null;
                            winnerFinishReason=$null; winnerTtftMs=$null;
                            winnerPromptTokens=$null; winnerCachedPromptTokens=$null; winnerCompletionTokens=$null;
                            winnerDecodeTps=$null; winnerBatchMs=$null; winnerBatchTps=$null;
                            promptTokens=$null; completionTokens=$null; tokenSource='';
                            effectivePromptTokensPerSecond=$null; decodeTokensPerSecond=$null;
                            aggregateBatchTokensPerSecond=$null
                        })
                    }
                }
            }
        }
    }
    # $rows.ToArray(), not @($rows): wrapping the List in the array subexpression operator raised
    # "Argument types do not match" from the function's closing line, with no measurement attached
    # to it, which is a confusing way to lose a completed benchmark pass.
    return ,$rows.ToArray()
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
Write-Host '== External same-hardware competitive inference benchmark ==' -ForegroundColor Cyan
Write-Host 'No vendor value is imported. All numbers come from requests executed by this script.'
Write-Host 'For one-GPU fairness, only the stack currently being measured should have its model resident.'

$started=[DateTime]::UtcNow
$all=@()

# Name the stack that failed and where. An unqualified "Argument types do not match" with no stack
# attached to it was, in practice, indistinguishable from the benchmark simply not working.
function Invoke-StackMatrixChecked([string]$name,[string]$endpoint,[string]$authHeader,[string]$token,[string]$model) {
    try { return Invoke-StackMatrix $name $endpoint $authHeader $token $model }
    catch {
        Write-Host ("{0} stack failed: {1}" -f $name, $_.Exception.Message) -ForegroundColor Red
        Write-Host $_.ScriptStackTrace
        throw
    }
}

# Counterbalance a separate repeat on the same host without interleaving
# live stacks, changing either stack's workload, or doing the owner's handoff.
Write-Host ("Stack order: {0}, then {1}. Only the first stack should be resident at the start." -f $stackOrder[0], $stackOrder[1])
foreach ($stack in $stackOrder) {
    if ($stack -ceq 'PaRuX') {
        $all += Invoke-StackMatrixChecked 'PaRuX' $parux $PaRuXAuthHeader $PaRuXToken $PaRuXModel
    } else {
        $all += Invoke-StackMatrixChecked 'Competitor' $competitor $CompetitorAuthHeader $CompetitorToken $CompetitorModel
    }
    if ($PauseBetweenStacks -and $stack -ceq $stackOrder[0]) {
        Write-Host ''
        Write-Host ("{0} pass complete. Stop/unload {0} GPU inference, start/load {1} on the SAME machine/GPU/driver, then press Enter." -f
            $stackOrder[0], $stackOrder[1]) -ForegroundColor Yellow
        [void](Read-Host)
    }
}

# Reserve output names without replacement. Hash the exact stream bytes where
# requested, not another path read that could identify a different file.
function Write-CompetitiveEvidenceFile([string]$path, [scriptblock]$lines, [switch]$Hash) {
    $stream = [System.IO.File]::Open($path, [System.IO.FileMode]::CreateNew,
        [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::Read)
    try {
        $writer = [System.IO.StreamWriter]::new($stream, [System.Text.UTF8Encoding]::new($false), 4096, $true)
        try { & $lines | ForEach-Object { $writer.WriteLine([string]$_) } }
        finally { $writer.Dispose() }

        if ($Hash) {
            $stream.Position = 0
            return (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    finally { $stream.Dispose() }
}

# Persist the measured rows once, before pairing and report assembly. Separate
# same-second invocations remain independent, and a later error leaves the CSV.
$evidenceRunId = $started.ToString("yyyyMMdd'T'HHmmss'Z'", [System.Globalization.CultureInfo]::InvariantCulture) +
    '-' + [Guid]::NewGuid().ToString('N')
$rawCsvName = "competitive-inference-requests-$evidenceRunId.csv"
$csv = Join-Path $OutputDirectory $rawCsvName
$rawCsvSha256 = Write-CompetitiveEvidenceFile $csv { $all | ConvertTo-Csv -NoTypeInformation } -Hash
Write-Host "Per-request evidence: $csv"

# Mandatory cells are paired by their own exact scheduled round/request slots.
# Keep diagnostics for incomplete cells, but never award a win from a favorable subset.
function Test-PositiveFiniteMetric($value) {
    return $null -ne $value -and [double]$value -gt 0 -and
        -not [double]::IsInfinity([double]$value)
}

function New-PairingEvidenceIssue([string]$code, [string]$stack = '', $row = $null) {
    $result = [ordered]@{code=$code}
    if ($stack) { $result.stack = $stack }
    # Expose only ordinary scheduled positions, never copy provider data or a
    # raw diagnostic field as the explanation.
    if ($null -ne $row -and $row.run -is [int] -and $row.run -ge 1 -and $row.run -le 20 -and
        $row.requestIndex -is [int] -and $row.requestIndex -ge 1 -and $row.requestIndex -le 64) {
        $result.round = $row.run
        $result.requestIndex = $row.requestIndex
    }
    return [pscustomobject]$result
}

# One bounded first failure per phase. A null result is the exact same gate
# that previously returned true: no comparable shortcut or estimated counts.
function Test-FrozenPromptDigest($row, [string]$expectedDigest) {
    $claim = $row.PSObject.Properties['promptContentSha256']
    return $expectedDigest -cmatch '^[0-9a-f]{64}$' -and $null -ne $claim -and
        $claim.Value -is [string] -and $claim.Value -ceq $expectedDigest
}

function Test-FirstVisiblePrefix($row, [int]$expectedOutputBytes) {
    $claim = $row.PSObject.Properties['firstVisiblePrefixUtf8Bytes']
    return $null -ne $claim -and $claim.Value -is [int] -and
        $claim.Value -gt 0 -and $claim.Value -lt $expectedOutputBytes
}

function Get-PairedCellEvidenceIssue($left, $right, [int]$runs, [int]$parallel,
    [string]$leftModel, [string]$rightModel, [int]$outputLimit, [string]$expectedPromptDigest) {
    if ($runs -le 0 -or $parallel -le 0 -or $outputLimit -le 1 -or $outputLimit -gt 4096) {
        return New-PairingEvidenceIssue 'invalid_schedule'
    }
    $expected = [long]$runs * $parallel
    if ($left.Count -ne $expected -or $right.Count -ne $expected) {
        $stack = if ($left.Count -ne $expected -and $right.Count -ne $expected) { 'both' }
            elseif ($left.Count -ne $expected) { 'PaRuX' } else { 'Competitor' }
        return New-PairingEvidenceIssue 'unexpected_slot_count' $stack
    }
    # The canonical answer uses only ASCII digits and commas. Use its
    # actual byte budget, not the output-token request or diagnostic body length.
    $expectedOutputBytes = (Get-ReferenceVisibleOutput (Get-ReferenceSequenceLength $outputLimit)).Length
    $slots = @{}
    foreach ($row in $left) {
        if (-not (Test-FrozenPromptDigest $row $expectedPromptDigest)) {
            return New-PairingEvidenceIssue 'fixture_prompt_unverified' 'PaRuX' $row
        }
        if (-not (Test-FirstVisiblePrefix $row $expectedOutputBytes)) {
            return New-PairingEvidenceIssue 'first_visible_prefix_unverified' 'PaRuX' $row
        }
        if (-not (Test-ComparableCellRow $row $runs $parallel $leftModel $outputLimit)) {
            return New-PairingEvidenceIssue 'request_not_comparable' 'PaRuX' $row
        }
        $slot = '{0}/{1}' -f $row.run,$row.requestIndex
        if ($slots.ContainsKey($slot)) { return New-PairingEvidenceIssue 'duplicate_slot' 'PaRuX' $row }
        $slots.Add($slot, $row)
    }
    foreach ($row in $right) {
        if (-not (Test-FrozenPromptDigest $row $expectedPromptDigest)) {
            return New-PairingEvidenceIssue 'fixture_prompt_unverified' 'Competitor' $row
        }
        if (-not (Test-FirstVisiblePrefix $row $expectedOutputBytes)) {
            return New-PairingEvidenceIssue 'first_visible_prefix_unverified' 'Competitor' $row
        }
        if (-not (Test-ComparableCellRow $row $runs $parallel $rightModel $outputLimit)) {
            return New-PairingEvidenceIssue 'request_not_comparable' 'Competitor' $row
        }
        $slot = '{0}/{1}' -f $row.run,$row.requestIndex
        if (-not $slots.ContainsKey($slot)) { return New-PairingEvidenceIssue 'unmatched_or_duplicate_slot' 'Competitor' $row }
        $matched = $slots[$slot]
        if ($matched.winnerPromptTokens -ne $row.winnerPromptTokens) {
            return New-PairingEvidenceIssue 'prompt_tokens_differ' '' $row
        }
        if ($matched.winnerCachedPromptTokens -ne $row.winnerCachedPromptTokens) {
            return New-PairingEvidenceIssue 'cached_prompt_tokens_differ' '' $row
        }
        if ($matched.winnerCompletionTokens -ne $row.winnerCompletionTokens) {
            return New-PairingEvidenceIssue 'completion_tokens_differ' '' $row
        }
        if ($matched.firstVisiblePrefixUtf8Bytes -ne $row.firstVisiblePrefixUtf8Bytes) {
            return New-PairingEvidenceIssue 'first_visible_prefix_bytes_differ' '' $row
        }
        $slots.Remove($slot)
    }
    if ($slots.Count -ne 0) { return New-PairingEvidenceIssue 'unmatched_slot' }
    if (-not (Test-WinnerBatches $left)) { return New-PairingEvidenceIssue 'inconsistent_batch' 'PaRuX' }
    if (-not (Test-WinnerBatches $right)) { return New-PairingEvidenceIssue 'inconsistent_batch' 'Competitor' }
    if ($parallel -gt 1) {
        $seenBatches = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $issue = Get-ClientBatchOverlapIssue $left 'PaRuX' $seenBatches
        if ($null -ne $issue) { return $issue }
        $issue = Get-ClientBatchOverlapIssue $right 'Competitor' $seenBatches
        if ($null -ne $issue) { return $issue }
    }
    return $null
}

# Intersect the actual client dispatch-to-final-visible intervals across the
# whole round, never call a usage-only/touching interval concurrent. Offsets
# are comparable only inside the same observed batch, not across stacks.
function Get-ClientBatchOverlapIssue($rows, [string]$stack, [Collections.Generic.HashSet[string]]$seenBatches) {
    foreach ($round in ($rows | Group-Object run)) {
        $first = $round.Group[0]
        $identity = $first.PSObject.Properties['clientBatchId']
        $budget = $first.PSObject.Properties['clientBatchElapsedTicks']
        if ($null -eq $identity -or $identity.Value -isnot [string] -or $identity.Value -cnotmatch '^[0-9a-f]{32}$' -or
            $identity.Value -ceq ('0' * 32) -or $null -eq $budget -or $budget.Value -isnot [long] -or $budget.Value -le 0 -or
            -not $seenBatches.Add($identity.Value)) {
            return New-PairingEvidenceIssue 'client_batch_overlap_unverified' $stack $first
        }
        [long]$latestDispatch = 0
        [long]$earliestVisibleEnd = $budget.Value
        foreach ($row in $round.Group) {
            $id = $row.PSObject.Properties['clientBatchId']
            $bound = $row.PSObject.Properties['clientBatchElapsedTicks']
            $dispatch = $row.PSObject.Properties['clientDispatchOffsetTicks']
            $end = $row.PSObject.Properties['clientLastVisibleOffsetTicks']
            if ($null -eq $id -or $id.Value -isnot [string] -or $id.Value -cne $identity.Value -or
                $null -eq $bound -or $bound.Value -isnot [long] -or $bound.Value -ne $budget.Value -or
                $null -eq $dispatch -or $dispatch.Value -isnot [long] -or
                $null -eq $end -or $end.Value -isnot [long] -or
                $dispatch.Value -lt 0 -or $end.Value -le $dispatch.Value -or $end.Value -gt $budget.Value) {
                return New-PairingEvidenceIssue 'client_batch_overlap_unverified' $stack $row
            }
            $latestDispatch = [Math]::Max($latestDispatch, $dispatch.Value)
            $earliestVisibleEnd = [Math]::Min($earliestVisibleEnd, $end.Value)
        }
        if ($latestDispatch -ge $earliestVisibleEnd) {
            return New-PairingEvidenceIssue 'no_shared_client_visible_interval' $stack $first
        }
    }
    return $null
}

function Test-WinnerBatches($rows) {
    foreach ($round in ($rows | Group-Object run)) {
        $first = $round.Group[0]
        if (@($round.Group | Where-Object {
            $_.winnerBatchMs -ne $first.winnerBatchMs -or $_.winnerBatchTps -ne $first.winnerBatchTps -or
                $_.endToEndMs -gt $first.winnerBatchMs
        }).Count -ne 0) { return $false }

        $sum = ($round.Group | Measure-Object -Property winnerCompletionTokens -Sum).Sum
        $expected = Get-WinnerBatchTps $sum $first.winnerBatchMs
        if ($null -eq $expected -or $first.winnerBatchTps -ne (Round3 $expected)) { return $false }
    }
    return $true
}

function Test-ComparableCellRow($row, [int]$runs, [int]$parallel, [string]$expectedModel, [int]$outputLimit) {
    $observedDecode = Get-ObservedVisibleDecodeTps $row.winnerTtftMs $row.lastVisibleMs $row.endToEndMs $row.winnerCompletionTokens
    return $row.success -and $row.winnerComparable -and $row.winnerFinishReason -ceq 'stop' -and
        $row.responseModelEvidence -ceq 'matched' -and $row.model -ceq $expectedModel -and
        $row.exactVisibleOutput -is [bool] -and $row.exactVisibleOutput -and
        $row.run -ge 1 -and $row.run -le $runs -and
        $row.requestIndex -ge 1 -and $row.requestIndex -le $parallel -and
        $row.winnerPromptTokens -gt 0 -and $row.winnerCompletionTokens -gt 1 -and
        $row.winnerCachedPromptTokens -is [int] -and $row.winnerCachedPromptTokens -ge 0 -and
        $row.winnerCachedPromptTokens -le $row.winnerPromptTokens -and
        $row.winnerCompletionTokens -le $outputLimit -and
        (Test-PositiveFiniteMetric $row.winnerTtftMs) -and $null -ne $observedDecode -and
        (Test-PositiveFiniteMetric $row.winnerDecodeTps) -and $row.winnerDecodeTps -eq (Round3 $observedDecode) -and
        (Test-PositiveFiniteMetric $row.winnerBatchTps)
}

# Called only after exact pairing. Reuse the admitted rates and weighting
# from raw observations; the three-decimal projections are for display only.
function Get-AdmittedGateMetrics($rows) {
    $batchRates = foreach ($round in ($rows | Group-Object run)) {
        $sum = ($round.Group | Measure-Object -Property winnerCompletionTokens -Sum).Sum
        # Verified rounds have an equal number of slots, so averaging each
        # round once has the same population weighting as the report's rows.
        Get-WinnerBatchTps $sum $round.Group[0].winnerBatchMs
    }
    [pscustomobject]@{
        p50TtftMs = Percentile ([double[]]@($rows | ForEach-Object { $_.winnerTtftMs })) 50 -Unrounded
        p50DecodeTps = Percentile ([double[]]@($rows | ForEach-Object {
            Get-ObservedVisibleDecodeTps $_.winnerTtftMs $_.lastVisibleMs $_.endToEndMs $_.winnerCompletionTokens
        })) 50 -Unrounded
        meanAggregateTps = Mean ([double[]]@($batchRates)) -Unrounded
    }
}

# Only for exact paired measured slots. Warmup is an admission check and
# never enters these descriptive tails, even on a fully paired campaign.
function Get-PairedTailLatency($rows) {
    $ttft = [double[]]@($rows | ForEach-Object { $_.winnerTtftMs })
    $completed = [double[]]@($rows | ForEach-Object { $_.endToEndMs })
    [pscustomobject]@{
        sampleCount = $rows.Count
        p95VisibleTtftMs = Percentile $ttft 95
        p99VisibleTtftMs = Percentile $ttft 99
        p95EndToEndMs = Percentile $completed 95
        p99EndToEndMs = Percentile $completed 99
    }
}

# Index references to the original rows once, in collection order. The
# earlier CSV remains the untouched source; duplicate or invalid phase rows
# still reach the exact same cell gates, with no sorting or deduplication.
function Get-CompetitiveCellRowIndex($rows) {
    $groups = [Collections.Generic.Dictionary[string,Collections.Generic.List[object]]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($row in $rows) {
        $key = '{0}/{1}/{2}' -f $row.stack,$row.contextTargetTokens,$row.concurrency
        $group = $null
        if (-not $groups.TryGetValue($key, [ref]$group)) {
            $group = [Collections.Generic.List[object]]::new()
            $groups.Add($key, $group)
        }
        $group.Add($row)
    }
    return ,$groups
}

$cells=New-Object System.Collections.Generic.List[object]
$cellRowIndex = Get-CompetitiveCellRowIndex $all
foreach($context in $ContextTargets){
    foreach($c in $Concurrency){
        $stats=@{}
        $samples=@{}
        $warmups=@{}
        $knownPhaseOnly = $true
        foreach($stack in @('PaRuX','Competitor')){
            $key = '{0}/{1}/{2}' -f $stack,$context,$c
            $stackCell = $null
            if (-not $cellRowIndex.TryGetValue($key, [ref]$stackCell)) { $stackCell = @() }
            $sample=@($stackCell|Where-Object{$_.phase -ceq 'measurement'})
            $samples[$stack] = $sample
            $warmups[$stack] = @($stackCell|Where-Object{$_.phase -ceq 'warmup'})
            if ($sample.Count + $warmups[$stack].Count -ne $stackCell.Count) { $knownPhaseOnly = $false }
            $transportOk=@($sample|Where-Object{$_.success})
            $rawOk=@($sample|Where-Object{$_.success -and $_.comparable})
            $ok=@($sample|Where-Object{$_.success -and $_.winnerComparable})
            $stats[$stack]=[pscustomobject]@{
                attempts=$sample.Count; transportSuccesses=$transportOk.Count; comparableSuccesses=$ok.Count; legacyDiagnosticSuccesses=$rawOk.Count;
                transportSuccessRatePercent=if($sample.Count){[Math]::Round(100.0*$transportOk.Count/$sample.Count,2)}else{0};
                comparableRatePercent=if($sample.Count){[Math]::Round(100.0*$ok.Count/$sample.Count,2)}else{0};
                p50TtftMs=Percentile ([double[]]@($ok|ForEach-Object{$_.winnerTtftMs})) 50;
                p95TtftMs=Percentile ([double[]]@($ok|ForEach-Object{$_.winnerTtftMs})) 95;
                meanDecodeTps=Mean ([double[]]@($ok|ForEach-Object{$_.winnerDecodeTps})) ;
                p50DecodeTps=Percentile ([double[]]@($ok|ForEach-Object{$_.winnerDecodeTps})) 50;
                meanAggregateTps=Mean ([double[]]@($ok|ForEach-Object{$_.winnerBatchTps}));
                meanEffectivePromptTps=Mean ([double[]]@($ok|ForEach-Object{$_.winnerPromptTokens/($_.winnerTtftMs/1000.0)}))
                legacyMeanBatchTps=Mean ([double[]]@($rawOk|Where-Object{$null -ne $_.aggregateBatchTokensPerSecond}|ForEach-Object{$_.aggregateBatchTokensPerSecond}))
            }
        }
        $p=$stats['PaRuX'];$x=$stats['Competitor']
        $warmupIssue = if (-not $knownPhaseOnly) {
            New-PairingEvidenceIssue 'unexpected_request_phase'
        } elseif ($WarmupRuns -eq 0) {
            if ($warmups['PaRuX'].Count -ne 0 -or $warmups['Competitor'].Count -ne 0) {
                New-PairingEvidenceIssue 'unrequested_warmup'
            }
        } else {
            Get-PairedCellEvidenceIssue $warmups['PaRuX'] $warmups['Competitor'] $WarmupRuns $c $PaRuXModel $CompetitorModel $MaxOutputTokens $frozenPromptDigests[$context]
        }
        # A bad warmup still blocks the winner but should not obscure whether
        # measurement pairing had its own problem or was otherwise complete.
        $measurementIssue = Get-PairedCellEvidenceIssue $samples['PaRuX'] $samples['Competitor'] $RunsPerCell $c $PaRuXModel $CompetitorModel $MaxOutputTokens $frozenPromptDigests[$context]
        $conditioning = if ($null -ne $warmupIssue) { 'inconclusive' }
            elseif ($WarmupRuns -gt 0) { 'requested_warmup_verified' } else { 'unconditioned' }
        $paired = $null -eq $warmupIssue -and $null -eq $measurementIssue
        $inconclusive = -not $paired
        $tie = $win = $false
        $pairedTails = $null
        if ($paired) {
            $leftGate = Get-AdmittedGateMetrics $samples['PaRuX']
            $rightGate = Get-AdmittedGateMetrics $samples['Competitor']
            $pairedTails = [pscustomobject]@{
                parux = Get-PairedTailLatency $samples['PaRuX']
                competitor = Get-PairedTailLatency $samples['Competitor']
            }
            $tie = $leftGate.p50DecodeTps -eq $rightGate.p50DecodeTps -and
                $leftGate.p50TtftMs -eq $rightGate.p50TtftMs -and $leftGate.meanAggregateTps -eq $rightGate.meanAggregateTps
            $win = $leftGate.p50DecodeTps -ge $rightGate.p50DecodeTps -and
                $leftGate.p50TtftMs -le $rightGate.p50TtftMs -and $leftGate.meanAggregateTps -ge $rightGate.meanAggregateTps -and
                ($leftGate.p50DecodeTps -gt $rightGate.p50DecodeTps -or
                    $leftGate.p50TtftMs -lt $rightGate.p50TtftMs -or
                    $leftGate.meanAggregateTps -gt $rightGate.meanAggregateTps)
        }
        $cells.Add([pscustomobject]@{contextTargetTokens=$context;concurrency=$c;conditioning=$conditioning;
            paRuXWarmupAttempts=$warmups['PaRuX'].Count;competitorWarmupAttempts=$warmups['Competitor'].Count;
            pairingEvidence=[pscustomobject]@{
                warmup=if($null -ne $warmupIssue){$warmupIssue}elseif($WarmupRuns -eq 0){[pscustomobject]@{code='not_requested'}}else{[pscustomobject]@{code='matched'}};
                measurement=if($null -ne $measurementIssue){$measurementIssue}else{[pscustomobject]@{code='matched'}}
            };
            parux=$p;competitor=$x;pairedTailLatency=$pairedTails;paRuXWin=$win;tied=$tie;inconclusive=$inconclusive})
    }
}

$losses=@($cells|Where-Object{-not $_.inconclusive -and -not $_.paRuXWin -and -not $_.tied})
$ties=@($cells|Where-Object{$_.tied})
$inconclusive=@($cells|Where-Object{$_.inconclusive})
$endpointPairingCode = Get-EndpointPairingCode $parux $competitor
$summary=[pscustomobject]@{
    schemaVersion=17; benchmark='external-openai-compatible-same-hardware-v17';
    evidenceRunId=$evidenceRunId;
    requestEvidence=[pscustomobject]@{fileName=$rawCsvName;sha256=$rawCsvSha256};
    startedUtc=$started.ToString('o');completedUtc=[DateTime]::UtcNow.ToString('o');
    fairness=[pscustomobject]@{
        samePromptBytes=($cells.Count -gt 0 -and $inconclusive.Count -eq 0);
        promptContentEvidence='sha256-of-decoded-utf8-single-synthetic-user-message';
        visiblePrefixEvidence='matched-first-nonterminal-visible-event-utf8-byte-count';
        concurrentBatchEvidence='independent-shared-client-dispatch-to-last-visible-interval';
        promptContentSchedule=@(foreach ($context in $ContextTargets) {
            [pscustomobject]@{contextTargetTokens=$context;promptContentSha256=$frozenPromptDigests[$context]}
        });
        sequentialStacks=$true;stackOrder=$stackOrder;manualGpuResidencyHandoff=$PauseBetweenStacks;
        endpointPairingCode=$endpointPairingCode;
        contextTargets=$ContextTargets;concurrency=$Concurrency;maxOutputTokens=$MaxOutputTokens;
        runsPerCell=$RunsPerCell;warmupRuns=$WarmupRuns; measuresColdStart=$false; promptCacheEvidence='matched_exact_usage_subset';
        workload='finite-integer-sequence-v1';referenceSequenceLength=(Get-ReferenceSequenceLength $MaxOutputTokens);
        paRuXAuthHeader=$PaRuXAuthHeader;competitorAuthHeader=$CompetitorAuthHeader;
        note='Every admitted warmup and measurement must bind the actual client request to its frozen synthetic UTF-8 message-content digest. JSON escapes are not part of this digest. Missing or conflicting input evidence blocks ranking; samePromptBytes is true only for fully admitted cells. This does not attest bytes used by a provider or its rendered prompt. Distinct request targets are required for an independent-stack campaign but do not attest independent runtimes. Shared or unverified targets retain diagnostic cell metrics only. Redirects are not followed and cannot supply comparable observations. Before publication verify same physical GPU/driver and equivalent model weights/quantization/quality. Counterbalance order with a separate run on the same setup; recorded order does not attest residency, thermal state, or an order-independent result. Requested warmup slots must separately satisfy the same matched evidence gate and never enter measured scores. Zero requested warmups means unconditioned, not a verified cold start; no physical cache state is certified. Effective prompt tok/s is client-observed total exact prompt usage, including any reported cached tokens, divided by visible TTFT, not a server-kernel-only timing. Wrong or incomplete visible lists, missing usage, hidden reasoning and finish_reason=length are inconclusive. A win requires every scheduled slot on both stacks, the exact requested API model ID reported in evidence from its response, matching prompt, cached-prompt and completion token counts within the requested limits from one exact standard-dispatched usage object on or after a standard stop, and positive finite latency and throughput evidence. Missing or contradictory cached-prompt usage is inconclusive, not a known zero. Matching cache counts do not certify physical cache residency. Legacy regex rows diagnose the transport only and never award a win. Decode is a client-side proxy using reported completion tokens and a strictly positive first-to-last visible frame interval, not server kernel or per-token timing. Both stacks must deliver the same nonterminal prefix of the exact answer in the first accepted event in every paired warmup and measurement. This matches the visible timing boundary, not the remaining token count, later fragment boundaries, or kernel timing. Old rows without this field stay diagnostic. Every round scheduled at concurrency above one requires a positive intersection of all same-batch client request intervals from dispatch to the final accepted visible event, on each stack independently. A touching boundary, missing evidence, mixed batches, or overlap only through trailers cannot rank. These are client monotonic offsets within a batch, not cross-stack timestamps, server execution or simultaneous kernel evidence. An EOF or usage trailer is not a visible frame. A win uses the unrounded admitted timings and rates: it must be at least as good on all three gate metrics and strictly better on at least one. The displayed metrics are rounded and can show equal values even when the unrounded values differ. Ties require full comparable evidence and equality on all three; ties, measured losses and inconclusive cells all block the mandatory gate.'
    };
    mandatoryCells=$cells.Count;paRuXWins=@($cells|Where-Object{$_.paRuXWin}).Count;paRuXLosses=$losses.Count;
    tiedCells=$ties.Count;inconclusiveCells=$inconclusive.Count;
    bestInClassRuntimeGatePassed=($endpointPairingCode -ceq 'distinct_endpoints_not_runtime_attestation' -and
        $cells.Count -gt 0 -and $losses.Count -eq 0 -and $ties.Count -eq 0 -and $inconclusive.Count -eq 0);
    pairingEvidenceMeaning='The first fixed pairing issue per phase, with the schedule location when known. A matched measurement does not override an invalid warmup or certify a physical environment.';
    pairedTailLatencyMeaning='Descriptive linearly interpolated p95 and p99 (milliseconds), with per-stack sample counts, from all exactly paired measured slots only. Invalid conditioning or incomplete pairing leaves this field null for the cell. Warmup, diagnostic subsets and cold-start timing are not included. Small samples describe only this run; tails do not change the winner gate.';
    caveat='Runtime speed alone never proves overall product best-in-class; agent task completion and quality gates are independent mandatory gates.';
    cells=$cells.ToArray()
}

$json=Join-Path $OutputDirectory "competitive-inference-$evidenceRunId.json"
Write-CompetitiveEvidenceFile $json { $summary | ConvertTo-Json -Depth 16 }
Write-Host ''
$resultLabel = if ($endpointPairingCode -ceq 'distinct_endpoints_not_runtime_attestation') { 'Mandatory runtime cells' } else { 'Diagnostic cells only' }
Write-Host ("{0}: PaRuX won {1}/{2}; {3} measured loss(es), {4} tied, {5} inconclusive." -f $resultLabel,$summary.paRuXWins,$summary.mandatoryCells,$summary.paRuXLosses,$summary.tiedCells,$summary.inconclusiveCells)
Write-Host "JSON: $json"
Write-Host "CSV : $csv"
if($summary.paRuXLosses -gt 0){Write-Warning("PaRuX lost {0} conclusive mandatory cell(s). Do not claim runtime best-in-class from this run." -f $summary.paRuXLosses)}
if($summary.tiedCells -gt 0){Write-Warning("{0} mandatory cell(s) tied. The runtime gate requires a win in every cell." -f $summary.tiedCells)}
if($summary.inconclusiveCells -gt 0){Write-Warning("{0} mandatory cell(s) lack comparable evidence. The runtime gate did not pass. See pairingEvidence for each cell in the JSON report." -f $summary.inconclusiveCells)}
if($endpointPairingCode -cne 'distinct_endpoints_not_runtime_attestation'){
    Write-Warning 'The two request targets are not independently distinguishable. Cell results are diagnostic only and cannot pass the mandatory runtime gate.'
}
if($FailIfPaRuXLosesMandatoryCell -and -not $summary.bestInClassRuntimeGatePassed){throw 'Competitive runtime gate failed or was inconclusive: PaRuX did not beat the competitor with valid evidence in every mandatory context/concurrency cell.'}
