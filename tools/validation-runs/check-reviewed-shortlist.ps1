#requires -Version 7.4
# -ReviewExactExistingPair checks a saved Standard Chat comparison on a running
# Core only. The optional age limit (default 24 hours) is an operator pilot
# gate, not a change to Core policy. NoWinner without a whole witness is NOT RUN.
# Optionally use -ExactReviewedPairInputPath with a current private JSON selection from Model Hub.
# This replaces only the two literal pinned model argument sets, not explicit mode or peer paths.
# Optionally bracket that read with selected reference RTX 5080 capacity observations from
# the same already-running Core. Supply the reviewed PCI device ID from the local inventory.
# This opt-in reports observed capacity, not free memory, model fit or new inference.
[CmdletBinding()]
param(
    [switch]$ReviewExistingEvidence,
    [string]$BootstrapPath,
    [string]$CoreExecutable,
    [string]$CandidateKey,
    [string]$ManagedFileName,
    [string]$PublisherSha256,
    [long]$PublisherSizeBytes,
    [string]$ExpectedReferenceKey,
    [ValidateSet('ReviewOnly','NoWinner')][string]$Expect,
    [string]$ExpectedNoWinnerReason,
    [switch]$Trending,
    [switch]$CheckExistingCandidateFile,
    [ValidateSet('Matched','Mismatch','Unavailable')][string]$ExpectFile,
    [switch]$ReviewExactExistingPair,
    [string]$ExactReviewedPairInputPath,
    [string]$CandidatePublisherRepository,
    [string]$CandidatePublisherRevision,
    [string]$CandidatePublisherFile,
    [string]$ExpectedReferenceManagedFileName,
    [string]$ExpectedReferenceRevision,
    [string]$ExpectedReferenceSha256,
    [long]$ExpectedReferenceSizeBytes,
    [switch]$ObserveReference5080Capacity,
    [string]$ReferenceAdapterPciDeviceId,
    [ValidateRange(1,168)][int]$MaximumMeasurementAgeHours = 24
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'reviewed-local-observation.ps1')

function New-ShortlistGate([string]$status, [string]$reason) { @{ status = $status; reason = $reason } }

function New-ShortlistReport {
    [ordered]@{
        schemaVersion = 1
        scenario = 'existing-reviewed-standard-shortlist'
        status = 'NOT RUN'
        gates = [ordered]@{
            nativeRunner = New-ShortlistGate 'NOT RUN' 'native-windows-amd64-required'
            reviewedInput = New-ShortlistGate 'NOT RUN' 'operator-review-required'
            coreRead = New-ShortlistGate 'NOT RUN' 'no-local-read'
            shortlistReceipt = New-ShortlistGate 'NOT RUN' 'no-reviewed-receipt'
            incumbentComparison = New-ShortlistGate 'NOT RUN' 'no-measured-pair'
            expectedOutcome = New-ShortlistGate 'NOT RUN' 'no-reviewed-outcome'
            nativeUi = New-ShortlistGate 'NOT RUN' 'requires-separate-ui-observation'
            physicalBenchmark = New-ShortlistGate 'NOT RUN' 'does-not-run-inference'
            candidateUseCustody = New-ShortlistGate 'NOT RUN' 'does-not-activate-or-load'
        }
    }
}

function New-ExactPairReport {
    $report = New-ShortlistReport
    $report.scenario = 'existing-exact-standard-chat-pair'
    $report.gates.Remove('shortlistReceipt')
    $report.gates.exactPairReceipt = New-ShortlistGate 'NOT RUN' 'no-exact-whole-proof-receipt'
    return $report
}

function Test-ExactPairRevision($value) {
    $value -is [string] -and $value -cmatch '\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z'
}

function Test-ExactPairDigest($value) { $value -is [string] -and $value -cmatch '\A[0-9a-f]{64}\z' }

function Test-ExactPublisherCandidateKey($key, $repo, $revision, $path) {
    if (-not (Test-ExactPairDigest $key) -or -not (Test-ExactPairRevision $revision) -or
        $repo -isnot [string] -or $repo.Length -gt 193 -or $repo.Contains('..') -or
        $repo -cnotmatch '\A[A-Za-z0-9](?:[A-Za-z0-9_.-]{0,94}[A-Za-z0-9])?/[A-Za-z0-9](?:[A-Za-z0-9_.-]{0,94}[A-Za-z0-9])?\z' -or
        $path -isnot [string] -or $path.Length -gt 512 -or $path -notmatch '[.]gguf$') { return $false }
    $parts = $path.Split('/')
    if ($parts.Length -gt 16) { return $false }
    foreach ($part in $parts) {
        if ($part.Length -lt 1 -or $part.Length -gt 240 -or $part -cne $part.Trim() -or
            $part.EndsWith('.') -or $part -match '[\\"<>:|?*#%\p{Cc}]') { return $false }
    }
    # Match the Core discovery identity (provider, exact repo, pinned revision,
    # exact publisher file), not the local file name or any current branch.
    try { $bytes = [Text.UTF8Encoding]::new($false, $true).GetBytes("huggingface`n$repo`n$revision`n$path") }
    catch [Text.EncoderFallbackException] { return $false }
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant() -ceq $key
}

function Test-ExactPairInputFresh($issued, [DateTimeOffset]$now) {
    $null -ne $issued -and $now.Offset -eq [TimeSpan]::Zero -and
        $issued -le $now -and ($now - $issued) -le [TimeSpan]::FromMinutes(15)
}

