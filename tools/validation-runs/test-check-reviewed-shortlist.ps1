#requires -Version 7.4
# Inert data and callbacks only. Never resolves the data root, connects, or starts a process.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$source = Join-Path $PSScriptRoot 'check-reviewed-shortlist.ps1'
$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Shortlist check did not parse.' }
foreach ($function in $ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst]
}, $false)) { . ([scriptblock]::Create($function.Extent.Text)) }

. (Join-Path $PSScriptRoot 'reviewed-local-observation.ps1')

$count = 0
function Check([bool]$ok, [string]$message) {
    if (-not $ok) { throw $message }
    $script:count++
}
function To-Wire($fixture) {
    Convert-ShortlistJson ([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $fixture -Depth 10 -Compress)))
}

$a = 'a' * 64
$b = 'b' * 64
$pin = 'c' * 64
$start = [DateTimeOffset]::Parse('2026-12-19T14:00:00Z')
$end = $start.AddSeconds(3)
$request = @{ candidateKey = $a; managedFileName = 'fixture.gguf'; reviewedPublisherSha256 = $pin; reviewedPublisherSizeBytes = 999L }

function New-CandidateRow {
    @{ candidateKey = $a; reference = $false; decodeTokensPerSecond = 35; measuredUtc = '2026-12-19T13:59:55+00:00'
        meetsPolicyMargin = $true; reviewedPublisherPin = @{ sha256 = $pin; sizeBytes = 999L } }
}
function New-ReferenceRow {
    @{ candidateKey = $b; reference = $true; decodeTokensPerSecond = 20; measuredUtc = '2026-12-19T13:59:58Z'
        meetsPolicyMargin = $false }
}
function New-PositiveReceipt {
    [ordered]@{
        disposition = 'ReviewOnly'; reasonCode = 'one_meets_policy_for_review'; items = @((New-CandidateRow), (New-ReferenceRow))
        verifiedUtc = '2026-12-19T14:00:01.1234567+00:00'; workloadId = 'parux.chat.instruction_following.performance'
        workloadVersion = 3; reviewCandidateKey = $a
    }
}
function New-EmptyRefusal([string]$reason) { @{ disposition = 'NoWinner'; reasonCode = $reason; items = @() } }
function Observe($fixture) { Test-FinalShortlistReply (To-Wire $fixture) $request $b $start $end }

