#requires -Version 7.4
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
    [ValidateSet('Matched','Mismatch','Unavailable')][string]$ExpectFile
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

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

function Test-ShortlistInt($value) { $value -is [long] -or $value -is [int] }

function Get-ShortlistUtc($value) {
    if ($value -isnot [string] -or $value -cnotmatch '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:[.]\d{1,7})?(?:Z|[+]00:00)$') { return $null }
    $parsed = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse($value, [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::None, [ref]$parsed) -and $parsed -gt [DateTimeOffset]::UnixEpoch) { return $parsed }
    return $null
}

function Convert-ShortlistJsonValue([Text.Json.JsonElement]$node) {
    switch ($node.ValueKind) {
        Object {
            $result = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
            $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($property in $node.EnumerateObject()) {
                if (-not $keys.Add($property.Name)) { throw 'ambiguous-json-property' }
                $result.Add($property.Name, (Convert-ShortlistJsonValue $property.Value))
            }
            return ,$result
        }
        Array {
            $values = [Collections.Generic.List[object]]::new()
            foreach ($item in $node.EnumerateArray()) { $values.Add((Convert-ShortlistJsonValue $item)) }
            return ,($values.ToArray())
        }
        String { return $node.GetString() }
        Number {
            [long]$integral = 0
            if ($node.TryGetInt64([ref]$integral)) { return $integral }
            return $node.GetDouble()
        }
        True { return $true }
        False { return $false }
        Null { return $null }
        default { throw 'invalid-json-value' }
    }
}

function Convert-ShortlistJson([byte[]]$bytes) {
    $reader = [Text.UTF8Encoding]::new($false, $true)
    $text = $reader.GetString($bytes).TrimStart([char]0xFEFF)
    $options = [Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 12
    $document = [Text.Json.JsonDocument]::Parse($text, $options)
    try {
        if ($document.RootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'json-object-required' }
        return ,(Convert-ShortlistJsonValue $document.RootElement)
    } finally { $document.Dispose() }
}

function Test-AllowedShortlistNoWinner([string]$reason) {
    $reason -cin @('active_reference_unavailable', 'policy_not_configured', 'quality_insufficient_runs',
        'quality_below_reliability_floor', 'candidate_quality_below_incumbent',
        'performance_evidence_incomplete_or_incomparable', 'performance_cache_conditions_differ',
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

function Get-FixedShortlistFile([string]$path) {
    if (-not [IO.Path]::IsPathFullyQualified($path) -or $path -notmatch '^[A-Za-z]:\\' -or $path.Substring(2).Contains(':')) {
        throw 'fixed-local-file-required'
    }
    $full = [IO.Path]::GetFullPath($path)
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($full)).DriveType -ne [IO.DriveType]::Fixed) { throw 'fixed-local-file-required' }
    $file = [IO.FileInfo]::new($full)
    $parents = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    for ($dir = $file.Directory; $null -ne $dir; $dir = $dir.Parent) { $parents.Push($dir) }
    while ($parents.Count) {
        $dir = $parents.Pop()
        if (-not $dir.Exists -or (([long]$dir.Attributes -band 0x00441400) -ne 0)) { throw 'fixed-local-file-required' }
    }
    if (-not $file.Exists -or (([long]$file.Attributes -band 0x00441400) -ne 0)) { throw 'fixed-local-file-required' }
    return $file
}

function Read-ReviewedShortlistPeer([string]$bootstrapPath, [string]$coreExecutable) {
    $file = Get-FixedShortlistFile $bootstrapPath
    $expectedImage = Get-FixedShortlistFile $coreExecutable
    if ($file.Name -ine 'bootstrap.json' -or $expectedImage.Name -ine 'PaRuX.Server.exe') { throw 'unrecognized-core-files' }
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 2 -or $stream.Length -gt 4096) { throw 'invalid-bootstrap' }
        $bytes = [byte[]]::new([int]$stream.Length)
        $stream.ReadExactly($bytes, 0, $bytes.Length)
        if ($stream.ReadByte() -ne -1) { throw 'invalid-bootstrap' }
        $boot = Convert-ShortlistJson $bytes
    } finally { $stream.Dispose() }
    $endpoint = $boot['endpoint']
    $credential = $boot['token']
    $bootTime = Get-ShortlistUtc $boot['startedUtc']
    $processId = $boot['processId']
    if ($endpoint -isnot [string] -or $endpoint -cnotmatch '^http://127[.]0[.]0[.]1:[0-9]{2,5}/?$' -or
        $credential -isnot [string] -or $credential -cnotmatch '^[A-Za-z0-9._-]{16,512}$' -or
        -not (Test-ShortlistInt $processId) -or $processId -le 0 -or $processId -gt [int]::MaxValue -or
        $null -eq $bootTime -or $bootTime -gt [DateTimeOffset]::UtcNow) { throw 'invalid-local-core' }
    $uri = [uri]$endpoint
    if ($uri.Port -le 0) { throw 'invalid-local-core' }
    $started = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::CaptureStartUtcTicks(
        [int]$processId, $bootTime.Ticks, $expectedImage.FullName)
    return @{ uri = $uri; token = $credential; pid = $processId; start = $started
        published = $bootTime.Ticks; image = $expectedImage.FullName }
}