function Convert-ExactPairInput([byte[]]$bytes, [DateTimeOffset]$now) {
    if ($bytes.Length -lt 2 -or $bytes.Length -gt 4096) { throw 'invalid-reviewed-pair-input' }
    $profile = Convert-ShortlistJson $bytes
    $required = @('schemaVersion', 'issuedUtc', 'candidateKey', 'managedFileName', 'publisherRepository',
        'publisherRevision', 'publisherFile', 'publisherSha256', 'publisherSizeBytes', 'referenceCandidateKey',
        'referenceManagedFileName', 'referenceRevision', 'referenceSha256', 'referenceSizeBytes')
    if ($profile.Count -ne $required.Count) { throw 'invalid-reviewed-pair-input' }
    foreach ($field in $required) {
        if (-not $profile.ContainsKey($field)) { throw 'invalid-reviewed-pair-input' }
    }
    $issued = Get-ShortlistUtc $profile['issuedUtc']
    if (-not (Test-ShortlistInt $profile['schemaVersion']) -or $profile['schemaVersion'] -ne 1 -or
        -not (Test-ExactPairInputFresh $issued $now)) { throw 'invalid-reviewed-pair-input' }
    if (-not (Test-ExactPublisherCandidateKey $profile['candidateKey'] $profile['publisherRepository'] $profile['publisherRevision'] $profile['publisherFile']) -or
        -not (Test-ExactPairDigest $profile['publisherSha256']) -or -not (Test-ExactPairDigest $profile['referenceCandidateKey']) -or
        -not (Test-ExactPairDigest $profile['referenceSha256']) -or -not (Test-ExactPairRevision $profile['referenceRevision']) -or
        -not (Test-ShortlistFileName $profile['managedFileName']) -or -not (Test-ShortlistFileName $profile['referenceManagedFileName']) -or
        $profile['managedFileName'] -cne $profile['publisherFile'].Split('/')[-1] -or
        $profile['publisherFile'] -match '[\p{Cf}\p{Cs}]' -or $profile['referenceManagedFileName'] -match '[\p{Cf}\p{Cs}]' -or
        $profile['candidateKey'] -ceq $profile['referenceCandidateKey'] -or $profile['publisherSha256'] -ceq $profile['referenceSha256'] -or
        $profile['managedFileName'] -ieq $profile['referenceManagedFileName']) { throw 'invalid-reviewed-pair-input' }
    foreach ($field in @('publisherSizeBytes', 'referenceSizeBytes')) {
        if (-not (Test-ShortlistInt $profile[$field]) -or $profile[$field] -le 0 -or $profile[$field] -gt 16GB) {
            throw 'invalid-reviewed-pair-input'
        }
    }
    return @{ profile = $profile; issued = $issued }
}

function Read-ExactPairInput([string]$path) {
    $file = Get-FixedShortlistFile $path
    if ($file.Extension -ine '.json') { throw 'invalid-reviewed-pair-input' }
    $stamp = $file.LastWriteTimeUtc
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 2 -or $stream.Length -gt 4096) { throw 'invalid-reviewed-pair-input' }
        $bytes = [byte[]]::new([int]$stream.Length)
        $stream.ReadExactly($bytes, 0, $bytes.Length)
        if ($stream.ReadByte() -ne -1) { throw 'invalid-reviewed-pair-input' }
        $current = Get-FixedShortlistFile $file.FullName
        if ($current.LastWriteTimeUtc -ne $stamp -or $current.Length -ne $bytes.Length) { throw 'invalid-reviewed-pair-input' }
        return (Convert-ExactPairInput $bytes ([DateTimeOffset]::UtcNow))
    } finally { $stream.Dispose() }
}

function Test-ExactPairPin($pin, [string]$digest, [long]$bytes) {
    $pin -is [Collections.IDictionary] -and $pin.Count -eq 2 -and
        (Test-ExactPairDigest $pin['sha256']) -and $pin['sha256'] -ceq $digest -and
        (Test-ShortlistInt $pin['sizeBytes']) -and $pin['sizeBytes'] -eq $bytes
}

function Test-ExactReviewedPair($reply, $request, $reference, [int]$maximumAgeHours,
    [DateTimeOffset]$start, [DateTimeOffset]$finish) {
    $notRun = { param($reason) @{ status = 'NOT RUN'; reason = $reason } }
    $fail = @{ status = 'FAIL'; reason = 'invalid-exact-pair-receipt' }
    if ($reply -isnot [Collections.IDictionary] -or
        $reply['requiresHumanReview'] -isnot [bool] -or -not $reply['requiresHumanReview']) { return $fail }
    foreach ($guard in @('isRecommendation', 'promotionPerformed', 'routingChanged')) {
        if ($reply[$guard] -isnot [bool] -or $reply[$guard]) { return $fail }
    }
    foreach ($field in @('disposition','reasonCode','interpretation')) { if ($reply[$field] -isnot [string]) { return $fail } }
    $witness = $reply['recommendationProofWitness']
    $proofState = $reply['recommendationProofStatus']
    if ($null -ne $proofState -and $proofState -isnot [string]) { return $fail }
    if ($reply['disposition'] -ceq 'NoWinner') {
        if ($null -ne $witness -or $reply['interpretation'] -cne 'no_candidate_recommendation' -or
            ($null -ne $proofState -and $proofState -cne 'not_applicable')) { return $fail }
        return (& $notRun 'no-winner-without-exact-pair-witness')
    }
    if ($reply['disposition'] -cne 'CandidateMeetsReferenceMargin' -or
        $reply['reasonCode'] -cne 'candidate_meets_reference_margin' -or $reply['capability'] -isnot [string] -or
        $reply['capability'] -cne 'chat.general.v1' -or
        $reply['interpretation'] -cne 'configured_policy_margin_met_requires_human_review' -or
        $null -ne $reply['evidenceRecovery']) { return $fail }
    if (-not (Test-ExactPairPin $reply['reviewedPublisherPin'] $request.reviewedPublisherSha256 $request.reviewedPublisherSizeBytes)) {
        return (& $notRun 'reviewed-challenger-pin-unconfirmed')
    }
    if ($null -ne $reply['manualPinReason']) { return (& $notRun 'unexpected-manual-selection-scope') }
    if ($proofState -cne 'available') {
        if ($null -ne $witness -or ($null -ne $proofState -and $proofState -cnotin @('busy','unavailable'))) { return $fail }
        return (& $notRun 'whole-proof-witness-unavailable')
    }
    if ($witness -isnot [Collections.IDictionary] -or $witness.Count -ne 5 -or
        -not (Test-ExactPairDigest $witness['proofSha256']) -or
        -not (Test-ExactPairDigest $witness['referenceCandidateKey']) -or
        -not (Test-ShortlistFileName $witness['referenceManagedFileName']) -or
        -not (Test-ExactPairRevision $witness['referenceRevision'])) { return $fail }
    if ($witness['referenceCandidateKey'] -cne $reference.key -or
        $witness['referenceManagedFileName'] -cne $reference.file -or
        $witness['referenceRevision'] -cne $reference.revision -or
        -not (Test-ExactPairPin $witness['referencePublisherPin'] $reference.sha256 $reference.sizeBytes)) {
        return (& $notRun 'reviewed-incumbent-pin-unconfirmed')
    }
    $speed = $reply['decodeSpeed']
    if ($null -eq $speed) { return (& $notRun 'comparable-saved-speed-unavailable') }
    if ($speed -isnot [Collections.IDictionary] -or $null -ne $speed['unmetLatencyMargin']) { return $fail }
    $candidateAt = Get-ShortlistUtc $speed['candidateRecordedUtc']
    $referenceAt = Get-ShortlistUtc $speed['referenceRecordedUtc']
    $verified = Get-ShortlistUtc $speed['verifiedUtc']
    if ($null -eq $candidateAt -or $null -eq $referenceAt -or $null -eq $verified -or
        $candidateAt -gt $verified -or $referenceAt -gt $verified) { return $fail }
    if ($start.Offset -ne [TimeSpan]::Zero -or $finish.Offset -ne [TimeSpan]::Zero -or
        $verified -lt $start -or $verified -gt $finish) { return (& $notRun 'timing-not-bound-to-this-read') }
    if ($verified - $candidateAt -gt [TimeSpan]::FromHours($maximumAgeHours) -or
        $verified - $referenceAt -gt [TimeSpan]::FromHours($maximumAgeHours)) {
        return (& $notRun 'saved-speed-outside-requested-pilot-age')
    }
    $challenger = $speed['candidateTokensPerSecond']; $incumbent = $speed['referenceTokensPerSecond']
    foreach ($rate in @($challenger, $incumbent)) {
        if ((-not (Test-ShortlistInt $rate) -and $rate -isnot [double]) -or
            -not [double]::IsFinite($rate) -or $rate -le 0) { return $fail }
    }
    $expectedOrder = if ($challenger -gt $incumbent) { 'HigherCandidateMeasuredThroughput' }
        elseif ($challenger -lt $incumbent) { 'HigherReferenceMeasuredThroughput' } else { 'EqualMeasuredThroughput' }
    if ($speed['order'] -isnot [string] -or $speed['order'] -cne $expectedOrder) { return $fail }
    return @{ status = 'PASS'; reason = 'exact-whole-pair-and-saved-speed'; observation = [ordered]@{
        candidateTokensPerSecond = $challenger; incumbentTokensPerSecond = $incumbent
        candidateRecordedUtc = $candidateAt; incumbentRecordedUtc = $referenceAt; verifiedUtc = $verified
        maximumMeasurementAgeHours = $maximumAgeHours; decodeSpeedOrder = $expectedOrder
    } }
}