$checked = Observe (New-PositiveReceipt)
Check ($checked.valid -and $checked.measured -and $checked.disposition -ceq 'ReviewOnly') 'Exact saved incumbent comparison should be measured.'
foreach ($case in @('wrong-pin','wrong-size','wrong-reference','foreign-key','wrong-workload','clock-outside-read','clock-offset',
        'missing-reason','unsupported-reason','contradictory-margin','number-as-text','time-in-future','leader-changed','sort-order',
        'mixed-recovery','missing-row','repeated-reference','reference-has-pin')) {
    $reply = New-PositiveReceipt
    switch ($case) {
        'wrong-pin' { $reply.items[0].reviewedPublisherPin.sha256 = 'f' * 64 }
        'wrong-size' { $reply.items[0].reviewedPublisherPin.sizeBytes = 1000 }
        'wrong-reference' { $reply.items[1].candidateKey = 'f' * 64 }
        'foreign-key' { $reply.items[0].candidateKey = 'f' * 64 }
        'wrong-workload' { $reply.workloadVersion = 2 }
        'clock-outside-read' { $reply.verifiedUtc = '2026-12-19T13:59:59Z' }
        'clock-offset' { $reply.verifiedUtc = '2026-12-19T15:00:01+01:00' }
        'missing-reason' { $reply.Remove('reasonCode') }
        'unsupported-reason' { $reply.reasonCode = 'unreviewed-text-not-logged' }
        'contradictory-margin' { $reply.items[0].unmetLatencyMargin = 'completion' }
        'number-as-text' { $reply.items[0].decodeTokensPerSecond = '35' }
        'time-in-future' { $reply.items[1].measuredUtc = '2026-12-19T14:00:02Z' }
        'leader-changed' { $reply.reviewCandidateKey = $b }
        'sort-order' { [array]::Reverse($reply.items) }
        'mixed-recovery' { $reply.evidenceRecovery = @{ side = 'challenger'; need = 'fresh_quality_runs' } }
        'missing-row' { $reply.items = @($reply.items[0]) }
        'repeated-reference' { $reply.items[0].reference = $true }
        'reference-has-pin' { $reply.items[1].reviewedPublisherPin = @{ sha256 = $pin; sizeBytes = 999 } }
    }
    $result = Observe $reply
    Check (-not $result.valid -and -not $result.measured) "Invalid evidence must not pass: $case."
}
foreach ($reason in @('active_reference_unavailable','quality_insufficient_runs','completion_latency_censored','performance_cache_conditions_unverified')) {
    $checked = Observe (New-EmptyRefusal $reason)
    Check ($checked.valid -and -not $checked.measured -and $checked.reason -ceq $reason) "Admit only the refusal, not a measurement: $reason."
}
foreach ($reason in @('comparison_core_changed','shortlist_time_budget_exceeded','not_current_trending_cohort',
        'unknown-provider-diagnostic','measured_throughput_tied')) {
    $checked = Observe (New-EmptyRefusal $reason)
    Check (-not $checked.valid -and $checked.status -ceq 'NOT RUN') "Unverified observation must not pass: $reason."
}
$empty = New-EmptyRefusal 'quality_insufficient_runs'
$empty.evidenceRecovery = @{ side = 'challenger'; need = 'fresh_quality_runs' }
$empty.evidenceRecoveryChallengerKey = $a
Check ((Observe $empty).valid) 'Exact scoped recovery remains a valid refusal.'
$empty.evidenceRecoveryChallengerKey = $b
Check (-not (Observe $empty).valid) 'Foreign recovery must not pass.'
$unknownCache = New-EmptyRefusal 'performance_cache_conditions_unverified'
$unknownCache.evidenceRecovery = @{ side = 'challenger'; need = 'completed_performance' }
$unknownCache.evidenceRecoveryChallengerKey = $a
Check (-not (Observe $unknownCache).valid) 'Unknown cache conditions must not grant an actionable rerun.'
$empty = New-EmptyRefusal 'active_reference_unavailable'
$empty.reviewCandidateKey = $a
Check (-not (Observe $empty).valid) 'A purported no-winner must not nominate a challenger.'
$tied = New-PositiveReceipt
$tied.disposition = 'NoWinner'; $tied.reasonCode = 'measured_throughput_tied'
$tied.reviewCandidateKey = $null; $tied.items[0].decodeTokensPerSecond = 20
Check ((Observe $tied).measured -and (Observe $tied).disposition -ceq 'NoWinner') 'Exact measured tie is not an unmeasured refusal.'
foreach ($text in @('[]', '{"items":[],"Items":[]}', '{"items":[{"x":0,"x":1}]}')) {
    $rejected = $false
    try { $null = Convert-ShortlistJson ([Text.Encoding]::UTF8.GetBytes($text)) } catch { $rejected = $true }
    Check $rejected 'Reject ambiguous or malformed receipt JSON.'
}

