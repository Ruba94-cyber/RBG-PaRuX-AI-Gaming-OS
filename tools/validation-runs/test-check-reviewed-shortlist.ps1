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
    $command.Contains("'/api/v1/models/candidate-utility/compare'") -and
        $command.Contains("'/api/v1/runtime/status'") -and
    ($command -split '/api/v1/').Count -eq 5) 'Only four fixed read-only local routes may be called.'
$candidateRepository = 'Fixture/Model'
$candidateRevision = 'e' * 40
$candidatePublisherFile = 'subdir/source fixture.gguf'
# Independently frozen Core discovery key for this synthetic publisher tuple.
$candidateKey = '9693adb7be2c76fa6195440220b87f2c5c5a69b2e73799ed0ec523053eb244b6'
$exactRequest = @{
    candidateKey = $candidateKey; managedFileName = 'local fixture.gguf'
    reviewedPublisherSha256 = 'c' * 64; reviewedPublisherSizeBytes = 999L; includeRecommendationProofWitness = $true
}
$exactIncumbent = @{ key = 'b' * 64; file = 'incumbent fixture.gguf'; revision = 'f' * 40; sha256 = 'd' * 64; sizeBytes = 1001L }
Check (Test-ExactPublisherCandidateKey $candidateKey $candidateRepository $candidateRevision $candidatePublisherFile) 'Exact identity must match canonical Core key.'
foreach ($facet in @('repo', 'revision', 'path')) {
    $fixtureRepo = if ($facet -ceq 'repo') { 'Fixture/model' } else { $candidateRepository }
    $fixtureRevision = if ($facet -ceq 'revision') { 'a' * 40 } else { $candidateRevision }
    $fixturePath = if ($facet -ceq 'path') { 'SUBDIR/source fixture.gguf' } else { $candidatePublisherFile }
    Check (-not (Test-ExactPublisherCandidateKey $candidateKey $fixtureRepo $fixtureRevision $fixturePath)) 'Wrong candidate publisher identity.'
}
Check (-not (Test-ExactPublisherCandidateKey $candidateKey $candidateRepository $candidateRevision '../source fixture.gguf')) 'Unsafe publisher path.'
function New-WholePairReply {
    @{
        disposition = 'CandidateMeetsReferenceMargin'; reasonCode = 'candidate_meets_reference_margin'
        capability = 'chat.general.v1'; interpretation = 'configured_policy_margin_met_requires_human_review'
        requiresHumanReview = $true; isRecommendation = $false; promotionPerformed = $false; routingChanged = $false
        reviewedPublisherPin = @{ sha256 = $exactRequest.reviewedPublisherSha256; sizeBytes = $exactRequest.reviewedPublisherSizeBytes }
        recommendationProofStatus = 'available'
        recommendationProofWitness = @{
            proofSha256 = 'a' * 64; referenceCandidateKey = $exactIncumbent.key
            referenceManagedFileName = $exactIncumbent.file; referenceRevision = $exactIncumbent.revision
            referencePublisherPin = @{ sha256 = $exactIncumbent.sha256; sizeBytes = $exactIncumbent.sizeBytes }
        }
        decodeSpeed = @{
            order = 'HigherCandidateMeasuredThroughput'; candidateTokensPerSecond = 35; referenceTokensPerSecond = 20
            candidateRecordedUtc = '2026-12-19T13:59:55+00:00'; referenceRecordedUtc = '2026-12-19T13:59:58Z'
            verifiedUtc = '2026-12-19T14:00:01.1234567+00:00'
        }
    }
}