# Existing status makes the physical inventory and selected accelerator
# independent fields. Boot-scoped adapter LUID is intentionally not exported;
# use one unambiguous owner-reviewed PCI/model row, and compare the observations
# without emitting identity fields or claiming physical continuity between reads.
function Get-Reference5080Capacity($status, [int]$expectedPciDeviceId) {
    if ($expectedPciDeviceId -le 0 -or $expectedPciDeviceId -gt 65535 -or
        $status -isnot [Collections.IDictionary] -or
        $status['gpuInventoryAvailable'] -isnot [bool] -or -not $status['gpuInventoryAvailable'] -or
        $status['gpuInventorySource'] -isnot [string] -or $status['gpuInventorySource'] -cne 'dxgi' -or $null -ne $status['gpuInventoryError'] -or
        $status['gamingActive'] -isnot [bool] -or $status['gamingActive'] -or
        $status['gamingShutdownPending'] -isnot [bool] -or $status['gamingShutdownPending']) { return $null }
    $profile = $status['acceleratorProfile']
    if ($profile -isnot [Collections.IDictionary] -or
        $profile['gpuPresent'] -isnot [bool] -or -not $profile['gpuPresent'] -or
        $profile['acceleratorEligible'] -isnot [bool] -or -not $profile['acceleratorEligible'] -or
        $profile['sharedMemoryPrimary'] -isnot [bool] -or $profile['sharedMemoryPrimary'] -or
        $profile['vendor'] -isnot [string] -or $profile['vendor'] -cne 'nvidia' -or
        $profile['backend'] -isnot [string] -or $profile['backend'] -cne 'text-cuda' -or
        $profile['inventorySource'] -isnot [string] -or $profile['inventorySource'] -cne 'dxgi' -or
        $profile['adapterName'] -isnot [string] -or $profile['adapterName'] -cne 'NVIDIA GeForce RTX 5080' -or
        -not (Test-ShortlistInt $profile['dedicatedVideoMemoryBytes'])) { return $null }
    $rows = $status['gpuAdapters']
    if ($rows -isnot [Collections.IList] -or $rows.Count -lt 1 -or $rows.Count -gt 32) { return $null }
    $selected = $null
    $seen = [Collections.Generic.HashSet[int]]::new()
    foreach ($row in $rows) {
        if ($row -isnot [Collections.IDictionary] -or $row['isSoftware'] -isnot [bool] -or
            -not (Test-ShortlistInt $row['index']) -or $row['index'] -lt 0 -or $row['index'] -gt 63 -or
            -not $seen.Add([int]$row['index']) -or -not (Test-ShortlistInt $row['vendorId']) -or
            -not (Test-ShortlistInt $row['deviceId']) -or $row['name'] -isnot [string]) { return $null }
        if ($row['vendorId'] -ne 0x10de -or
            ($row['deviceId'] -ne $expectedPciDeviceId -and $row['name'] -ine $profile['adapterName'])) { continue }
        $bytes = $row['dedicatedVideoMemoryBytes']
        $driver = $row['driverVersion']
        if ($null -ne $selected -or $row['isSoftware'] -or
            $row['deviceId'] -ne $expectedPciDeviceId -or $row['name'] -cne $profile['adapterName'] -or
            -not (Test-ShortlistInt $bytes) -or $bytes -lt (31 * 512MB) -or $bytes -gt 16GB -or
            $bytes -ne $profile['dedicatedVideoMemoryBytes'] -or $driver -isnot [string] -or
            $driver -cnotmatch '\A[0-9]{1,5}(?:[.][0-9]{1,5}){3}\z') { return $null }
        $selected = @{ ordinal = $row['index']; bytes = $bytes; driver = $driver }
    }
    return $selected
}