foreach ($frame in @('unadvertised','exact-length','missing-type','wrong-type','wrong-charset','encoded','206',
        'ranged-200','duplicate-length','short-body','long-body','over-cap','ambiguous-json')) {
    $replyBytes = if ($frame -eq 'over-cap') { [byte[]]::new(16385) } elseif ($frame -eq 'ambiguous-json') {
        [Text.Encoding]::UTF8.GetBytes('{"a":1,"A":2}')
    } else { [Text.Encoding]::UTF8.GetBytes('{}') }
    $http = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]::OK)
    try {
        $http.Content = [Net.Http.ByteArrayContent]::new($replyBytes)
        $http.Content.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('application/json')
        switch ($frame) {
            'exact-length' { $http.Content.Headers.ContentLength = $replyBytes.Length }
            'missing-type' { $http.Content.Headers.ContentType = $null }
            'wrong-type' { $http.Content.Headers.ContentType.MediaType = 'text/plain' }
            'wrong-charset' { $http.Content.Headers.ContentType.CharSet = 'utf-16' }
            'encoded' { $http.Content.Headers.ContentEncoding.Add('gzip') }
            '206' { $http.StatusCode = [Net.HttpStatusCode]::PartialContent }
            'ranged-200' { $http.Content.Headers.ContentRange = [Net.Http.Headers.ContentRangeHeaderValue]::new(0, 1, 3) }
            'duplicate-length' { $null = $http.Content.Headers.TryAddWithoutValidation('Content-Length', [string[]]@('2','2')) }
            'short-body' { $http.Content.Headers.ContentLength = 3 }
            'long-body' { $http.Content.Headers.ContentLength = 1 }
        }
        $framed = $false
        try {
            $envelope = Read-ShortlistResponseEnvelope $http ([Threading.CancellationToken]::None)
            $framed = $envelope -is [Collections.IDictionary]
        } catch { }
        Check ($framed -eq ($frame -cin @('unadvertised','exact-length'))) "Envelope handling is incorrect: $frame."
    } finally { $http.Dispose() }
}

$testEndpoint = [uri]'http://127.0.0.1:51123'
$testPeer = @{ uri = $testEndpoint; token = ('z' * 24); pid = 22; start = 100; published = 101; image = 'fixture-core.exe' }
$script:calls = 0
$script:observations = 0
foreach ($scenario in @('positive','expected-refusal','unexpected-outcome','before-replaced','after-replaced','http-unavailable','partial-receipt')) {
    $script:calls = 0; $script:observations = 0
    $expected = if ($scenario -in @('expected-refusal','unexpected-outcome')) { 'NoWinner' } else { 'ReviewOnly' }
    $report = Invoke-ShortlistObservation (New-ShortlistReport) $request $b $expected 'active_reference_unavailable' $true {
        $script:observations++
        $copy = $testPeer.Clone()
        if (($scenario -ceq 'before-replaced' -and $script:observations -eq 2) -or
            ($scenario -ceq 'after-replaced' -and $script:observations -eq 3)) { $copy.start++ }
        $copy
    } {
        param($peer, $selected, $trending)
        $script:calls++
        Check ($trending -and (Test-SameShortlistPeer $peer $testPeer) -and $selected.candidateKey -ceq $a) 'One exact reviewed input only.'
        if ($scenario -ceq 'http-unavailable') { throw 'synthetic transport exception' }
        if ($scenario -ceq 'partial-receipt') { return @{ invalidEnvelope = $true } }
        $reply = if ($scenario -ceq 'expected-refusal') { New-EmptyRefusal 'active_reference_unavailable' } else { New-PositiveReceipt }
        @{ reply = To-Wire $reply; start = $start; finish = $end }
    }
    $status = if ($scenario -in @('positive','expected-refusal')) { 'PASS' } elseif ($scenario -in @('unexpected-outcome','partial-receipt')) { 'FAIL' } else { 'NOT RUN' }
    Check ($report.status -ceq $status) "Wrong overall gate: $scenario."
    Check ($script:calls -eq $(if ($scenario -ceq 'before-replaced') { 0 } else { 1 })) "Unsafe repeat/new-Core call: $scenario."
    Check ($report.gates.nativeUi.status -ceq 'NOT RUN' -and $report.gates.physicalBenchmark.status -ceq 'NOT RUN' -and
        $report.gates.candidateUseCustody.status -ceq 'NOT RUN') 'A read-only check never completes physical gates.'
    $output = $report | ConvertTo-Json -Depth 5
    foreach ($privateField in @($testPeer.token, $testPeer.image, $testEndpoint.AbsoluteUri, $request.managedFileName, $a, $b, $pin)) {
        Check (-not $output.Contains($privateField)) 'Evidence must not copy private inputs, raw errors or peer secrets.'
    }
}

