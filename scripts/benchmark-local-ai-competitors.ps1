#requires -Version 7.4
<#
.SYNOPSIS
    Reproducible head-to-head benchmark of PaRuX against other local-AI runtimes over the
    OpenAI-compatible protocol they all expose.

.DESCRIPTION
    Measures embedding retrieval quality plus reference-grade streaming chat latency. Chat metrics
    are delegated to benchmark-reference-stream.ps1 so this script cannot regress to counting SSE
    chunks as tokens. Exact decode tok/s is emitted only when usage proves a non-reasoning stream;
    otherwise the result is explicitly inconclusive.

    The first request is reported separately as a first-request observation. It is NOT called a cold
    model load unless the caller has independently unloaded the model/runtime before invocation.

    A provider that does not expose an endpoint is recorded as unsupported rather than scored as
    zero. Failed or non-comparable chat responses are never dropped and never allowed to produce a
    winner by estimate.

.PARAMETER Providers
    One or more "name=baseUrl" pairs, e.g. parux=http://127.0.0.1:51123.

.PARAMETER ParuxToken
    Auth token for the PaRuX provider (read from its bootstrap.json when omitted).

.PARAMETER ChatModels
    Optional provider=modelId overrides. Every override must match an exact, case-sensitive advertised ID.
    Model IDs with outer whitespace or control characters cannot be represented safely by
    the reference runner and are rejected rather than normalized.

.PARAMETER EmbeddingModels
    Optional provider=modelId overrides for exact, case-sensitive advertised IDs, including
    aliases that do not contain "embed". A missing override is not replaced by a heuristic.

.PARAMETER ChatModelIdentity
    Caller-supplied identity label shared by the chat comparison. The default explicitly leaves
    underlying weight parity unverified; use a verified artifact hash only after checking each runtime.