function New-ReferenceCapacityRequest($peer) {
    $message = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get,
        [uri]::new($peer.uri, '/api/v1/runtime/status'))
    try {
        $message.Headers.Add('X-PaRuX-Token', $peer.token)
        $message.Headers.CacheControl = [Net.Http.Headers.CacheControlHeaderValue]::new()
        $message.Headers.CacheControl.NoCache = $true
        return $message
    } catch { $message.Dispose(); throw }
}

function Read-ReferenceCapacityReply($peer) {
    $handler = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::CreateHandler(
        $peer.uri.Port, $peer.pid, $peer.start, $peer.image)
    $client = [Net.Http.HttpClient]::new($handler)
    $budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
    try {
        $message = New-ReferenceCapacityRequest $peer
        try {
            $response = $client.SendAsync($message, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $budget.Token).GetAwaiter().GetResult()
            try { return ,(Read-ShortlistResponseEnvelope $response $budget.Token (64 * 1024)) }
            finally { $response.Dispose() }
        } finally { $message.Dispose() }
    } finally { $budget.Dispose(); $client.Dispose() }
}

function Invoke-ExactPairObservation($report, $request, $reference, [int]$maximumAgeHours,
    [scriptblock]$readPeer, [scriptblock]$readReceipt, $profileIssued = $null,
    [scriptblock]$utcNow = { [DateTimeOffset]::UtcNow },
    [scriptblock]$readReferenceCapacity = $null, [int]$expectedPciDeviceId = 0) {
    function Test-CurrentExactPairInput {
        if ($null -eq $profileIssued -or (Test-ExactPairInputFresh $profileIssued (& $utcNow))) { return $true }
        $report.gates.reviewedInput = New-ShortlistGate 'NOT RUN' 'reviewed-pair-input-expired'
        return $false
    }
    try {
        if (-not (Test-CurrentExactPairInput)) { return $report }
        $peer = & $readPeer
        if (-not (Test-SameShortlistPeer $peer (& $readPeer)) -or -not (Test-CurrentExactPairInput)) { return $report }
        $before = $null
        if ($null -ne $readReferenceCapacity) {
            $before = Get-Reference5080Capacity (& $readReferenceCapacity $peer) $expectedPciDeviceId
            if ($null -eq $before) {
                $report.gates.referenceCapacity = New-ShortlistGate 'NOT RUN' 'reference-dxgi-capacity-not-confirmed'
                return $report
            }
            if (-not (Test-SameShortlistPeer $peer (& $readPeer)) -or -not (Test-CurrentExactPairInput)) { return $report }
        }
        $receipt = & $readReceipt $peer $request
        if (-not (Test-CurrentExactPairInput)) { return $report }
        if (-not (Test-SameShortlistPeer $peer (& $readPeer))) {
            $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'reviewed-core-changed'
            return $report
        }
        if (-not (Test-CurrentExactPairInput)) { return $report }
        if ($null -ne $readReferenceCapacity) {
            $after = Get-Reference5080Capacity (& $readReferenceCapacity $peer) $expectedPciDeviceId
            if (-not (Test-SameShortlistPeer $peer (& $readPeer))) {
                $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'reviewed-core-changed'
                return $report
            }
            if (-not (Test-CurrentExactPairInput)) { return $report }
            if ($null -eq $after -or $before.ordinal -ne $after.ordinal -or $before.bytes -ne $after.bytes -or
                $before.driver -cne $after.driver) {
                $report.gates.referenceCapacity = New-ShortlistGate 'NOT RUN' 'reference-dxgi-capacity-changed'
                return $report
            }
            $report.gates.referenceCapacity = New-ShortlistGate 'PASS' 'matching-selected-dxgi-dedicated-capacity'
        }
        $report.gates.coreRead = New-ShortlistGate 'PASS' 'same-local-core-before-and-after-read'
        $checked = if ($receipt.ContainsKey('invalidEnvelope')) {
            @{ status = 'FAIL'; reason = 'invalid-local-response-envelope' }
        } else { Test-ExactReviewedPair $receipt.reply $request $reference $maximumAgeHours $receipt.start $receipt.finish }
        $report.status = $checked.status
        $report.gates.exactPairReceipt = New-ShortlistGate $checked.status $checked.reason
        if ($report.status -ceq 'PASS') {
            $report.gates.incumbentComparison = New-ShortlistGate 'PASS' 'comparable-saved-exact-pair'
            $report.gates.expectedOutcome = New-ShortlistGate 'PASS' 'exact-saved-pair-observed'
            $report.observation = $checked.observation
            if ($null -ne $before) { $report.observation.referenceDedicatedVideoMemoryBytes = $before.bytes }
        }
    } catch { $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'local-core-read-could-not-be-confirmed' }
    return $report
}

function New-CandidateFileReport {
    [ordered]@{
        schemaVersion = 1
        scenario = 'existing-reviewed-standard-candidate-file'
        status = 'NOT RUN'
        gates = [ordered]@{
            nativeRunner = New-ShortlistGate 'NOT RUN' 'native-windows-amd64-required'
            reviewedInput = New-ShortlistGate 'NOT RUN' 'operator-review-required'
            coreRead = New-ShortlistGate 'NOT RUN' 'no-local-read'
            fileCheckReceipt = New-ShortlistGate 'NOT RUN' 'no-reviewed-receipt'
            fileBytes = New-ShortlistGate 'NOT RUN' 'no-confirmed-byte-observation'
            expectedOutcome = New-ShortlistGate 'NOT RUN' 'no-reviewed-outcome'
            nativeUi = New-ShortlistGate 'NOT RUN' 'requires-separate-ui-observation'
            physicalBenchmark = New-ShortlistGate 'NOT RUN' 'does-not-run-inference'
            candidateUseCustody = New-ShortlistGate 'NOT RUN' 'does-not-activate-or-load'
        }
    }
}

function Test-ShortlistDigest($value) { $value -is [string] -and $value -cmatch '^[0-9a-f]{64}$' }

function Test-ShortlistFileName($name) {
    $name -is [string] -and $name.Length -le 240 -and
        $name -match '^[^\\/:"<>|?*\p{Cc}]+[.]gguf$' -and $name -ceq $name.Trim() -and $name -cne '.gguf'
}