$fileRequest = New-ReviewedCandidateFileRequest $testPeer $request
try {
    Check ($fileRequest.Method -eq [Net.Http.HttpMethod]::Post -and
        $fileRequest.RequestUri.Authority -ceq $testEndpoint.Authority -and
        $fileRequest.RequestUri.PathAndQuery -ceq '/api/v1/models/candidate-utility/check-local-file' -and
        $fileRequest.Content.Headers.ContentType.MediaType -ceq 'application/json') 'One fixed file check route only.'
    $outbound = Convert-ShortlistJson $fileRequest.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
    Check ($outbound.Count -eq 4 -and $outbound['candidateKey'] -ceq $request.candidateKey -and
        $outbound['managedFileName'] -ceq $request.managedFileName -and
        $outbound['reviewedPublisherSha256'] -ceq $request.reviewedPublisherSha256 -and
        $outbound['reviewedPublisherSizeBytes'] -eq $request.reviewedPublisherSizeBytes) 'Only the reviewed pin crosses the local route.'
} finally { $fileRequest.Dispose() }

foreach ($case in @('matched','mismatch','unavailable','timed_out','206','202','403','404','409','429',
    'extra','duplicate-field','wrong-case','malformed','too-long','ranged','wrong-type','encoding','duplicate-length',
    'too-short','too-big-declared','no-length')) {
    $payload = '{"status":"matched"}'
    if ($case -cin @('matched','mismatch','unavailable','timed_out')) { $payload = '{"status":"' + $case + '"}' }
    switch ($case) {
        'extra' { $payload = '{"status":"matched","active":true}' }
        'duplicate-field' { $payload = '{"status":"matched","status":"mismatch"}' }
        'wrong-case' { $payload = '{"Status":"matched"}' }
        'malformed' { $payload = '{"status":"matched"' }
        'too-long' { $payload += ' ' * 128 }
    }
    $status = if ($case -match '^[0-9]+$') { [int]$case } else { 200 }
    $reply = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]$status)
    try {
        $reply.Content = [Net.Http.ByteArrayContent]::new([Text.Encoding]::UTF8.GetBytes($payload))
        $reply.Content.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('application/json')
        switch ($case) {
            'ranged' { $null = $reply.Content.Headers.TryAddWithoutValidation('Content-Range', 'invalid') }
            'encoding' { $null = $reply.Content.Headers.TryAddWithoutValidation('Content-Encoding', 'invalid') }
            'wrong-type' { $reply.Content.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('text/plain') }
            'duplicate-length' { $null = $reply.Content.Headers.TryAddWithoutValidation('Content-Length', [string[]]@('20','20')) }
            'too-short' { $reply.Content.Headers.ContentLength = 1 }
            'too-big-declared' { $reply.Content.Headers.ContentLength = 129 }
        }
        $result = Read-ReviewedCandidateFileResponse $reply ([Threading.CancellationToken]::None)
        if ($case -cin @('matched','mismatch','unavailable','no-length')) {
            $expected = if ($case -ceq 'no-length') { 'matched' } else { $case }
            Check ($result.observation -ceq $expected) "Whole file reply refused: $case."
        } elseif ($case -cin @('timed_out','403','404','409','429')) {
            Check ($result.ContainsKey('notRun') -and -not $result.ContainsKey('observation')) "Refusal credited: $case."
        } else {
            Check ($result.ContainsKey('invalidEnvelope') -and -not $result.ContainsKey('observation')) "Contradictory HTTP evidence accepted: $case."
        }
    } finally { $reply.Dispose() }
}