.EXAMPLE
    ./scripts/benchmark-local-ai-competitors.ps1 `
        -Providers 'parux=http://127.0.0.1:51123','lmstudio=http://127.0.0.1:1234','ollama=http://127.0.0.1:11434'
#>
[CmdletBinding()]
param(
    [string[]]$Providers = @('parux=http://127.0.0.1:51123'),
    [string]$ParuxToken = '',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\competitor-benchmark'),
    [int]$TopK = 5,
    [int]$ChatMaxTokens = 128,
    [string]$ChatSystemPrompt = '',
    [string]$ChatDeveloperPrompt = '',
    [ValidateRange(0.0, 2.0)] [double]$ChatTemperature = 0,
    [ValidateRange(0.0, 1.0)] [double]$ChatTopP = 1.0,
    [ValidateRange(-2.0, 2.0)] [double]$ChatFrequencyPenalty = 0,
    [ValidateRange(-2.0, 2.0)] [double]$ChatPresencePenalty = 0,
    [string[]]$ChatModels = @(),
    [string]$ChatModelIdentity = 'provider-advertised-api-ids; underlying-weight-parity-unverified',
    [string]$ChatParityManifestPath = '',
    [ValidateRange(2,20)][int]$Repetitions = 3,
    [string[]]$EmbeddingModels = @()
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'benchmark-endpoint-policy.ps1')

$Corpus = @(
    @{ id = 'astronomy_1'; topic = 'astronomy'; text = 'Telescopes gather starlight through a curved mirror or lens, letting astronomers resolve faint galaxies and distant nebulae the naked eye cannot detect.' }
    @{ id = 'astronomy_2'; topic = 'astronomy'; text = "A planet's orbit around its star is an ellipse, and Kepler's laws describe how orbital speed changes as it moves nearer or farther." }
    @{ id = 'astronomy_3'; topic = 'astronomy'; text = 'Space probes bound for the outer planets use gravity assists from Jupiter and Saturn to reach the edge of the solar system without enormous fuel loads.' }
    @{ id = 'cooking_1'; topic = 'cooking'; text = "A sharp chef's knife and a proper grip make dicing onions faster and safer than a dull blade, which is far more likely to slip." }
    @{ id = 'cooking_2'; topic = 'cooking'; text = 'Baking bread relies on gluten development and yeast fermentation; kneading builds structure while the yeast produces carbon dioxide that makes it rise.' }
    @{ id = 'cooking_3'; topic = 'cooking'; text = 'A classic pan sauce is built by deglazing the fond left in the skillet with wine or stock, then whisking in cold butter off the heat.' }
    @{ id = 'networking_1'; topic = 'networking'; text = 'DNS resolves a human-readable domain name into an IP address by querying a hierarchy of nameservers from the root down to the authoritative server.' }
    @{ id = 'networking_2'; topic = 'networking'; text = 'A router forwards packets between networks by consulting its routing table and choosing the next hop from the destination address in each header.' }
    @{ id = 'networking_3'; topic = 'networking'; text = 'TCP establishes a reliable connection with a three-way handshake and retransmits any segment whose acknowledgment does not arrive before the timeout.' }
    @{ id = 'gardening_1'; topic = 'gardening'; text = 'Healthy garden soil needs organic matter, so mixing in compost improves drainage in heavy clay and water retention in sandy ground.' }
    @{ id = 'gardening_2'; topic = 'gardening'; text = 'Pruning fruit trees in late winter while they are dormant encourages strong new growth and better airflow through the canopy in spring.' }
    @{ id = 'gardening_3'; topic = 'gardening'; text = 'A compost pile needs a balance of nitrogen-rich green material and carbon-rich brown material, turned occasionally to keep decomposition aerobic.' }
    @{ id = 'finance_1'; topic = 'finance'; text = 'A zero-based budget assigns every unit of income to a category - spending, saving or debt repayment - so nothing is left unaccounted for.' }
    @{ id = 'finance_2'; topic = 'finance'; text = 'When a central bank raises interest rates, variable-rate mortgage payments climb and borrowing to expand a business becomes more expensive.' }
    @{ id = 'finance_3'; topic = 'finance'; text = 'Contributing to a tax-advantaged retirement account can lower taxable income now while the investments grow tax-deferred until withdrawal.' }
)

$Queries = @(
    @{ text = 'how can stargazers make out very dim clusters of stars far away'; topic = 'astronomy' }
    @{ text = 'why do deep space missions swing past the giant planets to save propellant'; topic = 'astronomy' }
    @{ text = 'what blade technique reduces the risk of cutting yourself preparing vegetables'; topic = 'cooking' }
    @{ text = 'what makes a loaf expand while it proves and bakes'; topic = 'cooking' }
    @{ text = 'how is a website hostname turned into a numeric address'; topic = 'networking' }
    @{ text = 'how does a device decide where to send data next across linked networks'; topic = 'networking' }
    @{ text = 'how do I improve heavy waterlogged ground before planting'; topic = 'gardening' }
    @{ text = 'when is the right season to cut back dormant orchard trees'; topic = 'gardening' }
    @{ text = 'a method where all incoming money is allocated so none is unassigned'; topic = 'finance' }
    @{ text = 'what happens to variable home loan repayments when rates go up'; topic = 'finance' }
)

function New-Headers {
    param([string]$Name, [string]$Token)
    $headers = @{ 'Content-Type' = 'application/json' }
    if ($Name -eq 'parux' -and -not [string]::IsNullOrWhiteSpace($Token)) {
        $headers['X-PaRuX-Token'] = $Token
    }
    return $headers
}

function New-CapabilityCell([string]$State, [string]$Reason) {
    return [ordered]@{ state = $State; reason = $Reason; supported = $false; comparable = $false }
}

function Get-HttpStatusCode([System.Management.Automation.ErrorRecord]$Failure) {
    $response = $Failure.Exception.PSObject.Properties['Response']
    if ($null -eq $response -or $null -eq $response.Value) { return $null }
    $status = $response.Value.PSObject.Properties['StatusCode']
    if ($null -eq $status -or $null -eq $status.Value) { return $null }
    return [int]$status.Value
}

function Get-ProviderModels {
    param([string]$BaseUrl, [hashtable]$Headers)
    $response = Invoke-RestMethod -Method Get -Uri "$BaseUrl/v1/models" -Headers $Headers -TimeoutSec 30 -NoProxy -MaximumRedirection 0
    if ($null -eq $response -or $null -eq $response.PSObject.Properties['data'] -or $response.data -isnot [array]) {
        throw [System.IO.InvalidDataException]::new('Invalid provider model list.')
    }
    foreach ($row in $response.data) {
        if ($null -eq $row -or $null -eq $row.PSObject.Properties['id'] -or
        $row.id -isnot [string] -or [string]::IsNullOrWhiteSpace($row.id)) {
            throw [System.IO.InvalidDataException]::new('Invalid provider model identity.')
        }
    }
    return $response.data
}

function ConvertTo-UnitEmbedding($Response, [int]$ExpectedDimensions) {
    if ($null -eq $Response -or $null -eq $Response.PSObject.Properties['data'] -or
        $Response.data -isnot [array] -or $Response.data.Count -ne 1 -or $null -eq $Response.data[0] -or
        $null -eq $Response.data[0].PSObject.Properties['embedding']) {
        throw [System.IO.InvalidDataException]::new('Expected exactly one embedding vector.')
    }
    $vector = $Response.data[0].embedding
    if ($vector -isnot [array] -or $vector.Count -eq 0 -or $vector.Count -gt 65536 -or
        ($ExpectedDimensions -gt 0 -and $vector.Count -ne $ExpectedDimensions)) {
        throw [System.IO.InvalidDataException]::new('Invalid or inconsistent embedding dimensions.')
    }
    $normalized = [double[]]::new($vector.Count)
    $scale = 0.0
    for ($i = 0; $i -lt $vector.Count; $i++) {
        $value = $vector[$i]
        if ($value -isnot [int] -and $value -isnot [long] -and $value -isnot [double] -and
        $value -isnot [float] -and $value -isnot [decimal]) {
            throw [System.IO.InvalidDataException]::new('The embedding contains a non-numeric element.')
        }
        $number = [double]$value
        if ([double]::IsNaN($number) -or [double]::IsInfinity($number)) {
            throw [System.IO.InvalidDataException]::new('The embedding contains a non-finite element.')
        }
        $normalized[$i] = $number
        $scale = [Math]::Max($scale, [Math]::Abs($number))
    }
    if ($scale -eq 0) { throw [System.IO.InvalidDataException]::new('The embedding has zero norm.') }
    $squares = 0.0
    for ($i = 0; $i -lt $normalized.Length; $i++) {
        $normalized[$i] /= $scale
        $squares += $normalized[$i] * $normalized[$i]
    }
    $norm = [Math]::Sqrt($squares)
    for ($i = 0; $i -lt $normalized.Length; $i++) { $normalized[$i] /= $norm }
    return ,$normalized
}

function Invoke-Embedding {
    param([string]$BaseUrl, [hashtable]$Headers, [string]$Model, [string]$Text, [int]$ExpectedDimensions = 0)
    $payload = @{ input = $Text }
    if (-not [string]::IsNullOrWhiteSpace($Model)) { $payload['model'] = $Model }
    $body = $payload | ConvertTo-Json -Depth 5 -Compress
    $response = Invoke-RestMethod -Method Post -Uri "$BaseUrl/v1/embeddings" -Headers $Headers -Body $body -TimeoutSec 120 -NoProxy -MaximumRedirection 0
    return ,(ConvertTo-UnitEmbedding -Response $response -ExpectedDimensions $ExpectedDimensions)
}

function Get-CosineSimilarity {
    param([double[]]$A, [double[]]$B)
    if ($A.Length -eq 0 -or $A.Length -ne $B.Length) {
        throw [System.IO.InvalidDataException]::new('Embedding dimensions differ.')
    }
    $dot = 0.0
    for ($i = 0; $i -lt $A.Length; $i++) { $dot += $A[$i] * $B[$i] }
    return [Math]::Max(-1.0, [Math]::Min(1.0, $dot))
}

function Get-Percentile {
    param([double[]]$Values, [double]$Percentile)
    if ($Values.Count -eq 0) { return $null }
    $sorted = $Values | Sort-Object
    $index = [Math]::Min($sorted.Count - 1, [Math]::Max(0, [int][Math]::Ceiling($Percentile / 100.0 * $sorted.Count) - 1))
    return [double]$sorted[$index]
}

function Measure-EmbeddingQuality {
    param([string]$Name, [string]$BaseUrl, [hashtable]$Headers, [string]$Model)

    if ([string]::IsNullOrWhiteSpace($Model)) {
        return New-CapabilityCell 'NOT RUN' 'no embedding model selected from the advertised models'
    }
    try {
        $probe = Invoke-Embedding -BaseUrl $BaseUrl -Headers $Headers -Model $Model -Text 'probe'
        $dimensions = $probe.Length
    } catch {
        $status = Get-HttpStatusCode $_
        # A plain 404 can mean a missing model or be forwarded by an intermediary. Only
        # explicit method/implementation refusal on the probe is classified as unsupported.
        if ($status -in 405, 501) { return New-CapabilityCell 'UNSUPPORTED' 'embedding method is not implemented' }
        return New-CapabilityCell 'FAILED' 'embedding probe failed or returned invalid data'
    }

    try {
        $docVectors = @{}
        foreach ($doc in $Corpus) {
            $docVectors[$doc.id] = Invoke-Embedding -BaseUrl $BaseUrl -Headers $Headers -Model $Model -Text $doc.text -ExpectedDimensions $dimensions
        }

        $latencies = New-Object System.Collections.Generic.List[double]
        $recallSum = 0.0; $mrrSum = 0.0; $ndcgSum = 0.0
        foreach ($query in $Queries) {
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $queryVector = Invoke-Embedding -BaseUrl $BaseUrl -Headers $Headers -Model $Model -Text $query.text -ExpectedDimensions $dimensions
            $sw.Stop()
            $latencies.Add($sw.Elapsed.TotalMilliseconds)
            $ranked = $Corpus |
                ForEach-Object { [pscustomobject]@{ id = $_.id; topic = $_.topic; score = (Get-CosineSimilarity -A $queryVector -B $docVectors[$_.id]) } } |
                Sort-Object -Property score -Descending | Select-Object -First $TopK
            $relevantTotal = ($Corpus | Where-Object { $_.topic -eq $query.topic }).Count
            $hits = @($ranked | Where-Object { $_.topic -eq $query.topic })
            $recallSum += ($hits.Count / [double]$relevantTotal)
            $firstRelevantRank = 0
            for ($i = 0; $i -lt $ranked.Count; $i++) {
                if ($ranked[$i].topic -eq $query.topic) { $firstRelevantRank = $i + 1; break }
            }
            if ($firstRelevantRank -gt 0) { $mrrSum += 1.0 / $firstRelevantRank }
            $dcg = 0.0
            for ($i = 0; $i -lt $ranked.Count; $i++) {
                if ($ranked[$i].topic -eq $query.topic) { $dcg += 1.0 / [Math]::Log(($i + 2), 2) }
            }
            $ideal = 0.0
            for ($i = 0; $i -lt [Math]::Min($TopK, $relevantTotal); $i++) { $ideal += 1.0 / [Math]::Log(($i + 2), 2) }
            if ($ideal -gt 0) { $ndcgSum += $dcg / $ideal }
        }

    } catch {
        return New-CapabilityCell 'FAILED' 'embedding campaign failed or returned invalid data; no partial score'
    }
    $count = [double]$Queries.Count
    $result = New-CapabilityCell 'DIAGNOSTIC' 'small retrieval corpus; no competitive verdict'
    $result.supported = $true
    $result['model'] = $Model
    $result['dimensions'] = $dimensions
    $result["recallAt$TopK"] = [Math]::Round($recallSum / $count, 4)
    $result['mrr'] = [Math]::Round($mrrSum / $count, 4)
    $result["ndcgAt$TopK"] = [Math]::Round($ndcgSum / $count, 4)
    $result['medianLatencyMs'] = [Math]::Round((Get-Percentile -Values $latencies.ToArray() -Percentile 50), 2)
    $result['p95LatencyMs'] = [Math]::Round((Get-Percentile -Values $latencies.ToArray() -Percentile 95), 2)
    return $result
}

function Measure-ChatLatencyBatch {
    param([object[]]$Targets, [string]$Token)
    $results = [ordered]@{}
    foreach ($target in $Targets) {
        $results[$target.Name] = New-CapabilityCell 'NOT RUN' 'no chat model advertised'
    }
    $eligible = @($Targets | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_.Model) })
    $batch = [ordered]@{ results = $results; parityEvidence = $null; referenceReport = $null }
    if ($eligible.Count -eq 0) { return $batch }

    $referenceScript = Join-Path $PSScriptRoot 'benchmark-reference-stream.ps1'
    if (-not (Test-Path $referenceScript)) { throw "Reference streaming benchmark is missing: $referenceScript" }
    $caseSpecs = @($eligible | ForEach-Object { "$($_.Name)=$($_.BaseUrl.TrimEnd('/'))|$($_.Model)" })

    try {
        # Never consume a fixed child report left by an earlier invocation.
        # The stable top-level summary links to this invocation's fresh child evidence.
        $referenceRoot = Join-Path $OutputDirectory 'reference-stream-chat'
        $null = New-Item -ItemType Directory -Path $referenceRoot -Force
        $referenceRun = 'run-' + [Guid]::NewGuid().ToString('N')
        $referenceOutput = Join-Path $referenceRoot $referenceRun
        $null = New-Item -ItemType Directory -Path $referenceOutput
        $referenceArguments = @{
            Cases = $caseSpecs
            ModelIdentity = $ChatModelIdentity
            ParuxToken = $Token
            Prompt = 'Explain what a hash table is in three sentences.'
            SystemPrompt = $ChatSystemPrompt
            DeveloperPrompt = $ChatDeveloperPrompt
            MaxTokens = $ChatMaxTokens
            Temperature = $ChatTemperature
            TopP = $ChatTopP
            FrequencyPenalty = $ChatFrequencyPenalty
            PresencePenalty = $ChatPresencePenalty
            Repetitions = $Repetitions
            TimeoutSeconds = 600
            OutputDirectory = $referenceOutput
        }
        if (-not [string]::IsNullOrWhiteSpace($ChatParityManifestPath)) {
            # The reference harness re-hashes the listed local model artifacts and validates the
            # declared runtime/context/warm-state parity before it can admit a speed assertion.
            # The manifest remains an operator attestation; provider-to-file loading is not
            # independently provable through the common OpenAI-compatible API.
            $referenceArguments['ParityManifestPath'] = $ChatParityManifestPath
        }
        & $referenceScript @referenceArguments

        $reference = Get-Content -LiteralPath (Join-Path $referenceOutput 'reference-stream-benchmark.json') -Raw | ConvertFrom-Json
        $batch.parityEvidence = $reference.parityEvidence
        foreach ($target in $eligible) {
            $property = $reference.providers.PSObject.Properties[$target.Name]
            if ($null -eq $property -or
                -not [string]::Equals($property.Name, $target.Name, [StringComparison]::Ordinal)) {
                $results[$target.Name] = New-CapabilityCell 'FAILED' 'reference report omitted the exact requested provider'
                continue
            }
            $entry = $property.Value
            $modelProperty = if ($null -ne $entry) { $entry.PSObject.Properties['model'] } else { $null }
            if ($null -eq $modelProperty -or $modelProperty.Name -cne 'model' -or
                $modelProperty.Value -isnot [string] -or
                -not [string]::Equals($modelProperty.Value, $target.Model, [StringComparison]::Ordinal)) {
                $results[$target.Name] = New-CapabilityCell 'FAILED' 'reference report did not match the exact requested model'
                continue
            }
            if (-not $entry.reachable) {
                $state = if ($entry.completedRuns -gt 0) { 'INCONCLUSIVE' } else { 'FAILED' }
                $results[$target.Name] = New-CapabilityCell $state 'reference streaming campaign did not complete'
                $results[$target.Name]['requestedRuns'] = $entry.requestedRuns
                $results[$target.Name]['completedRuns'] = $entry.completedRuns
                continue
            }

            $result = $results[$target.Name]
            $result.state = 'DIAGNOSTIC'
            $result.reason = 'streaming measurements only; independent output quality not assessed'
            $result.supported = $true
            $result['exactTokenRateAvailableForAllRuns'] = [bool]$entry.exactTokenRateAvailableForAllRuns
            $result['exactDecodeRuns'] = $entry.comparableRuns
            $result['model'] = $modelProperty.Value
            $result['firstRequestMs'] = $entry.firstRequestMs
            $result['requestedRuns'] = $entry.requestedRuns
            $result['completedRuns'] = $entry.completedRuns
            $result['medianTtftMs'] = $entry.medianTtftMs
            $result['p95TtftMs'] = $entry.p95TtftMs
            $result['medianLastVisibleMs'] = $entry.medianLastVisibleMs
            $result['p95LastVisibleMs'] = $entry.p95LastVisibleMs
            $result['latencyEvidence'] = $reference.latencyEvidence
            $result['parityEvidenceStatus'] = $reference.parityEvidence.status
            $result['parityManifestSha256'] = $reference.parityEvidence.manifestSha256
            $result['providerSchedule'] = $reference.providerSchedule.strategy
            $result['medianOutputCharsPerSecond'] = $entry.medianOutputCharsPerSecond
            $result['medianDecodeTokensPerSecond'] = $entry.medianDecodeTokensPerSecond
            if (-not $result.exactTokenRateAvailableForAllRuns) {
                $result.state = 'INCONCLUSIVE'
                $result.reason = 'exact non-reasoning token evidence was not available for every run; decode comparison is inconclusive'
            }
        }
        $batch.referenceReport = "reference-stream-chat/$referenceRun/reference-stream-benchmark.json"
    } catch {
        $batch.parityEvidence = $null
        foreach ($target in $eligible) {
            $results[$target.Name] = New-CapabilityCell 'FAILED' 'reference chat benchmark failed'
        }
    }
    return $batch
}

function Get-ChatComparisonEvidence {
    param([System.Collections.IDictionary]$Providers, [object[]]$ProviderEndpoints, [int]$RunCount, $ParityEvidence)

    $reasons = [System.Collections.Generic.List[string]]::new()
    if ($Providers.Count -lt 2) { $reasons.Add('At least two requested providers are required.') }
    if ($RunCount -lt 20) { $reasons.Add('At least 20 measured repetitions per provider are required; this is smoke-only.') }

    # BaseUrl has already passed Resolve-BenchmarkBaseUrl. Use ordinal equality so
    # a meaningful case difference in a path is not erased.
    $endpointKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($endpoint in $ProviderEndpoints) { $null = $endpointKeys.Add($endpoint.BaseUrl) }
    $hasDuplicateBaseUrls = $endpointKeys.Count -lt $ProviderEndpoints.Count
    if ($hasDuplicateBaseUrls) {
        $reasons.Add('Multiple requested provider labels share the same normalized base URL.')
    }

    $unqualified = @(
        foreach ($name in $Providers.Keys) {
            $chat = $Providers[$name].chat
            if (-not $Providers[$name].reachable -or -not $chat.supported -or
                -not $chat.exactTokenRateAvailableForAllRuns -or
                $chat.requestedRuns -ne $RunCount -or $chat.completedRuns -ne $RunCount -or
                $chat.exactDecodeRuns -ne $RunCount -or $null -eq $chat.medianDecodeTokensPerSecond) {
                $name
            }
        }
    )
    if ($unqualified.Count -gt 0) {
        $reasons.Add("Missing completed exact chat evidence for requested providers: $($unqualified -join ', ').")
    }

    $referenceParityEligible = $null -ne $ParityEvidence -and
        $ParityEvidence.speedAssertionEligible -eq $true -and $ParityEvidence.postRunIntegrityVerified -eq $true
    if (-not $referenceParityEligible) {
        $status = if ($null -eq $ParityEvidence) { 'no reference result' } else { [string]$ParityEvidence.status }
        $reasons.Add("The reference parity gate did not qualify with verified post-run integrity ($status).")
    }

    return [ordered]@{
        comparable = ($reasons.Count -eq 0)
        reasons = @($reasons.ToArray())
        unqualifiedRequestedProviders = $unqualified
        referenceParityEligible = $referenceParityEligible
        hasDuplicateBaseUrls = $hasDuplicateBaseUrls
    }
}

$chatModelOverrides = @{}
foreach ($mapping in $ChatModels) {
    $separator = $mapping.IndexOf('=')
    if ($separator -le 0 -or $separator -ge ($mapping.Length - 1)) {
        throw "Invalid ChatModels entry '$mapping'. Expected provider=modelId."
    }
    $overrideName = $mapping.Substring(0, $separator).Trim()
    $overrideModel = $mapping.Substring($separator + 1)
    if ($overrideModel.Length -ne $overrideModel.Trim().Length -or $overrideModel -match '[\p{Cc}]') {
        throw 'ChatModels model IDs cannot have outer whitespace or control characters.'
    }
    if ($chatModelOverrides.ContainsKey($overrideName)) { throw "ChatModels contains duplicate provider '$overrideName'." }
    $chatModelOverrides[$overrideName] = $overrideModel
}

# Validate the complete benchmark request before reading the credential, starting a
# network request, or publishing an output directory.
$providerNames = @{}
$providerEndpoints = @(foreach ($spec in $Providers) {
    $separator = $spec.IndexOf('=')
    if ($separator -le 0 -or $separator -ge ($spec.Length - 1)) {
        throw 'Invalid provider. Expected name=baseUrl.'
    }
    $name = $spec.Substring(0, $separator).Trim()
    if ($name -notmatch '^[A-Za-z0-9_.-]+$') { throw 'Invalid provider name.' }
    if ($providerNames.ContainsKey($name)) { throw "Duplicate provider name '$name'." }
    $providerNames[$name] = $true
    [pscustomobject]@{
        Name = $name
        BaseUrl = Resolve-BenchmarkBaseUrl -Name $name -RawUrl $spec.Substring($separator + 1).Trim()
    }
})
foreach ($overrideName in $chatModelOverrides.Keys) {
    if (-not $providerNames.ContainsKey($overrideName)) { throw "ChatModels references unknown provider '$overrideName'." }
}

$embeddingModelOverrides = @{}
foreach ($mapping in $EmbeddingModels) {
    $separator = $mapping.IndexOf('=')
    if ($separator -le 0 -or $separator -ge ($mapping.Length - 1)) {
        throw 'Invalid EmbeddingModels entry. Expected provider=modelId.'
    }
    $overrideName = $mapping.Substring(0, $separator).Trim()
    $overrideModel = $mapping.Substring($separator + 1)
    if ([string]::IsNullOrWhiteSpace($overrideModel) -or $overrideModel -match '[\p{Cc}]') {
        throw 'Invalid EmbeddingModels model ID.'
    }
    if (-not $providerNames.ContainsKey($overrideName)) { throw 'EmbeddingModels references an unknown provider.' }
    if ($embeddingModelOverrides.ContainsKey($overrideName)) { throw 'EmbeddingModels contains a duplicate provider.' }
    $embeddingModelOverrides[$overrideName] = $overrideModel
}

$paruxEndpoint = $providerEndpoints | Where-Object { $_.Name -ieq 'parux' } | Select-Object -First 1
$token = if ($null -ne $paruxEndpoint) {
    Resolve-BenchmarkPaRuXToken -BaseUrl $paruxEndpoint.BaseUrl -Provided $ParuxToken
} else { '' }
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

$report = [ordered]@{
    schemaVersion = 6
    generatedUtc = (Get-Date).ToUniversalTime().ToString('o')
    machine = [ordered]@{
        os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        processorCount = [Environment]::ProcessorCount
        note = 'Record actual active accelerators separately; this harness does not infer hardware from product name.'
    }
    corpusDocuments = $Corpus.Count
    queries = $Queries.Count
    topK = $TopK
    chatBenchmark = [ordered]@{
        modelIdentityLabel = $ChatModelIdentity
        modelIdentitySource = 'caller-supplied label; runtime model bytes are not independently inspected'
        modelWeightParity = if ([string]::IsNullOrWhiteSpace($ChatParityManifestPath)) {
            'not independently verified; no parity manifest supplied'
        } else {
            'operator-attested manifest; artifact files are re-hashed, but provider-to-file loading is not independently verified'
        }
        parityManifestSource = if ([string]::IsNullOrWhiteSpace($ChatParityManifestPath)) { 'not-provided' } else { 'operator-attested; see reference-stream parity evidence' }
        prompt = 'Explain what a hash table is in three sentences.'
        systemInstructions = $ChatSystemPrompt
        developerInstructions = $ChatDeveloperPrompt
        toolSchemas = 'none'
        temperature = $ChatTemperature
        topP = $ChatTopP
        frequencyPenalty = $ChatFrequencyPenalty
        presencePenalty = $ChatPresencePenalty
        reasoningEffort = 'none'
        maxTokens = $ChatMaxTokens
        repetitions = $Repetitions
        providerSchedule = 'paired-round-robin with rotating start provider'
    }
    providers = [ordered]@{}
}

$chatTargets = [System.Collections.Generic.List[object]]::new()
foreach ($endpoint in $providerEndpoints) {
    $name = $endpoint.Name
    $baseUrl = $endpoint.BaseUrl
    Write-Host "== $name" -ForegroundColor Cyan
    $headers = New-Headers -Name $name -Token $token
    try { $models = @(Get-ProviderModels -BaseUrl $baseUrl -Headers $headers) }
    catch {
        Write-Warning '  model listing failed; neither benchmark was attempted'
        $report.providers[$name] = [ordered]@{ reachable = $false; discoveryState = 'FAILED'
            embedding = (New-CapabilityCell 'NOT RUN' 'model discovery failed')
            chat = (New-CapabilityCell 'NOT RUN' 'model discovery failed') }
        continue
    }
    $hasEmbeddingOverride = $embeddingModelOverrides.ContainsKey($name)
    if ($models.Count -eq 0) {
        $embeddingReason = if ($hasEmbeddingOverride) {
            'requested embedding model is not advertised by this provider'
        } else { 'no model advertised' }
        $report.providers[$name] = [ordered]@{ reachable = $true; discoveryState = 'DIAGNOSTIC'; models = @()
            embedding = (New-CapabilityCell 'NOT RUN' $embeddingReason)
            chat = (New-CapabilityCell 'NOT RUN' 'no model advertised') }
        continue
    }

    $ids = @($models | ForEach-Object { $_.id })
    $embeddingModel = if ($hasEmbeddingOverride) {
        $embeddingModelOverrides[$name]
    } else {
        @($ids | Where-Object { $_ -match 'embed' }) | Select-Object -First 1
    }
    # PowerShell comparison operators are culture-sensitive; string equality via
    # Array.IndexOf preserves the provider's exact model ID.
    $embeddingOverrideMissing = $hasEmbeddingOverride -and [Array]::IndexOf($ids, $embeddingModel) -lt 0
    $embeddingResult = if ($embeddingOverrideMissing) {
        New-CapabilityCell 'NOT RUN' 'requested embedding model is not advertised by this provider'
    } else {
        Measure-EmbeddingQuality -Name $name -BaseUrl $baseUrl -Headers $headers -Model $embeddingModel
    }
    $advertisedChatModel = @($ids | Where-Object { $_ -notmatch 'embed' }) | Select-Object -First 1
    $chatModel = if ($chatModelOverrides.ContainsKey($name)) { [string]$chatModelOverrides[$name] } else { [string]$advertisedChatModel }
    Write-Host "  embedding model: $(if ($embeddingOverrideMissing) { '(requested alias not advertised)' } elseif ($embeddingModel) { $embeddingModel } else { '(none)' })"
    Write-Host "  chat model:      $(if ($chatModel) { $chatModel } else { '(none)' })"

    $chatResult = New-CapabilityCell 'NOT RUN' $null
    if ([string]::IsNullOrWhiteSpace($chatModel)) {
        $chatResult.reason = 'no chat model advertised'
    } elseif ($chatModelOverrides.ContainsKey($name) -and [Array]::IndexOf($ids, $chatModel) -lt 0) {
        $chatResult.reason = "requested chat model '$chatModel' is not advertised by this provider"
    } else {
        $chatResult.reason = 'awaiting paired multi-provider measurement'
        $chatTargets.Add([pscustomobject]@{ Name = $name; BaseUrl = $baseUrl; Model = $chatModel })
    }

    $report.providers[$name] = [ordered]@{
        reachable = $true
        discoveryState = 'DIAGNOSTIC'
        models = $ids
        embedding = $embeddingResult
        chat = $chatResult
    }
}

$chatBatch = Measure-ChatLatencyBatch -Targets $chatTargets.ToArray() -Token $token
foreach ($target in $chatTargets) {
    $report.providers[$target.Name]['chat'] = $chatBatch.results[$target.Name]
}
$chatComparison = Get-ChatComparisonEvidence -Providers $report.providers -ProviderEndpoints $providerEndpoints -RunCount $Repetitions -ParityEvidence $chatBatch.parityEvidence
$report.chatBenchmark['referenceReport'] = $chatBatch.referenceReport
$report.chatBenchmark['comparison'] = $chatComparison
foreach ($name in $report.providers.Keys) {
    $chat = $report.providers[$name].chat
    $chat.comparable = $chatComparison.comparable
    $chat['speedAssertionEligible'] = $chatComparison.comparable
}

$report['coverageMatrix'] = @(
    foreach ($name in $report.providers.Keys) {
        $provider = $report.providers[$name]
        foreach ($capability in @('streaming_chat', 'embedding_retrieval')) {
            $cell = if ($capability -eq 'streaming_chat') { $provider.chat } else { $provider.embedding }
            [pscustomobject]@{ provider = $name; capability = $capability
                state = $cell.state; reason = $cell.reason }
        }
    }
)

$jsonPath = Join-Path $OutputDirectory 'competitor-benchmark.json'
$report | ConvertTo-Json -Depth 14 | Set-Content -Path $jsonPath -Encoding UTF8

$md = New-Object System.Text.StringBuilder
$null = $md.AppendLine('# Local-AI runtime comparison')
$null = $md.AppendLine()
$null = $md.AppendLine("Generated: $($report.generatedUtc)")
$null = $md.AppendLine("Machine: $($report.machine.os), $($report.machine.processorCount) logical processors.")
$null = $md.AppendLine("Chat identity label: $ChatModelIdentity (caller supplied; it is not proof of parity). The same prompt, optional system/developer instructions, tool-free request profile, sampling settings, reasoning effort and output limit are sent to every provider.")
$null = $md.AppendLine("Parity manifest: $($report.chatBenchmark.parityManifestSource). Even a matching manifest is an operator attestation: the harness re-hashes listed artifact files but cannot independently prove which file a third-party provider loaded.")
$null = $md.AppendLine('Chat providers are measured together with a rotating paired round-robin schedule. The first request is not a cold-load claim; model residency and cache state are not independently controlled. The model identity label does not prove identical weights, tokenizer, templates or provider-side runtime settings.')
$null = $md.AppendLine()
$null = $md.AppendLine('## Capability coverage (no competitive verdict)')
$null = $md.AppendLine('| Provider | Capability | State |')
$null = $md.AppendLine('|---|---|---|')
foreach ($row in $report.coverageMatrix) {
    $null = $md.AppendLine("| $($row.provider) | $($row.capability) | $($row.state) |")
}
$null = $md.AppendLine()
$null = $md.AppendLine("## Embedding retrieval quality ($($report.corpusDocuments) documents, $($report.queries) paraphrased queries, top-$TopK)")
$null = $md.AppendLine()
$null = $md.AppendLine("| Provider | Model | Dims | Recall@$TopK | MRR | nDCG@$TopK | Median ms | p95 ms |")
$null = $md.AppendLine('|---|---|---:|---:|---:|---:|---:|---:|')
foreach ($name in $report.providers.Keys) {
    $p = $report.providers[$name]
    if (-not $p.reachable) { $null = $md.AppendLine("| $name | _unreachable_ | | | | | | |"); continue }
    $e = $p.embedding
    if (-not $e.supported) { $null = $md.AppendLine("| $name | _$($e.reason)_ | | | | | | |"); continue }
    $null = $md.AppendLine("| $name | $($e.model) | $($e.dimensions) | $($e["recallAt$TopK"]) | $($e.mrr) | $($e["ndcgAt$TopK"]) | $($e.medianLatencyMs) | $($e.p95LatencyMs) |")
}
$null = $md.AppendLine()
$null = $md.AppendLine('## Chat latency and decode throughput')
$null = $md.AppendLine()
$campaignComparable = if ($chatComparison.comparable) { 'yes' } else { 'no' }
if ($null -ne $chatBatch.referenceReport) {
    $null = $md.AppendLine("[Reference stream evidence]($($chatBatch.referenceReport)).")
}
$null = $md.AppendLine("Whole requested chat campaign comparable: **$campaignComparable**.")
foreach ($reason in $chatComparison.reasons) { $null = $md.AppendLine("- $reason") }
$null = $md.AppendLine('Exact decode rates are diagnostic when the campaign is not comparable. Distinct base URLs do not prove separate runtimes; a comparable campaign alone does not establish a winner or output quality.')
$null = $md.AppendLine()
$null = $md.AppendLine('| Provider | Model | First request ms | Median TTFT ms | p95 TTFT ms | Median last visible ms | p95 last visible ms | Exact decode tok/s | Comparable |')
$null = $md.AppendLine('|---|---|---:|---:|---:|---:|---:|---:|---|')
foreach ($name in $report.providers.Keys) {
    $p = $report.providers[$name]
    if (-not $p.reachable) { $null = $md.AppendLine("| $name | _unreachable_ | | | | | | | no |"); continue }
    $c = $p.chat
    if (-not $c.supported) { $null = $md.AppendLine("| $name | _$($c.reason)_ | | | | | | | no |"); continue }
    $rate = if ($null -eq $c.medianDecodeTokensPerSecond) { 'inconclusive' } else { [string]$c.medianDecodeTokensPerSecond }
    $comparable = if ($c.comparable) { 'yes' } else { 'no' }
    $null = $md.AppendLine("| $name | $($c.model) | $($c.firstRequestMs) | $($c.medianTtftMs) | $($c.p95TtftMs) | $($c.medianLastVisibleMs) | $($c.p95LastVisibleMs) | $rate | $comparable |")
}
$null = $md.AppendLine()
$null = $md.AppendLine('First request is not a cold-load claim. Chat metrics come from benchmark-reference-stream.ps1; TTFT and last-visible latency are separately measured from request submission to non-empty content deltas. p95 is smoke-only below 20 repetitions. SSE chunks are never counted as tokens. Exact decode tok/s is withheld when usage or zero-reasoning evidence is missing. Unsupported/inconclusive cases are never scored as zero or treated as a win.')

$mdPath = Join-Path $OutputDirectory 'competitor-benchmark.md'
$md.ToString() | Set-Content -Path $mdPath -Encoding UTF8
Write-Host ''
Write-Host "JSON:     $jsonPath" -ForegroundColor Green
Write-Host "Markdown: $mdPath" -ForegroundColor Green