function Test-AllowedShortlistNoWinner([string]$reason) {
    $reason -cin @('active_reference_unavailable', 'policy_not_configured', 'quality_insufficient_runs',
        'quality_below_reliability_floor', 'candidate_quality_below_incumbent',
        'performance_evidence_incomplete_or_incomparable', 'performance_cache_conditions_differ', 'performance_cache_conditions_unverified',
        'completion_latency_censored', 'shortlist_decode_measurement_unavailable',
        'candidate_does_not_meet_reference_margin', 'measured_throughput_tied', 'no_unique_policy_qualified_leader')
}

function Test-FinalShortlistReply($reply, $request, [string]$reference,
    [DateTimeOffset]$start, [DateTimeOffset]$finish) {
    $notRun = { param($reason) @{ valid = $false; measured = $false; status = 'NOT RUN'; reason = $reason } }
    $fail = { @{ valid = $false; measured = $false; status = 'FAIL'; reason = 'invalid-reviewed-shortlist-receipt' } }
    $reason = $reply['reasonCode']
    $disposition = $reply['disposition']
    $items = $reply['items']
    if ($items -isnot [array] -or $disposition -cnotin @('NoWinner','ReviewOnly') -or
        $null -ne $reply['evidenceRecoveryItems'] -or $reason -isnot [string]) { return (& $fail) }
    if ($items.Count -eq 0) {
        if ($disposition -cne 'NoWinner' -or $null -ne $reply['verifiedUtc'] -or $null -ne $reply['workloadId'] -or
            $null -ne $reply['workloadVersion'] -or $null -ne $reply['reviewCandidateKey']) { return (& $fail) }
        $recovery = $reply['evidenceRecovery']
        $recoveryKey = $reply['evidenceRecoveryChallengerKey']
        if ($null -ne $recovery) {
            if ($recovery -isnot [Collections.IDictionary]) { return (& $fail) }
            $side = $recovery['side']
            $need = $recovery['need']
            if ($side -cnotin @('incumbent','challenger','both') -or
                ($side -ceq 'incumbent' -and $null -ne $recoveryKey) -or
                ($side -cne 'incumbent' -and $recoveryKey -cne $request.candidateKey) -or
                -not (($reason -ceq 'quality_insufficient_runs' -and $need -ceq 'fresh_quality_runs') -or
                    ($reason -ceq 'performance_evidence_incomplete_or_incomparable' -and $need -ceq 'completed_performance'))) { return (& $fail) }
        } elseif ($null -ne $recoveryKey) { return (& $fail) }
        if ($reason -cin @('comparison_core_changed','comparison_scope_changed','comparison_environment_not_exact',
                'measurement_time_inconsistent','shortlist_time_budget_exceeded','not_current_trending_cohort',
                'trending_cohort_changed','shortlist_reviewed_pin_changed','installed_candidate_unavailable',
                'publisher_pin_unavailable','comparison_identity_changed')) { return (& $notRun 'current-evidence-unavailable') }
        if (-not (Test-AllowedShortlistNoWinner $reason) -or $reason -cin @('measured_throughput_tied','no_unique_policy_qualified_leader')) {
            return (& $notRun 'no-supported-refusal-for-this-check')
        }
        return @{ valid = $true; measured = $false; status = 'PASS'; reason = $reason; disposition = 'NoWinner' }
    }
    if ($items.Count -ne 2 -or $null -ne $reply['evidenceRecovery'] -or $null -ne $reply['evidenceRecoveryChallengerKey'] -or
        $reply['workloadId'] -cne 'parux.chat.instruction_following.performance' -or
        -not (Test-ShortlistInt $reply['workloadVersion']) -or $reply['workloadVersion'] -ne 3) { return (& $fail) }
    $verified = Get-ShortlistUtc $reply['verifiedUtc']
    if ($null -eq $verified -or $verified -lt $start -or $verified -gt $finish) { return (& $notRun 'timing-not-bound-to-this-read') }
    $challenger = $null; $incumbent = $null
    foreach ($row in $items) {
        if ($row -isnot [Collections.IDictionary] -or -not (Test-ShortlistDigest $row['candidateKey']) -or
            $row['reference'] -isnot [bool] -or $row['meetsPolicyMargin'] -isnot [bool]) { return (& $fail) }
        $rate = $row['decodeTokensPerSecond']
        $at = Get-ShortlistUtc $row['measuredUtc']
        if ((-not (Test-ShortlistInt $rate) -and $rate -isnot [double]) -or -not [double]::IsFinite($rate) -or
            $rate -le 0 -or $null -eq $at -or $at -gt $verified) { return (& $fail) }
        if ($row['reference']) {
            if ($null -ne $incumbent -or $row['meetsPolicyMargin'] -or $null -ne $row['reviewedPublisherPin'] -or
                $null -ne $row['unmetLatencyMargin']) { return (& $fail) }
            if ($row['candidateKey'] -cne $reference) { return (& $notRun 'reviewed-incumbent-changed') }
            $incumbent = $row
        } else {
            $pin = $row['reviewedPublisherPin']
            if ($null -ne $challenger -or $row['candidateKey'] -cne $request.candidateKey -or
                $pin -isnot [Collections.IDictionary] -or $pin['sha256'] -cne $request.reviewedPublisherSha256 -or
                -not (Test-ShortlistInt $pin['sizeBytes']) -or $pin['sizeBytes'] -ne $request.reviewedPublisherSizeBytes -or
                ($row['meetsPolicyMargin'] -and $null -ne $row['unmetLatencyMargin']) -or
                (-not $row['meetsPolicyMargin'] -and $row['unmetLatencyMargin'] -cnotin @('first_token','completion','both'))) { return (& $fail) }
            $challenger = $row
        }
    }
    if ($null -eq $challenger -or $null -eq $incumbent -or $items[0]['decodeTokensPerSecond'] -lt $items[1]['decodeTokensPerSecond']) {
        return (& $fail)
    }
    $expectedReason = if ($challenger['decodeTokensPerSecond'] -eq $incumbent['decodeTokensPerSecond']) {
        'measured_throughput_tied'
    } elseif ($challenger['decodeTokensPerSecond'] -gt $incumbent['decodeTokensPerSecond'] -and $challenger['meetsPolicyMargin']) {
        'one_meets_policy_for_review'
    } else { 'no_unique_policy_qualified_leader' }
    $reviewable = $expectedReason -ceq 'one_meets_policy_for_review'
    if ($reason -cne $expectedReason -or $reviewable -ne ($disposition -ceq 'ReviewOnly') -or
        ($reviewable -and $reply['reviewCandidateKey'] -cne $request.candidateKey) -or
        (-not $reviewable -and $null -ne $reply['reviewCandidateKey'])) { return (& $fail) }
    return @{ valid = $true; measured = $true; status = 'PASS'; reason = $reason; disposition = $disposition }
}