foreach ($case in @('matched','incumbent-key','incumbent-file','incumbent-revision','incumbent-digest','incumbent-size',
    'candidate-digest','candidate-size','missing','legacy','busy','negative','negative-with-witness','elevated',
    'wrong-scope','wrong-order','expiry','late','future-measurement','no-speed','bad-measurement','slower-but-policy-met')) {
    $fixture = New-WholePairReply
    switch ($case) {
        'incumbent-key' { $fixture.recommendationProofWitness.referenceCandidateKey = '7' * 64 }
        'incumbent-file' { $fixture.recommendationProofWitness.referenceManagedFileName = 'other fixture.gguf' }
        'incumbent-revision' { $fixture.recommendationProofWitness.referenceRevision = '7' * 40 }
        'incumbent-digest' { $fixture.recommendationProofWitness.referencePublisherPin.sha256 = '7' * 64 }
        'incumbent-size' { $fixture.recommendationProofWitness.referencePublisherPin.sizeBytes = 1002L }
        'candidate-digest' { $fixture.reviewedPublisherPin.sha256 = '7' * 64 }
        'candidate-size' { $fixture.reviewedPublisherPin.sizeBytes = 1002L }
        'missing' { $fixture.recommendationProofWitness = $null }
        'legacy' { $fixture.Remove('recommendationProofWitness'); $fixture.Remove('recommendationProofStatus') }
        'busy' { $fixture.recommendationProofWitness = $null; $fixture.recommendationProofStatus = 'busy' }
        { $_ -in @('negative','negative-with-witness') } {
            $fixture.disposition = 'NoWinner'; $fixture.reasonCode = 'quality_insufficient_runs'
            $fixture.interpretation = 'no_candidate_recommendation'; $fixture.recommendationProofStatus = 'not_applicable'
            if ($_ -ceq 'negative') { $fixture.recommendationProofWitness = $null }
        }
        'elevated' { $fixture.promotionPerformed = $true }
        'wrong-scope' { $fixture.capability = 'chat.coding.v1' }
        'wrong-order' { $fixture.decodeSpeed.order = 'HigherReferenceMeasuredThroughput' }
        'expiry' { $fixture.decodeSpeed.referenceRecordedUtc = '2026-12-18T13:59:55Z' }
        'late' { $fixture.decodeSpeed.verifiedUtc = '2026-12-19T14:00:03.001Z' }
        'future-measurement' { $fixture.decodeSpeed.candidateRecordedUtc = '2026-12-19T14:00:02Z' }
        'no-speed' { $fixture.decodeSpeed = $null }
        'bad-measurement' { $fixture.decodeSpeed.candidateTokensPerSecond = '35' }
        'slower-but-policy-met' {
            $fixture.decodeSpeed.candidateTokensPerSecond = 15
            $fixture.decodeSpeed.order = 'HigherReferenceMeasuredThroughput'
        }
    }
    $expected = if ($case -cin @('matched','slower-but-policy-met')) { 'PASS' }
        elseif ($case -cin @('missing','negative-with-witness','elevated','wrong-scope','wrong-order','future-measurement','bad-measurement')) { 'FAIL' }
        else { 'NOT RUN' }
    $observed = Test-ExactReviewedPair (To-Wire $fixture) $exactRequest $exactIncumbent 24 $start $end
    Check ($observed.status -ceq $expected) "Whole pair case ${case}: expected $expected, got $($observed.status)."
}
foreach ($mode in @('shortlist','trending','exact')) {
    $body = if ($mode -ceq 'exact') { $exactRequest } else { $request }
    $post = New-ReviewedShortlistRequest $testPeer $body ($mode -ceq 'trending') ($mode -ceq 'exact')
    try {
        $route = if ($mode -ceq 'exact') { '/compare' } elseif ($mode -ceq 'trending') { '/measured-shortlist?cohort=trending' } else { '/measured-shortlist' }
        $json = $post.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        Check ($post.Method -eq [Net.Http.HttpMethod]::Post -and
            $post.RequestUri.AbsoluteUri -ceq ($testPeer.uri.GetLeftPart([UriPartial]::Authority) + '/api/v1/models/candidate-utility' + $route) -and
            $post.Headers.GetValues('X-PaRuX-Token')[0] -ceq $testPeer.token -and
            $(if ($mode -ceq 'exact') { $json.StartsWith('{') -and (Convert-ShortlistJson ([Text.Encoding]::UTF8.GetBytes($json)))['includeRecommendationProofWitness'] -eq $true }
                else { $json.StartsWith('[') -and $json -notmatch 'includeRecommendationProofWitness' })) "Unexpected $mode wire request."
    } finally { $post.Dispose() }
}