foreach ($scenario in @('matched','mismatch','unavailable','unexpected','before-replaced','after-replaced','invalid-envelope','timed-out','no-connection')) {
    $script:calls = 0; $script:observations = 0
    $expected = if ($scenario -cin @('mismatch','unavailable')) { $scenario } else { 'Matched' }
    $report = Invoke-CandidateFileObservation (New-CandidateFileReport) $request $expected {
        $script:observations++
        $peerCopy = $testPeer.Clone()
        if (($scenario -ceq 'before-replaced' -and $script:observations -eq 2) -or
            ($scenario -ceq 'after-replaced' -and $script:observations -eq 3)) { $peerCopy.start++ }
        $peerCopy
    } {
        param($peer, $selected)
        $script:calls++
        Check ((Test-SameShortlistPeer $peer $testPeer) -and $selected.candidateKey -ceq $a -and
            $selected.reviewedPublisherSha256 -ceq $pin) 'One exact reviewed input only.'
        switch -CaseSensitive ($scenario) {
            'invalid-envelope' { return @{ invalidEnvelope = $true } }
            'timed-out' { return @{ notRun = 'local-file-read-timed-out' } }
            'no-connection' { throw 'synthetic transport exception' }
            'unexpected' { return @{ observation = 'unavailable' } }
            'mismatch' { return @{ observation = 'mismatch' } }
            'unavailable' { return @{ observation = 'unavailable' } }
            default { return @{ observation = 'matched' } }
        }
    }
    $overall = if ($scenario -cin @('matched','mismatch','unavailable')) { 'PASS' }
        elseif ($scenario -cin @('unexpected','invalid-envelope')) { 'FAIL' } else { 'NOT RUN' }
    $integrity = if ($scenario -ceq 'matched') { 'PASS' }
        elseif ($scenario -ceq 'mismatch') { 'FAIL' } else { 'NOT RUN' }
    Check ($report.status -ceq $overall -and $report.gates.fileBytes.status -ceq $integrity) "Wrong overall vs. integrity gate: $scenario."
    Check ($script:calls -eq $(if ($scenario -ceq 'before-replaced') { 0 } else { 1 })) "Unsafe repeat/new-Core call: $scenario."
    Check ($report.gates.nativeUi.status -ceq 'NOT RUN' -and $report.gates.physicalBenchmark.status -ceq 'NOT RUN' -and
        $report.gates.candidateUseCustody.status -ceq 'NOT RUN') 'A file receipt does not prove which bytes the runtime opens.'
    $output = $report | ConvertTo-Json -Depth 5
    foreach ($privateField in @($testPeer.token, $testPeer.image, $testEndpoint.AbsoluteUri, $request.managedFileName, $a, $pin)) {
        Check (-not $output.Contains($privateField)) 'Evidence must not copy private inputs, raw errors or peer secrets.'
    }
}

# Compile the production callback and the narrow wrapper together. No connection is opened.
Add-Type -Path @((Join-Path $PSScriptRoot '../../src/PaRuX.Server/ConnectedPeerAttestation.cs'),
    (Join-Path $PSScriptRoot 'review-shortlist-attested-peer.cs')) -CompilerOptions '/nullable:enable'
$handler = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::CreateHandler(51123, 22, 100, 'fixture-core.exe')
try {
    Check ($null -ne $handler.ConnectCallback -and -not $handler.UseProxy -and -not $handler.AllowAutoRedirect -and
        -not $handler.UseCookies) 'The production connected ownership callback is mandatory; no proxy, cookie or redirect.'
} finally { $handler.Dispose() }
$wrapper = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'review-shortlist-attested-peer.cs'))
Check ($wrapper.Contains('allowUnattestedWhenPlatformUnsupported: false')) 'Never fall back to unattested transport.'
$command = [IO.File]::ReadAllText($source)
Check ($command.Contains("'/api/v1/models/candidate-utility/measured-shortlist'") -and
    $command.Contains("'/api/v1/models/candidate-utility/check-local-file'") -and
    ($command -split '/api/v1/').Count -eq 3) 'Only two fixed read-only local routes may be called.'
Write-Output "$count checks PASS. Windows, Core attachment, providers, GPU and native UI NOT RUN."