function Test-SameShortlistPeer($before, $after) {
    $null -ne $before -and $null -ne $after -and $before.uri.AbsoluteUri -ceq $after.uri.AbsoluteUri -and
        $before.token -ceq $after.token -and $before.pid -eq $after.pid -and
        $before.start -eq $after.start -and $before.published -eq $after.published -and $before.image -ieq $after.image
}

function Read-ShortlistResponseEnvelope([Net.Http.HttpResponseMessage]$response, [Threading.CancellationToken]$ct, [int]$max = (16 * 1024)) {
    if ($response.StatusCode -ne [Net.HttpStatusCode]::OK) { throw 'local-read-not-admitted' }
    $type = $response.Content.Headers.ContentType
    if ($response.Headers.NonValidated.Contains('Content-Range') -or
        $response.Content.Headers.NonValidated.Contains('Content-Range') -or
        $response.Headers.NonValidated.Contains('Content-Length') -or
        $response.Content.Headers.NonValidated.Contains('Content-Encoding') -or
        $null -eq $type -or $type.MediaType -ine 'application/json' -or
        ($type.CharSet -and $type.CharSet -ine 'utf-8')) { throw [IO.InvalidDataException]::new('invalid-local-response') }
    $lengths = [Net.Http.Headers.HeaderStringValues]::new()
    $expectedBytes = $null
    if ($response.Content.Headers.NonValidated.TryGetValues('Content-Length', [ref]$lengths)) {
        [long]$value = 0
        if ($lengths.Count -ne 1 -or -not [long]::TryParse($lengths.ToString(), [Globalization.NumberStyles]::None,
                [Globalization.CultureInfo]::InvariantCulture, [ref]$value) -or $value -lt 2 -or $value -gt $max) { throw [IO.InvalidDataException]::new('invalid-local-response') }
        $expectedBytes = $value
    }
    $stream = $response.Content.ReadAsStreamAsync($ct).GetAwaiter().GetResult()
    try {
        # Read one byte beyond the limit; never buffer an unbounded reply.
        $buffer = [byte[]]::new($max + 1)
        $count = 0
        while ($count -le $max) {
            $read = $stream.ReadAsync($buffer, $count, $buffer.Length - $count, $ct).GetAwaiter().GetResult()
            if ($read -eq 0) { break }
            $count += $read
        }
        if ($count -lt 2 -or $count -gt $max -or ($null -ne $expectedBytes -and $count -ne $expectedBytes)) {
            throw [IO.InvalidDataException]::new('invalid-local-response')
        }
        try { $parsed = Convert-ShortlistJson $buffer[0..($count - 1)] }
        catch { throw [IO.InvalidDataException]::new('invalid-local-response') }
        return ,$parsed
    } finally { $stream.Dispose() }
}

function Read-ReviewedShortlistReply($peer, $request, [bool]$trending) {
    $route = '/api/v1/models/candidate-utility/measured-shortlist'
    if ($trending) { $route += '?cohort=trending' }
    # The existing attestation checks the established socket before HTTP
    # bytes (including the credential) can be sent. A port check is not enough.
    $handler = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::CreateHandler(
        $peer.uri.Port, $peer.pid, $peer.start, $peer.image)
    $client = [Net.Http.HttpClient]::new($handler)
    $budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(35))
    $message = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, [uri]::new($peer.uri, $route))
    try {
        $message.Headers.Add('X-PaRuX-Token', $peer.token)
        $json = ConvertTo-Json -InputObject @($request) -Depth 3 -Compress
        $message.Content = [Net.Http.StringContent]::new($json, [Text.Encoding]::UTF8, 'application/json')
        $start = [DateTimeOffset]::UtcNow
        $response = $client.SendAsync($message, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $budget.Token).GetAwaiter().GetResult()
        try {
            $parsed = Read-ShortlistResponseEnvelope $response $budget.Token
            return @{ reply = $parsed; start = $start; finish = [DateTimeOffset]::UtcNow }
        } finally { $response.Dispose() }
    } catch [IO.InvalidDataException] {
        return @{ invalidEnvelope = $true }
    } finally { $message.Dispose(); $budget.Dispose(); $client.Dispose() }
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

$report = if ($CheckExistingCandidateFile) { New-CandidateFileReport } else { New-ShortlistReport }
try {
    . (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
    Assert-PaRuXNativeWindowsAmd64
    $report.gates.nativeRunner = New-ShortlistGate 'PASS' 'native-windows-amd64'
} catch { $report | ConvertTo-Json -Depth 5; exit 2 }
if (-not $BootstrapPath -or -not $CoreExecutable -or
    -not (Test-ShortlistDigest $CandidateKey) -or -not (Test-ShortlistDigest $PublisherSha256) -or
    -not (Test-ShortlistFileName $ManagedFileName) -or $PublisherSizeBytes -le 0 -or $PublisherSizeBytes -gt 16GB) {
    $report | ConvertTo-Json -Depth 5; exit 2
}
if ($CheckExistingCandidateFile) {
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
if ($CheckExistingCandidateFile) {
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