function New-ReviewedShortlistRequest($peer, $request, [bool]$trending, [bool]$exactPair = $false) {
    $route = '/api/v1/models/candidate-utility/measured-shortlist'
    if ($exactPair) { $route = '/api/v1/models/candidate-utility/compare' }
    elseif ($trending) { $route += '?cohort=trending' }
    $message = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, [uri]::new($peer.uri, $route))
    try {
        $message.Headers.Add('X-PaRuX-Token', $peer.token)
        $json = if ($exactPair) { ConvertTo-Json -InputObject $request -Depth 3 -Compress }
            else { ConvertTo-Json -InputObject @($request) -Depth 3 -Compress }
        $message.Content = [Net.Http.StringContent]::new($json, [Text.Encoding]::UTF8, 'application/json')
        return $message
    } catch { $message.Dispose(); throw }
}

function Read-ReviewedShortlistReply($peer, $request, [bool]$trending, [bool]$exactPair = $false) {
    # The existing attestation checks the established socket before HTTP
    # bytes (including the credential) can be sent. A port check is not enough.
    $handler = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::CreateHandler(
        $peer.uri.Port, $peer.pid, $peer.start, $peer.image)
    $client = [Net.Http.HttpClient]::new($handler)
    $budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(35))
    try {
        $message = New-ReviewedShortlistRequest $peer $request $trending $exactPair
        try {
            $start = [DateTimeOffset]::UtcNow
            $response = $client.SendAsync($message, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $budget.Token).GetAwaiter().GetResult()
            try {
                $parsed = Read-ShortlistResponseEnvelope $response $budget.Token
                return @{ reply = $parsed; start = $start; finish = [DateTimeOffset]::UtcNow }
            } finally { $response.Dispose() }
        } finally { $message.Dispose() }
    } catch [IO.InvalidDataException] {
        return @{ invalidEnvelope = $true }
    } finally { $budget.Dispose(); $client.Dispose() }
}

function Invoke-ShortlistObservation($report, $request, [string]$reference, [string]$expect, [string]$expectedReason,
    [bool]$trending, [scriptblock]$readPeer, [scriptblock]$readReceipt) {
    try {
        $peer = & $readPeer
        if (-not (Test-SameShortlistPeer $peer (& $readPeer))) { return $report }
        $receipt = & $readReceipt $peer $request $trending
        if (-not (Test-SameShortlistPeer $peer (& $readPeer))) {
            $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'reviewed-core-changed'
            return $report
        }
        $report.gates.coreRead = New-ShortlistGate 'PASS' 'same-local-core-before-and-after-read'
        if ($receipt.ContainsKey('invalidEnvelope')) {
            $report.status = 'FAIL'
            $report.gates.shortlistReceipt = New-ShortlistGate 'FAIL' 'invalid-local-response-envelope'
            return $report
        }
        $checked = Test-FinalShortlistReply $receipt.reply $request $reference $receipt.start $receipt.finish
        $report.gates.shortlistReceipt = New-ShortlistGate $checked.status $checked.reason
        if (-not $checked.valid) { $report.status = $checked.status; return $report }
        if ($checked.measured) { $report.gates.incumbentComparison = New-ShortlistGate 'PASS' 'comparable-saved-exact-pair' }
        if ($checked.disposition -ceq $expect -and ($expect -ceq 'ReviewOnly' -or $checked.reason -ceq $expectedReason)) {
            $report.gates.expectedOutcome = New-ShortlistGate 'PASS' 'observed-reviewed-outcome'
            $report.status = 'PASS'
        } else {
            $report.gates.expectedOutcome = New-ShortlistGate 'FAIL' 'did-not-observe-requested-outcome'
            $report.status = 'FAIL'
        }
    } catch { $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'local-core-read-could-not-be-confirmed' }
    return $report
}

function Read-ReviewedCandidateFileResponse([Net.Http.HttpResponseMessage]$response, [Threading.CancellationToken]$ct) {
    $ct.ThrowIfCancellationRequested()
    switch ([int]$response.StatusCode) {
        409 { return @{ notRun = 'gaming-active' } }
        429 { return @{ notRun = 'local-file-read-busy' } }
        404 { return @{ notRun = 'candidate-file-route-unavailable' } }
        403 { return @{ notRun = 'owner-read-not-admitted' } }
    }
    if ($response.StatusCode -ne [Net.HttpStatusCode]::OK) {
        if ($response.IsSuccessStatusCode) { return @{ invalidEnvelope = $true } }
        return @{ notRun = 'local-file-read-not-admitted' }
    }

    try {
        $body = Read-ShortlistResponseEnvelope $response $ct 128
        if ($body.Count -ne 1 -or -not $body.ContainsKey('status') -or
            $body['status'] -isnot [string] -or $body['status'] -cnotin @('matched', 'mismatch', 'unavailable', 'timed_out')) {
            return @{ invalidEnvelope = $true }
        }
        if ($body['status'] -ceq 'timed_out') { return @{ notRun = 'local-file-read-timed-out' } }
        return @{ observation = $body['status'] }
    } catch [IO.InvalidDataException] { return @{ invalidEnvelope = $true } }
}

function New-ReviewedCandidateFileRequest($peer, $request) {
    $message = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post,
        [uri]::new($peer.uri, '/api/v1/models/candidate-utility/check-local-file'))
    try {
        $message.Headers.Add('X-PaRuX-Token', $peer.token)
        $message.Content = [Net.Http.StringContent]::new(
            (ConvertTo-Json -InputObject $request -Depth 3 -Compress), [Text.Encoding]::UTF8, 'application/json')
        return $message
    } catch { $message.Dispose(); throw }
}