foreach ($mode in @('good','switched-before','switched-after', 'invalid-envelope')) {
    $state = @{ peerReads = 0; receiptReads = 0 }
    $report = Invoke-ExactPairObservation (New-ExactPairReport) $exactRequest $exactIncumbent 24 {
        $state.peerReads++
        if (($mode -ceq 'switched-before' -and $state.peerReads -eq 2) -or
            ($mode -ceq 'switched-after' -and $state.peerReads -eq 3)) {
            return @{ uri = $testPeer.uri; token = $testPeer.token; pid = 777; start = 10; published = 2; image = $testPeer.image }
        }
        return $testPeer
    } {
        param($peer, $inputSelection)
        $state.receiptReads++
        if ($peer.pid -ne $testPeer.pid -or -not $inputSelection.includeRecommendationProofWitness) { throw 'Unexpected peer or request.' }
        if ($mode -ceq 'invalid-envelope') { return @{ invalidEnvelope = $true } }
        return @{ reply = To-Wire (New-WholePairReply); start = $start; finish = $end }
    }
    $expected = switch ($mode) { 'good' { 'PASS' } 'invalid-envelope' { 'FAIL' } default { 'NOT RUN' } }
    $reportJson = $report | ConvertTo-Json -Depth 7
    Check ($report.status -ceq $expected -and $state.receiptReads -eq $(if ($mode -ceq 'switched-before') { 0 } else { 1 }) -and
        $report.gates.nativeUi.status -ceq 'NOT RUN' -and $report.gates.physicalBenchmark.status -ceq 'NOT RUN' -and
        $report.gates.candidateUseCustody.status -ceq 'NOT RUN' -and $reportJson -notmatch '[a-f0-9]{64}|fixture[.]gguf') "Exact pair outcome/scope failed: $mode."
}

# Typed handoff is an expectation only: exact public ids, fixed fields, byte/pin and age limits.
$profileRevision = 'c' * 40
$profilePublisherFile = 'published/candidate.gguf'
$profileKey = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes("huggingface`nfixture/candidate`n$profileRevision`n$profilePublisherFile"))).ToLowerInvariant()
function New-ExactProfile {
    [ordered]@{
        schemaVersion = 1; issuedUtc = '2026-12-19T14:00:00Z'; candidateKey = $profileKey
        managedFileName = 'candidate.gguf'; publisherRepository = 'fixture/candidate'; publisherRevision = $profileRevision
        publisherFile = $profilePublisherFile; publisherSha256 = 'b' * 64; publisherSizeBytes = 1024L
        referenceCandidateKey = 'f' * 64; referenceManagedFileName = 'incumbent.gguf'; referenceRevision = '1' * 40
        referenceSha256 = '2' * 64; referenceSizeBytes = 512L
    }
}
foreach ($mode in @('good','issued-boundary','expiry-boundary','expired','future','unknown-field','wrong-case','missing-field',
        'string-size','huge-size','key-alias','publisher-path-alias','absolute-name','wrong-hash',
        'same-pin','same-key','same-name','invalid-offset','duplicate','case-duplicate','too-large','status-field')) {
    $fixture = New-ExactProfile
    $time = $start.AddMinutes(2)
    switch ($mode) {
        'issued-boundary' { $time = $start }
        'expiry-boundary' { $time = $start.AddMinutes(15) }
        'expired' { $time = $start.AddMinutes(15).AddTicks(1) }
        'future' { $time = $start.AddTicks(-1) }
        'unknown-field' { $fixture['host'] = 'host-fixture' }
        'wrong-case' { $fixture.Remove('issuedUtc'); $fixture['IssuedUtc'] = '2026-12-19T14:00:00Z' }
        'missing-field' { $fixture.Remove('referenceSizeBytes') }
        'string-size' { $fixture['publisherSizeBytes'] = '1024' }
        'huge-size' { $fixture['publisherSizeBytes'] = 16GB + 1 }
        'key-alias' { $fixture['candidateKey'] = 'a' * 64 }
        'publisher-path-alias' { $fixture['publisherFile'] = 'swapped/candidate.gguf' }
        'absolute-name' { $fixture['referenceManagedFileName'] = 'private/incumbent.gguf' }
        'wrong-hash' { $fixture['publisherSha256'] = 'x' * 64 }
        'same-pin' { $fixture['referenceSha256'] = $fixture['publisherSha256'] }
        'same-key' { $fixture['referenceCandidateKey'] = $fixture['candidateKey'] }
        'same-name' { $fixture['referenceManagedFileName'] = $fixture['managedFileName'].ToUpperInvariant() }
        'invalid-offset' { $fixture['issuedUtc'] = '2026-12-19T15:00:00+01:00' }
        'too-large' { $fixture['extra'] = 'a' * 4096 }
        'status-field' { $fixture['status'] = 'PASS' }
    }
    $json = ConvertTo-Json -InputObject $fixture -Depth 4 -Compress
    if ($mode -ceq 'duplicate') { $json = $json.Insert(1, '"schemaVersion":1,') }
    if ($mode -ceq 'case-duplicate') { $json = $json.Insert(1, '"SchemaVersion":1,') }
    $profile = $null
    try { $profile = Convert-ExactPairInput ([Text.Encoding]::UTF8.GetBytes($json)) $time } catch { }
    $expected = $mode -cin @('good', 'issued-boundary', 'expiry-boundary')
    Check (($null -ne $profile) -eq $expected) "Unexpected exact input outcome: $mode."
    if ($expected) {
        Check ($profile.profile['candidateKey'] -ceq $profileKey -and $profile.issued -eq $start) "Input identity changed: $mode."
    }
}

