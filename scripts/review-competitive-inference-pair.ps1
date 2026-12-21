#requires -Version 7.3
<#
.SYNOPSIS
    Review the local request receipts of two previously completed, opposite-order v17 campaigns.
.DESCRIPTION
    No benchmark, network, model, or output artifact is started. Only explicit local reports and
    their exact adjacent request CSVs are read. Prompt digests must match the published
    deterministic v17 synthetic workload. A matched pair only
    establishes internal receipt consistency, not a winner or physical runtime/hardware parity.
    The review accepts at most 100,000 scheduled requests and 64 MiB per request CSV.
    Exit 0: matched receipts. Exit 2: incomplete, incompatible or invalid receipts.
.EXAMPLE
    ./scripts/review-competitive-inference-pair.ps1 -FirstReport $paruxFirst -SecondReport $competitorFirst
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$FirstReport,
    [Parameter(Mandatory)][string]$SecondReport
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'competitive-inference-workload.ps1')
class SavedReceiptRefusal : System.Exception {
    SavedReceiptRefusal([string]$code) : base($code) { }
}
function Refuse([string]$code) { throw [SavedReceiptRefusal]::new($code) }

function Read-LocalReceiptBytes([string]$path, [int]$limit, [string]$refusal) {
    $stream = $null
    try {
        # Reject UNC, devices, ADS, symlinks/reparse ancestors and network drives before opening.
        if ($path -match '^[\\/]{2}' -or $path -match '^[^\\/]+::') { Refuse $refusal }
        $absolute = [IO.Path]::GetFullPath($path)
        $root = [IO.Path]::GetPathRoot($absolute)
        if ($root -match '^[\\/]{2}' -or ($IsWindows -and $root -notmatch '^[A-Za-z]:\\$') -or
            ($IsWindows -and $absolute.Substring($root.Length).Contains(':')) -or
            [IO.DriveInfo]::new($root).DriveType -in @([IO.DriveType]::Network, [IO.DriveType]::Unknown, [IO.DriveType]::NoRootDirectory)) {
            Refuse $refusal
        }
        $components = $absolute.Substring($root.Length).Split([IO.Path]::DirectorySeparatorChar)
        $part = $root
        foreach ($component in $components) {
            $part = [IO.Path]::Combine($part, $component)
            if (([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Refuse $refusal }
        }
        $item = Get-Item -LiteralPath $absolute -Force
        if ($item -isnot [IO.FileInfo] -or $item.PSIsContainer -or $item.Length -lt 1 -or $item.Length -gt $limit) { Refuse $refusal }
        $stream = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $length = $stream.Length
        if ($length -lt 1 -or $length -gt $limit) { Refuse $refusal }
        $bytes = [byte[]]::new([int]$length)
        $stream.ReadExactly($bytes)
        if ($stream.ReadByte() -ne -1) { Refuse $refusal }
        return ,$bytes
    }
    catch { Refuse $refusal }
    finally { if ($null -ne $stream) { $stream.Dispose() } }
}

function Assert-UniqueJson([Text.Json.JsonElement]$element) {
    switch ($element.ValueKind) {
        'Object' {
            $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($member in $element.EnumerateObject()) {
                if (-not $names.Add($member.Name)) { Refuse 'ambiguous_report' }
                Assert-UniqueJson $member.Value
            }
        }
        'Array' { foreach ($value in $element.EnumerateArray()) { Assert-UniqueJson $value } }
    }
}

function Get-Field([Text.Json.JsonElement]$element, [string]$key, [Text.Json.JsonValueKind]$kind) {
    $value = [Text.Json.JsonElement]::new()
    if ($element.ValueKind -ne 'Object' -or -not $element.TryGetProperty($key, [ref]$value) -or $value.ValueKind -ne $kind) {
        Refuse 'invalid_report_contract'
    }
    return $value
}

function Read-BoundedInteger([string]$text, [int]$min, [int]$max, [string]$refusal) {
    [int]$value = 0
    if ($text -cnotmatch '\A(?:0|[1-9][0-9]{0,9})\z' -or
        -not [int]::TryParse($text, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$value) -or
        $value -lt $min -or $value -gt $max) { Refuse $refusal }
    return $value
}

function Read-ReportInteger([Text.Json.JsonElement]$element, [string]$property, [int]$min, [int]$max) {
    return Read-BoundedInteger (Get-Field $element $property Number).GetRawText() $min $max 'invalid_schedule'
}

function Read-ReportAxis([Text.Json.JsonElement]$element, [string]$property, [int]$maximumCount, [int]$maximumValue) {
    $array = Get-Field $element $property Array
    if ($array.GetArrayLength() -lt 1 -or $array.GetArrayLength() -gt $maximumCount) { Refuse 'invalid_schedule' }
    $values = [Collections.Generic.List[int]]::new()
    $seen = [Collections.Generic.HashSet[int]]::new()
    foreach ($entry in $array.EnumerateArray()) {
        if ($entry.ValueKind -ne 'Number') { Refuse 'invalid_schedule' }
        $number = Read-BoundedInteger $entry.GetRawText() 1 $maximumValue 'invalid_schedule'
        if (-not $seen.Add($number)) { Refuse 'invalid_schedule' }
        $values.Add($number)
    }
    return ,$values.ToArray()
}

function Read-RunTime([string]$value) {
    [DateTimeOffset]$date = [DateTimeOffset]::MinValue
    if ($value -cnotmatch '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}Z\z' -or
        -not [DateTimeOffset]::TryParseExact($value, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
            [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$date)) {
        Refuse 'invalid_run_time'
    }
    return $date.ToUniversalTime()
}

function Read-RunPlan([string]$path) {
    $bytes = Read-LocalReceiptBytes $path 4MB 'report_unavailable_or_oversized'
    $doc = $null
    try {
        $jsonOptions = [Text.Json.JsonDocumentOptions]::new()
        $jsonOptions.MaxDepth = 32
        $doc = [Text.Json.JsonDocument]::Parse([ReadOnlyMemory[byte]]::new($bytes), $jsonOptions)
        $report = $doc.RootElement
        Assert-UniqueJson $report
        if ((Get-Field $report schemaVersion Number).GetRawText() -cne '17' -or
            (Get-Field $report benchmark String).GetString() -cne 'external-openai-compatible-same-hardware-v17') {
            Refuse 'unsupported_report_schema'
        }
        $id = (Get-Field $report evidenceRunId String).GetString()
        if ($id -cnotmatch '\A[0-9]{8}T[0-9]{6}Z-[0-9a-f]{32}\z' -or
            [IO.Path]::GetFileName($path) -cne "competitive-inference-$id.json") { Refuse 'invalid_report_identity' }
        $started = Read-RunTime (Get-Field $report startedUtc String).GetString()
        $finished = Read-RunTime (Get-Field $report completedUtc String).GetString()
        if ($finished -le $started -or $started.ToString("yyyyMMdd'T'HHmmss'Z'", [Globalization.CultureInfo]::InvariantCulture) -cne $id.Split('-')[0]) {
            Refuse 'invalid_run_time'
        }
        $requestEvidence = Get-Field $report requestEvidence Object
        $expectedLeaf = "competitive-inference-requests-$id.csv"
        $digest = (Get-Field $requestEvidence sha256 String).GetString()
        if ((Get-Field $requestEvidence fileName String).GetString() -cne $expectedLeaf -or
            $digest -cnotmatch '\A[0-9a-f]{64}\z') { Refuse 'invalid_companion_reference' }

        $fairness = Get-Field $report fairness Object
        if ((Get-Field $fairness promptContentEvidence String).GetString() -cne 'sha256-of-decoded-utf8-single-synthetic-user-message' -or
            (Get-Field $fairness workload String).GetString() -cne 'finite-integer-sequence-v1') { Refuse 'invalid_schedule' }
        $null = Get-Field $fairness sequentialStacks True
        $null = Get-Field $fairness measuresColdStart False
        $leftAuth = (Get-Field $fairness paRuXAuthHeader String).GetString()
        $rightAuth = (Get-Field $fairness competitorAuthHeader String).GetString()
        if ($leftAuth.Length -gt 128 -or $rightAuth.Length -gt 128 -or $leftAuth -match '[\p{Cc}\p{Cf}]' -or
             $rightAuth -match '[\p{Cc}\p{Cf}]') { Refuse 'invalid_target_or_model' }
        $pairing = (Get-Field $fairness endpointPairingCode String).GetString()
        if ($pairing -cne 'distinct_endpoints_not_runtime_attestation') { Refuse 'unverified_endpoint_pair' }
        $manualNode = [Text.Json.JsonElement]::new()
        if (-not $fairness.TryGetProperty('manualGpuResidencyHandoff', [ref]$manualNode) -or $manualNode.ValueKind -notin @('True','False')) {
            Refuse 'invalid_schedule'
        }
        $order = Get-Field $fairness stackOrder Array
        if ($order.GetArrayLength() -ne 2 -or $order[0].ValueKind -ne 'String' -or $order[1].ValueKind -ne 'String') {
            Refuse 'invalid_stack_order'
        }
        $first = $order[0].GetString()
        $last = $order[1].GetString()
        if ($first -cnotin @('PaRuX','Competitor') -or $last -cnotin @('PaRuX','Competitor') -or $first -ceq $last) {
            Refuse 'invalid_stack_order'
        }
        $contexts = Read-ReportAxis $fairness contextTargets 32 1048576
        $parallel = Read-ReportAxis $fairness concurrency 64 64
        $measured = Read-ReportInteger $fairness runsPerCell 1 20
        $warm = Read-ReportInteger $fairness warmupRuns 0 10
        $limit = Read-ReportInteger $fairness maxOutputTokens 64 4096
        $sequence = Read-ReportInteger $fairness referenceSequenceLength 12 819
        if ($sequence -ne (Get-ReferenceSequenceLength $limit)) { Refuse 'invalid_schedule' }
        $totalParallel = [long]($parallel | Measure-Object -Sum).Sum
        $slotsPerPhaseRound = $totalParallel * $contexts.Count * 2
        if ($slotsPerPhaseRound * ($measured + $warm) -gt 100000) { Refuse 'schedule_too_large' }
        $promptSchedule = Get-Field $fairness promptContentSchedule Array
        if ($promptSchedule.GetArrayLength() -ne $contexts.Count) { Refuse 'invalid_schedule' }
        $promptByContext = @{}
        for ($i = 0; $i -lt $contexts.Count; $i++) {
            $context = Read-ReportInteger $promptSchedule[$i] contextTargetTokens 1 1048576
            $sha = (Get-Field $promptSchedule[$i] promptContentSha256 String).GetString()
            if ($context -ne $contexts[$i] -or $sha -cnotmatch '\A[0-9a-f]{64}\z' -or $sha -cin @($promptByContext.Values)) { Refuse 'invalid_schedule' }
            $promptByContext[$context] = $sha
        }
        return [pscustomobject]@{
            Id=$id; Started=$started; Finished=$finished; CompanionDigest=$digest
            CompanionPath=[IO.Path]::Combine([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($path)), $expectedLeaf)
            FirstStack=$first; LastStack=$last; Handoff=$manualNode.GetBoolean(); HeaderNames=@($leftAuth,$rightAuth)
            Contexts=$contexts; Parallel=$parallel; Measured=$measured; Warm=$warm; Limit=$limit
            PromptByContext=$promptByContext; WantedWarmup=$slotsPerPhaseRound*$warm; WantedMeasurement=$slotsPerPhaseRound*$measured
        }
    }
    catch [SavedReceiptRefusal] { throw }
    catch { Refuse 'invalid_report_contract' }
    finally { if ($null -ne $doc) { $doc.Dispose() } }
}

# Same canonical endpoint identity as the producer for collision checks. Also
# require the ordinal dispatched URI to agree between the two runs.
function Read-SavedRequestTarget([string]$endpoint) {
    if ($endpoint.Length -gt 2048) { Refuse 'invalid_target_or_model' }
    $uri = $null
    if (-not [Uri]::TryCreate($endpoint, [UriKind]::Absolute, [ref]$uri) -or
        $uri.Scheme -notin @('http','https') -or -not $uri.IdnHost -or $uri.UserInfo -or $uri.Query -or $uri.Fragment) {
        Refuse 'invalid_target_or_model'
    }
    $hostName = $uri.IdnHost.TrimEnd('.').ToLowerInvariant()
    $ip = $null
    if ([Net.IPAddress]::TryParse($hostName, [ref]$ip)) {
        if ($ip.IsIPv4MappedToIPv6) { $ip = $ip.MapToIPv4() }
        $hostName = if ([Net.IPAddress]::IsLoopback($ip)) { 'localhost' } else { $ip.ToString() }
    }
    $suffix = '/v1/chat/completions'
    if (-not $uri.AbsolutePath.EndsWith($suffix, [StringComparison]::OrdinalIgnoreCase)) { Refuse 'invalid_target_or_model' }
    $path = $uri.AbsolutePath.Substring(0, $uri.AbsolutePath.Length - $suffix.Length) + $suffix
    return ($uri.Scheme, $hostName, $uri.Port, $path -join '|')
}

function New-PhaseCoverage([long]$scheduled) {
    return [pscustomobject]@{
        scheduled=$scheduled; unique=0; missing=0; duplicate=0; unexpected=0;
        unverifiedPrompt=0; unverifiedResponseModel=0
    }
}

function Read-RunRequests($plan) {
    $bytes = Read-LocalReceiptBytes $plan.CompanionPath 64MB 'companion_unavailable_or_oversized'
    $actualDigest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    if ($actualDigest -cne $plan.CompanionDigest) { Refuse 'companion_digest_mismatch' }
    $stream = [IO.MemoryStream]::new($bytes, $false)
    $parser = $null
    try {
        $parser = [Microsoft.VisualBasic.FileIO.TextFieldParser]::new(
            $stream, [Text.UTF8Encoding]::new($false, $true), $false)
        $parser.SetDelimiters(',')
        $parser.HasFieldsEnclosedInQuotes = $true
        $parser.TrimWhiteSpace = $false
        $columns = $parser.ReadFields()
        $required = @('stack','endpoint','model','contextTargetTokens','concurrency','phase','run',
            'requestIndex','promptContentSha256','responseModelEvidence')
        $headerNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        if ($null -eq $columns -or $columns.Count -lt $required.Count -or $columns.Count -gt 100) { Refuse 'invalid_companion_columns' }
        foreach ($name in $columns) {
            if ($name -cnotmatch '\A[A-Za-z][A-Za-z0-9]{0,62}\z' -or -not $headerNames.Add($name)) { Refuse 'invalid_companion_columns' }
        }
        $col = @{}
        foreach ($name in $required) {
            $index = [Array]::IndexOf($columns, $name)
            if ($index -lt 0) { Refuse 'invalid_companion_columns' }
            $col[$name] = $index
        }
        $covers = @{warmup=(New-PhaseCoverage $plan.WantedWarmup); measurement=(New-PhaseCoverage $plan.WantedMeasurement)}
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $targets = @{}
        $models = @{}
        $seenLastStack = $false
        $wrongOrder = $false
        $wrongSlotOrder = $false
        $previousSlotOrdinal = -1
        $cellOffsets = @{}
        $slotsPerStack = 0
        foreach ($context in $plan.Contexts) {
            foreach ($parallel in $plan.Parallel) {
                $cellOffsets["$context/$parallel"] = $slotsPerStack
                $slotsPerStack += ($plan.Warm + $plan.Measured) * $parallel
            }
        }
        $count = 0
        while (-not $parser.EndOfData) {
            $row = $parser.ReadFields()
            $count++
            if ($count -gt 100000) { Refuse 'companion_row_limit' }
            if ($null -eq $row -or $row.Count -ne $columns.Count) { Refuse 'invalid_companion_row' }
            $phase = $row[$col.phase]
            $stack = $row[$col.stack]
            if ($phase -cnotin @('warmup','measurement') -or $stack -cnotin @('PaRuX','Competitor')) { Refuse 'invalid_companion_row' }
            if ($stack -ceq $plan.LastStack) { $seenLastStack = $true }
            elseif ($seenLastStack) { $wrongOrder = $true }

            $model = $row[$col.model]
            $endpoint = $row[$col.endpoint]
            if ($model.Length -lt 1 -or $model.Length -gt 512 -or $model -cne $model.Trim() -or $model -match '[\p{Cc}\p{Cf}]') {
                Refuse 'invalid_target_or_model'
            }
            if (-not $targets.ContainsKey($stack)) {
                $targets[$stack] = [pscustomobject]@{Literal=$endpoint; Identity=(Read-SavedRequestTarget $endpoint)}
                $models[$stack] = $model
            } elseif ($targets[$stack].Literal -cne $endpoint -or $models[$stack] -cne $model) {
                Refuse 'mixed_stack_target_or_model'
            }
            $context = Read-BoundedInteger $row[$col.contextTargetTokens] 1 1048576 'invalid_companion_slot'
            $parallel = Read-BoundedInteger $row[$col.concurrency] 1 64 'invalid_companion_slot'
            $round = Read-BoundedInteger $row[$col.run] 1 20 'invalid_companion_slot'
            $slot = Read-BoundedInteger $row[$col.requestIndex] 1 64 'invalid_companion_slot'
            $coverage = $covers[$phase]
            $allowedRounds = if ($phase -ceq 'warmup') { $plan.Warm } else { $plan.Measured }
            if (-not $plan.PromptByContext.ContainsKey($context) -or $parallel -notin $plan.Parallel -or
                $round -gt $allowedRounds -or $slot -gt $parallel) {
                $coverage.unexpected++
                continue
            }
            if (-not $seen.Add("$stack/$context/$parallel/$phase/$round/$slot")) {
                $coverage.duplicate++
                continue
            }
            $coverage.unique++
            $roundOffset = if ($phase -ceq 'warmup') { $round - 1 } else { $plan.Warm + $round - 1 }
            $stackOffset = if ($stack -ceq $plan.FirstStack) { 0 } else { $slotsPerStack }
            $ordinal = $stackOffset + $cellOffsets["$context/$parallel"] + $roundOffset*$parallel + $slot - 1
            if ($ordinal -le $previousSlotOrdinal) { $wrongSlotOrder = $true }
            $previousSlotOrdinal = $ordinal
            if ($row[$col.promptContentSha256] -cne $plan.PromptByContext[$context]) { $coverage.unverifiedPrompt++ }
            # The producer's stream parser emits 'matched' only from an exact,
            # uncontradicted model field on its own observed request. We don't
            # reconstruct or trust timing, usage, winner or qualification flags.
            if ($row[$col.responseModelEvidence] -cne 'matched') { $coverage.unverifiedResponseModel++ }
        }
        if ($targets.Count -eq 2 -and $targets.PaRuX.Identity -ceq $targets.Competitor.Identity) { Refuse 'unverified_endpoint_pair' }
        $complete = $targets.Count -eq 2 -and -not $wrongOrder -and -not $wrongSlotOrder
        foreach ($coverage in $covers.Values) {
            $coverage.missing = $coverage.scheduled - $coverage.unique
            if ($coverage.missing -or $coverage.duplicate -or $coverage.unexpected -or
                $coverage.unverifiedPrompt -or $coverage.unverifiedResponseModel) { $complete = $false }
        }
        return [pscustomobject]@{
            Complete=$complete; Targets=$targets; Models=$models;
            Summary=[pscustomobject]@{firstStack=$plan.FirstStack; stackOrderMatchesReceipt=(-not $wrongOrder -and $targets.Count -eq 2)
                slotOrderMatchesReceipt=(-not $wrongSlotOrder -and $seen.Count -gt 0)
                warmup=$covers.warmup; measurement=$covers.measurement}
        }
    }
    catch [SavedReceiptRefusal] { throw }
    catch { Refuse 'invalid_companion_row' }
    finally {
        if ($null -ne $parser) { $parser.Dispose() } else { $stream.Dispose() }
    }
}

function Review-SavedPair([string]$leftPath, [string]$rightPath) {
    $left = Read-RunPlan $leftPath
    $right = Read-RunPlan $rightPath
    if ($left.Id -ceq $right.Id -or $left.CompanionDigest -ceq $right.CompanionDigest) { Refuse 'duplicate_run' }
    if ($left.FirstStack -cne $right.LastStack -or $left.LastStack -cne $right.FirstStack) { Refuse 'not_counterbalanced' }
    if ($left.Started -lt $right.Finished -and $right.Started -lt $left.Finished) { Refuse 'overlapping_declared_runs' }
    if ($left.HeaderNames[0] -cne $right.HeaderNames[0] -or $left.HeaderNames[1] -cne $right.HeaderNames[1]) {
        Refuse 'target_or_requested_model_changed'
    }
    if ($left.Handoff -ne $right.Handoff -or $left.Warm -ne $right.Warm -or
        $left.Measured -ne $right.Measured -or $left.Limit -ne $right.Limit -or
        ($left.Contexts -join '/') -cne ($right.Contexts -join '/') -or
        ($left.Parallel -join '/') -cne ($right.Parallel -join '/')) { Refuse 'schedule_mismatch' }
    foreach ($context in $left.Contexts) {
        if ($left.PromptByContext[$context] -cne $right.PromptByContext[$context]) { Refuse 'prompt_schedule_mismatch' }
    }
    # Both files could agree with each other while describing a different
    # workload. Re-derive the exact published v17 bytes from bounded axes.
    $canonicalPrompts = Get-FrozenPromptDigests $left.Contexts $left.Limit
    foreach ($context in $left.Contexts) {
        if ($left.PromptByContext[$context] -cne $canonicalPrompts[$context]) {
            Refuse 'noncanonical_prompt_schedule'
        }
    }
    $first = Read-RunRequests $left
    $second = Read-RunRequests $right
    foreach ($stack in @('PaRuX','Competitor')) {
        if ($first.Targets.ContainsKey($stack) -and $second.Targets.ContainsKey($stack) -and
            ($first.Targets[$stack].Literal -cne $second.Targets[$stack].Literal -or $first.Models[$stack] -cne $second.Models[$stack])) {
            Refuse 'target_or_requested_model_changed'
        }
    }
    $complete = $first.Complete -and $second.Complete
    return [pscustomobject]@{
        status=$(if ($complete) { 'MATCHED_RECEIPTS' } else { 'INCOMPLETE_RECEIPTS' })
        reason=$(if ($complete) { 'same_counterbalanced_schedule_and_request_identity' } else { 'slot_or_request_evidence_incomplete' })
        firstReport=$first.Summary; secondReport=$second.Summary
    }
}

try { $result = Review-SavedPair $FirstReport $SecondReport }
catch [SavedReceiptRefusal] { $result = [pscustomobject]@{ status='REFUSED'; reason=$_.Exception.Message } }
catch { $result = [pscustomobject]@{ status='REFUSED'; reason='invalid_receipts' } }
[pscustomobject]@{
    kind='local_counterbalanced_competitive_receipt_review'
    status=$result.status; reason=$result.reason
    firstReport=$(if ($result.PSObject.Properties['firstReport']) { $result.firstReport } else { $null })
    secondReport=$(if ($result.PSObject.Properties['secondReport']) { $result.secondReport } else { $null })
    note='Internal consistency of saved v17 request receipts only. This does not verify physical hardware, runtime independence, qualification, ranking, timing or a winner.'
} | ConvertTo-Json -Depth 6
if ($result.status -ceq 'MATCHED_RECEIPTS') { exit 0 }
exit 2