function Read-ReviewedCandidateFileReply($peer, $request) {
    $handler = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::CreateHandler(
        $peer.uri.Port, $peer.pid, $peer.start, $peer.image)
    $client = [Net.Http.HttpClient]::new($handler)
    $budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(35))
    try {
        $message = New-ReviewedCandidateFileRequest $peer $request
        try {
            $response = $client.SendAsync($message, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $budget.Token).GetAwaiter().GetResult()
            try { return (Read-ReviewedCandidateFileResponse $response $budget.Token) }
            finally { $response.Dispose() }
        } finally { $message.Dispose() }
    } finally { $budget.Dispose(); $client.Dispose() }
}

function Invoke-CandidateFileObservation($report, $request, [string]$expectFile, [scriptblock]$readPeer, [scriptblock]$readReceipt) {
    try {
        $peer = & $readPeer
        if (-not (Test-SameShortlistPeer $peer (& $readPeer))) {
            $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'reviewed-core-changed'
            return $report
        }
        $receipt = & $readReceipt $peer $request
        if (-not (Test-SameShortlistPeer $peer (& $readPeer))) {
            $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'reviewed-core-changed'
            return $report
        }
        $report.gates.coreRead = New-ShortlistGate 'PASS' 'same-local-core-before-and-after-read'
        if ($receipt.ContainsKey('invalidEnvelope')) {
            $report.gates.fileCheckReceipt = New-ShortlistGate 'FAIL' 'invalid-local-file-response'
            $report.status = 'FAIL'
            return $report
        }
        if ($receipt.ContainsKey('notRun')) {
            $report.gates.fileCheckReceipt = New-ShortlistGate 'NOT RUN' $receipt.notRun
            return $report
        }
        $report.gates.fileCheckReceipt = New-ShortlistGate 'PASS' 'bounded-reviewed-file-receipt'
        switch -CaseSensitive ($receipt.observation) {
            'matched' { $report.gates.fileBytes = New-ShortlistGate 'PASS' 'opened-file-bytes-matched-publisher' }
            'mismatch' { $report.gates.fileBytes = New-ShortlistGate 'FAIL' 'opened-file-bytes-differed-from-publisher' }
            'unavailable' { $report.gates.fileBytes = New-ShortlistGate 'NOT RUN' 'file-byte-observation-unconfirmed' }
            default { throw 'unsupported-file-result' }
        }
        if ($receipt.observation -ceq $expectFile.ToLowerInvariant()) {
            $report.gates.expectedOutcome = New-ShortlistGate 'PASS' 'observed-requested-file-outcome'
            # Overall result is scenario acceptance, not a byte integrity or runtime readiness label.
            $report.status = 'PASS'
        } else {
            $report.gates.expectedOutcome = New-ShortlistGate 'FAIL' 'different-file-outcome'
            $report.status = 'FAIL'
        }
    } catch { $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'local-core-read-could-not-be-confirmed' }
    return $report
}