foreach ($mode in @('current','expired-before','expires-after-read','expires-after-peer','changed-reference')) {
    $state = @{ clock = 0; peers = 0; receipts = 0 }
    $report = Invoke-ExactPairObservation (New-ExactPairReport) $exactRequest $exactIncumbent 24 {
        $state.peers++
        return $testPeer
    } {
        $state.receipts++
        $reply = New-WholePairReply
        if ($mode -ceq 'changed-reference') { $reply.recommendationProofWitness.referenceRevision = '0' * 40 }
        return @{ reply = To-Wire $reply; start = $start; finish = $end }
    } -profileIssued $start -utcNow {
        $state.clock++
        if ($mode -ceq 'expired-before' -or ($mode -ceq 'expires-after-read' -and $state.clock -eq 3) -or
            ($mode -ceq 'expires-after-peer' -and $state.clock -eq 4)) {
            return $start.AddMinutes(15).AddTicks(1)
        }
        return $start.AddSeconds(3)
    }
    Check ($report.status -ceq $(if ($mode -ceq 'current') { 'PASS' } else { 'NOT RUN' }) -and
        $state.receipts -eq $(if ($mode -ceq 'expired-before') { 0 } else { 1 }) -and
        $report.gates.candidateUseCustody.status -ceq 'NOT RUN') "Input cannot stand in for live exact witness: $mode."
}

# Current capacity observation is a new, opt-in phase. This fixture uses
# synthetic recorded status and never connects or samples hardware.
function New-ReferenceCapacityFixture {
    @{
        gpuInventoryAvailable = $true; gpuInventorySource = 'dxgi'; gpuInventoryError = $null
        gamingActive = $false; gamingShutdownPending = $false
        activeModelPath = 'private-fixture-model-path'
        gpuAdapters = @(
            @{ index = 0; isSoftware = $false; vendorId = 0x1002; deviceId = 1; name = 'Fixture iGPU'
                dedicatedVideoMemoryBytes = 512MB; sharedSystemMemoryBytes = 16GB }
            @{ index = 1; isSoftware = $false; vendorId = 0x10de; deviceId = 0x7a2c; name = 'NVIDIA GeForce RTX 5080'
                dedicatedVideoMemoryBytes = 16GB; sharedSystemMemoryBytes = 8GB; driverVersion = '32.0.15.6094' }
        )
        acceleratorProfile = @{
            gpuPresent = $true; acceleratorEligible = $true; sharedMemoryPrimary = $false; vendor = 'nvidia'
            backend = 'text-cuda'; inventorySource = 'dxgi'; adapterName = 'NVIDIA GeForce RTX 5080'; dedicatedVideoMemoryBytes = 16GB
        }
    }
}

foreach ($mode in @('matched','software','wrong-pci','duplicate','shared-only','profile-bytes','legacy',
    'wrong-backend','no-driver','wrong-name','wrong-type','gaming','changing','before-peer-changed','after-peer-changed','no-winner')) {
    $counter = @{ hardware = 0; peers = 0; receipts = 0 }
    $report = New-ExactPairReport
    $report.gates.referenceCapacity = New-ShortlistGate 'NOT RUN' 'reference-dxgi-capacity-not-confirmed'
    $report = Invoke-ExactPairObservation $report $exactRequest $exactIncumbent 24 {
        $counter.peers++
        $peer = $testPeer.Clone()
        if (($mode -ceq 'before-peer-changed' -and $counter.peers -eq 3) -or
            ($mode -ceq 'after-peer-changed' -and $counter.peers -eq 5)) { $peer.start++ }
        return $peer
    } {
        param($peer)
        $counter.receipts++
        Check (Test-SameShortlistPeer $peer $testPeer) 'Comparison used wrong process.'
        $pair = New-WholePairReply
        if ($mode -ceq 'no-winner') {
            $pair.disposition = 'NoWinner'
            $pair.reasonCode = 'candidate_does_not_meet_reference_margin'
            $pair.interpretation = 'no_candidate_recommendation'
            $pair.recommendationProofWitness = $null
            $pair.recommendationProofStatus = 'not_applicable'
        }
        @{ reply = To-Wire $pair; start = $start; finish = $end }
    } -expectedPciDeviceId 0x7a2c -readReferenceCapacity {
        param($peer)
        $counter.hardware++
        Check (Test-SameShortlistPeer $peer $testPeer) 'Capacity read used wrong process.'
        $fixture = New-ReferenceCapacityFixture
        switch -CaseSensitive ($mode) {
            'software' { $fixture.gpuAdapters[1].isSoftware = $true }
            'wrong-pci' { $fixture.gpuAdapters[1].deviceId = 0x7a2d }
            'duplicate' {
                $clone = $fixture.gpuAdapters[1].Clone()
                $clone.index = 2
                $fixture.gpuAdapters = @($fixture.gpuAdapters[0], $fixture.gpuAdapters[1], $clone)
            }
            'shared-only' { $fixture.acceleratorProfile.sharedMemoryPrimary = $true }
            'profile-bytes' { $fixture.acceleratorProfile.dedicatedVideoMemoryBytes = 15GB }
            'legacy' { $fixture.gpuInventorySource = 'nvidia-legacy' }
            'wrong-backend' { $fixture.acceleratorProfile.backend = 'text-vulkan' }
            'no-driver' { $fixture.gpuAdapters[1].driverVersion = $null }
            'wrong-name' { $fixture.acceleratorProfile.adapterName += ' Laptop GPU'; $fixture.gpuAdapters[1].name += ' Laptop GPU' }
            'wrong-type' { $fixture.acceleratorProfile.adapterName = @('NVIDIA GeForce RTX 5080') }
            'gaming' { $fixture.gamingShutdownPending = $true }
            'changing' { if ($counter.hardware -eq 2) { $fixture.gpuAdapters[1].driverVersion = '32.0.15.6095' } }
        }
        return ,(To-Wire $fixture)
    }
    $pairWasRead = $mode -cin @('matched','changing','after-peer-changed','no-winner')
    Check (($counter.receipts -eq 1) -eq $pairWasRead) "Unexpected pair call: $mode."
    Check ($counter.hardware -eq $(if ($pairWasRead) { 2 } else { 1 })) "Unexpected reference observations: $mode."
    Check ($report.status -ceq $(if ($mode -ceq 'matched') { 'PASS' } else { 'NOT RUN' })) "Unexpected overall scope: $mode."
    Check ($report.gates.referenceCapacity.status -ceq $(if ($mode -cin @('matched','no-winner')) { 'PASS' } else { 'NOT RUN' })) "Unexpected capacity gate: $mode."
    Check ($report.gates.physicalBenchmark.status -ceq 'NOT RUN' -and $report.gates.nativeUi.status -ceq 'NOT RUN') 'Capacity observation is not native benchmark or UI proof.'
    $json = ConvertTo-Json -InputObject $report -Depth 5
    foreach ($privateField in @('private-fixture-model-path', '32.0.15.6094','NVIDIA GeForce RTX 5080', $testPeer.token, $testPeer.image)) {
        Check (-not $json.Contains($privateField)) "Unexpected reference observation output: $mode."
    }
    if ($mode -ceq 'matched') { Check ($report.observation.referenceDedicatedVideoMemoryBytes -eq 16GB) 'Exact capacity bytes not retained.' }
    if ($mode -ceq 'no-winner') { Check (-not $report.Contains('observation')) 'Capacity cannot make a NoWinner a measured positive.' }
}

$capacityGet = New-ReferenceCapacityRequest $testPeer
try {
    Check ($capacityGet.Method -eq [Net.Http.HttpMethod]::Get -and
        $capacityGet.RequestUri.PathAndQuery -ceq '/api/v1/runtime/status' -and
        ( @($capacityGet.Headers.GetValues('X-PaRuX-Token')) -ceq @($testPeer.token)).Count -eq 1 -and
        $capacityGet.Headers.CacheControl.NoCache -and $null -eq $capacityGet.Content) 'Only the existing status GET is sent for capacity.'
} finally { $capacityGet.Dispose() }

Write-Output "$count checks PASS. Windows, Core attachment, providers, GPU and native UI NOT RUN."