$report = if ($ReviewExactExistingPair) { New-ExactPairReport } elseif ($CheckExistingCandidateFile) { New-CandidateFileReport } else { New-ShortlistReport }
[int]$expectedPciDeviceId = 0
if ($ObserveReference5080Capacity) {
    $report.gates.referenceCapacity = New-ShortlistGate 'NOT RUN' 'reference-dxgi-capacity-not-confirmed'
}
if (($ObserveReference5080Capacity -and (-not $ReviewExactExistingPair -or
         $ReferenceAdapterPciDeviceId -cnotmatch '\A[0-9a-fA-F]{4}\z' -or
         -not [int]::TryParse($ReferenceAdapterPciDeviceId, [Globalization.NumberStyles]::AllowHexSpecifier,
             [Globalization.CultureInfo]::InvariantCulture, [ref]$expectedPciDeviceId) -or $expectedPciDeviceId -eq 0)) -or
    (-not $ObserveReference5080Capacity -and $PSBoundParameters.ContainsKey('ReferenceAdapterPciDeviceId'))) {
    $report | ConvertTo-Json -Depth 5
    exit 2
}
try {
    . (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
    Assert-PaRuXNativeWindowsAmd64
    $report.gates.nativeRunner = New-ShortlistGate 'PASS' 'native-windows-amd64'
} catch { $report | ConvertTo-Json -Depth 5; exit 2 }
$profileIssued = $null
if ($PSBoundParameters.ContainsKey('ExactReviewedPairInputPath')) {
    if (-not $ReviewExactExistingPair -or -not $BootstrapPath -or -not $CoreExecutable -or
        $ReviewExistingEvidence -or $Trending -or $CheckExistingCandidateFile -or $Expect -or $ExpectFile -or $ExpectedNoWinnerReason) {
        $report | ConvertTo-Json -Depth 5; exit 2
    }
    $manualFields = @('CandidateKey', 'ManagedFileName', 'PublisherSha256', 'PublisherSizeBytes', 'ExpectedReferenceKey',
        'CandidatePublisherRepository', 'CandidatePublisherRevision', 'CandidatePublisherFile', 'ExpectedReferenceManagedFileName',
        'ExpectedReferenceRevision', 'ExpectedReferenceSha256', 'ExpectedReferenceSizeBytes')
    foreach ($field in $manualFields) {
        if ($PSBoundParameters.ContainsKey($field)) { $report | ConvertTo-Json -Depth 5; exit 2 }
    }
    try {
        $loadedPair = Read-ExactPairInput $ExactReviewedPairInputPath
        $profileIssued = $loadedPair.issued
        $profile = $loadedPair.profile
        $CandidateKey = $profile['candidateKey']
        $ManagedFileName = $profile['managedFileName']
        $PublisherSha256 = $profile['publisherSha256']
        $PublisherSizeBytes = $profile['publisherSizeBytes']
        $CandidatePublisherRepository = $profile['publisherRepository']
        $CandidatePublisherRevision = $profile['publisherRevision']
        $CandidatePublisherFile = $profile['publisherFile']
        $ExpectedReferenceKey = $profile['referenceCandidateKey']
        $ExpectedReferenceManagedFileName = $profile['referenceManagedFileName']
        $ExpectedReferenceRevision = $profile['referenceRevision']
        $ExpectedReferenceSha256 = $profile['referenceSha256']
        $ExpectedReferenceSizeBytes = $profile['referenceSizeBytes']
    } catch {
        $report.gates.reviewedInput = New-ShortlistGate 'NOT RUN' 'invalid-expired-or-nonlocal-reviewed-pair-input'
        $report | ConvertTo-Json -Depth 5; exit 2
    }
}
if (-not $BootstrapPath -or -not $CoreExecutable -or
    -not (Test-ShortlistDigest $CandidateKey) -or -not (Test-ShortlistDigest $PublisherSha256) -or
    -not (Test-ShortlistFileName $ManagedFileName) -or $PublisherSizeBytes -le 0 -or $PublisherSizeBytes -gt 16GB) {
    $report | ConvertTo-Json -Depth 5; exit 2
}
$exactInputs = $CandidatePublisherRepository -or $CandidatePublisherRevision -or $CandidatePublisherFile -or
    $ExpectedReferenceManagedFileName -or $ExpectedReferenceRevision -or $ExpectedReferenceSha256 -or $ExpectedReferenceSizeBytes -or
    $PSBoundParameters.ContainsKey('MaximumMeasurementAgeHours')
if ($ReviewExactExistingPair) {
    if ($ReviewExistingEvidence -or $CheckExistingCandidateFile -or $Trending -or $Expect -or $ExpectedNoWinnerReason -or $ExpectFile -or
        -not (Test-ExactPublisherCandidateKey $CandidateKey $CandidatePublisherRepository $CandidatePublisherRevision $CandidatePublisherFile) -or
        -not (Test-ExactPairDigest $PublisherSha256) -or -not (Test-ExactPairDigest $ExpectedReferenceKey) -or
        -not (Test-ExactPairDigest $ExpectedReferenceSha256) -or
        -not (Test-ShortlistFileName $ExpectedReferenceManagedFileName) -or -not (Test-ExactPairRevision $ExpectedReferenceRevision) -or
        $ExpectedReferenceSizeBytes -le 0 -or $ExpectedReferenceSizeBytes -gt 16GB -or
        $CandidateKey -ceq $ExpectedReferenceKey -or $PublisherSha256 -ceq $ExpectedReferenceSha256 -or
        $ManagedFileName -ieq $ExpectedReferenceManagedFileName) { $report | ConvertTo-Json -Depth 5; exit 2 }
    $report.gates.reviewedInput = New-ShortlistGate 'PASS' 'explicit-distinct-pinned-model-files'
} elseif ($exactInputs) {
    $report | ConvertTo-Json -Depth 5; exit 2
} elseif ($CheckExistingCandidateFile) {
    if ($ReviewExistingEvidence -or $Trending -or $ExpectedReferenceKey -or $Expect -or $ExpectedNoWinnerReason -or
        $ExpectFile -cnotin @('Matched','Mismatch','Unavailable')) { $report | ConvertTo-Json -Depth 5; exit 2 }
    $report.gates.reviewedInput = New-ShortlistGate 'PASS' 'one-explicit-pinned-candidate'
} else {
    if (-not $ReviewExistingEvidence -or $ExpectFile -or -not (Test-ShortlistDigest $ExpectedReferenceKey) -or
        $CandidateKey -ceq $ExpectedReferenceKey -or $Expect -cnotin @('ReviewOnly','NoWinner') -or
        ($Expect -ceq 'NoWinner' -and -not (Test-AllowedShortlistNoWinner $ExpectedNoWinnerReason)) -or
        ($Expect -ceq 'ReviewOnly' -and $ExpectedNoWinnerReason)) { $report | ConvertTo-Json -Depth 5; exit 2 }
    $report.gates.reviewedInput = New-ShortlistGate 'PASS' 'one-explicit-pinned-candidate-and-reference'
}
try {
    Add-Type -Path @((Join-Path $PSScriptRoot '../../src/PaRuX.Server/ConnectedPeerAttestation.cs'),
        (Join-Path $PSScriptRoot 'review-shortlist-attested-peer.cs')) -CompilerOptions '/nullable:enable' -ErrorAction Stop
} catch {
    $report.gates.coreRead = New-ShortlistGate 'NOT RUN' 'connected-peer-attestation-unavailable'
    $report | ConvertTo-Json -Depth 5
    exit 2
}
$request = [ordered]@{ candidateKey = $CandidateKey; managedFileName = $ManagedFileName
    reviewedPublisherSha256 = $PublisherSha256; reviewedPublisherSizeBytes = $PublisherSizeBytes }
if ($ReviewExactExistingPair) {
    $request.includeRecommendationProofWitness = $true
    $reference = @{ key = $ExpectedReferenceKey; file = $ExpectedReferenceManagedFileName; revision = $ExpectedReferenceRevision
        sha256 = $ExpectedReferenceSha256; sizeBytes = $ExpectedReferenceSizeBytes }
    $report = Invoke-ExactPairObservation $report $request $reference $MaximumMeasurementAgeHours {
        Read-ReviewedShortlistPeer $BootstrapPath $CoreExecutable
    } {
        param($peer, $selection)
        Read-ReviewedShortlistReply $peer $selection $false $true
    } -profileIssued $profileIssued -readReferenceCapacity $(if ($ObserveReference5080Capacity) {
        { param($peer) Read-ReferenceCapacityReply $peer }
    }) -expectedPciDeviceId $expectedPciDeviceId
} elseif ($CheckExistingCandidateFile) {
    $report = Invoke-CandidateFileObservation $report $request $ExpectFile {
        Read-ReviewedShortlistPeer $BootstrapPath $CoreExecutable
    } {
        param($peer, $selection)
        Read-ReviewedCandidateFileReply $peer $selection
    }
} else {
    $report = Invoke-ShortlistObservation $report $request $ExpectedReferenceKey $Expect $ExpectedNoWinnerReason ([bool]$Trending) {
        Read-ReviewedShortlistPeer $BootstrapPath $CoreExecutable
    } {
        param($peer, $selection, $useTrending)
        Read-ReviewedShortlistReply $peer $selection $useTrending
    }
}
$report | ConvertTo-Json -Depth 5
exit $(if ($report.status -ceq 'PASS') { 0 } elseif ($report.status -ceq 'FAIL') { 1 } else { 2 })
