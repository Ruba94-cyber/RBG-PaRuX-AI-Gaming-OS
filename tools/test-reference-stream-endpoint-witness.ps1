#requires -Version 7.4
# Offline provenance cases: evaluate only pure production functions; never invoke the benchmark.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
. (Join-Path $root 'scripts/benchmark-endpoint-policy.ps1')
$benchmark = Join-Path $root 'scripts/benchmark-reference-stream.ps1'
$tokens = $null
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($benchmark, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -ne 0) { throw 'Benchmark script does not parse.' }
$names = @('Has-Property', 'Parse-Case', 'Get-ReferenceChatUri', 'Get-Sha256File', 'Get-Sha256Bytes',
    'Get-ManifestInteger', 'Assert-ParityJsonUniqueProperties', 'Assert-UnambiguousParityJson',
    'Read-BoundedParityBytes', 'Read-ParityManifest', 'Update-ParityIntegrity', 'Assert-ParityEligibility')
foreach ($name in $names) {
    $syntax = $ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if ($syntax.Count -ne 1) { throw 'Expected one production function definition.' }
    . ([scriptblock]::Create($syntax[0].Extent.Text))
}

function Require([bool]$Condition, [string]$Case) {
    if (-not $Condition) { throw "Failed fixture: $Case" }
}

function Must-Refuse($Evidence) {
    try { Assert-ParityEligibility $Evidence }
    catch {
        Require ($_.Exception.Message -match 'distinct attested chat endpoints') 'fixed refusal'
        return
    }
    throw 'Invalid parity evidence passed the direct assertion gate.'
}

function Endpoint-Hash([string]$CanonicalEndpoint) {
    return [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData(
        [System.Text.Encoding]::UTF8.GetBytes($CanonicalEndpoint))).ToLowerInvariant()
}

function Entry([string]$Model, [string]$Artifact, [string]$CanonicalEndpoint) {
    return [ordered]@{
        apiModelId = $Model
        artifactPath = $Artifact
        artifactSha256 = (Get-Sha256File $Artifact)
        runtimeSettingsSha256 = 'a' * 64
        chatTemplateSha256 = 'b' * 64
        contextTokens = 8192
        parallel = 1
        warmStateConfirmed = $true
        warmupRequests = 2
        verificationNote = 'synthetic parity attestation'
        endpointSha256 = (Endpoint-Hash $CanonicalEndpoint)
    }
}

$temporary = [System.IO.Directory]::CreateTempSubdirectory('parux-parity-witness-').FullName
try {
    $artifact = Join-Path $temporary 'synthetic-weights'
    [System.IO.File]::WriteAllText($artifact, 'synthetic byte fixture, not a model')
    $path = Join-Path $temporary 'parity.json'
    $first = Parse-Case 'alpha=HTTP://WITNESS.invalid:80/Alpha/|model-a'
    $second = Parse-Case 'beta=http://witness.invalid:8080/Alpha|model-b'
    $alias = Parse-Case 'beta=http://witness.invalid/Alpha|model-b'
    $pathChanged = Parse-Case 'alpha=http://witness.invalid/alpha|model-a'
    $portChanged = Parse-Case 'alpha=http://witness.invalid:8081/Alpha|model-a'
    $canonical = 'http://witness.invalid/Alpha/v1/chat/completions'
    Require ((Get-ReferenceChatUri $first).AbsoluteUri -ceq $canonical) 'normalize host, default port and trailing slash'
    Require ((Get-ReferenceChatUri $alias).AbsoluteUri -ceq $canonical) 'alias normalized to same request'
    try { $null = Parse-Case 'alpha=http://user@witness.invalid/Alpha|model-a'; throw 'Accepted userinfo.' }
    catch { Require ($_.Exception.Message -match 'without user info') 'userinfo refused by shared transport fence' }

    $manifest = [ordered]@{
        schemaVersion = 1
        verifiedBy = 'synthetic fixture'
        verifiedUtc = [DateTimeOffset]::UtcNow.ToString('o')
        providers = [ordered]@{
            alpha = (Entry 'model-a' $artifact $canonical)
            beta = (Entry 'model-b' $artifact 'http://witness.invalid:8080/Alpha/v1/chat/completions')
        }
    }
    function Snapshot([object[]]$Cases) {
        $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path
        return Read-ParityManifest -Path $path -CasesToCheck $Cases -RunCount 20
    }

    $good = Snapshot @($first, $second)
    Assert-ParityEligibility $good
    Require ($good.endpointWitnessesVerified -and $good.distinctNormalizedEndpoints) 'distinct exact witness gate'
    Require ($good.providerEvidence.alpha.endpointSha256 -ceq (Endpoint-Hash $canonical)) 'digest bound to actual URL'
    Require (($good | ConvertTo-Json -Depth 8) -notmatch 'witness\.invalid') 'report omits raw endpoint'
    Update-ParityIntegrity $good
    Require ($good.postRunIntegrityVerified -and $good.speedAssertionEligible) 'post-run manifest and artifact still verified'
    Set-Content -LiteralPath $artifact 'different synthetic bytes'
    Update-ParityIntegrity $good
    Require (-not $good.speedAssertionEligible -and $good.status -eq 'invalidated-during-run') 'post-run artifact mutation still blocks'
    [System.IO.File]::WriteAllText($artifact, 'synthetic byte fixture, not a model')

    foreach ($changed in @($pathChanged, $portChanged)) {
        $bad = Snapshot @($changed, $second)
        Require (-not $bad.endpointWitnessesVerified -and $bad.distinctNormalizedEndpoints) 'different path casing or port rejects pinned digest'
        Must-Refuse $bad
    }
    $manifest.providers.beta.endpointSha256 = Endpoint-Hash $canonical
    $duplicate = Snapshot @($first, $alias)
    Require ($duplicate.endpointWitnessesVerified -and -not $duplicate.distinctNormalizedEndpoints) 'same endpoint aliases remain diagnostics'
    Must-Refuse $duplicate

    $manifest.providers.beta.endpointSha256 = Endpoint-Hash 'http://witness.invalid:8080/Alpha/v1/chat/completions'
    $manifest.providers.alpha.Remove('endpointSha256')
    $legacy = Snapshot @($first, $second)
    Require ($legacy.status -eq 'operator-attested' -and $legacy.providerEvidence.alpha.artifactSha256) 'legacy artifact attestation stays readable'
    Require (-not $legacy.endpointWitnessesVerified -and -not $legacy.speedAssertionEligible) 'legacy manifest is diagnostic only'
    Must-Refuse $legacy

    $manifest.providers.alpha.endpointSha256 = @((Endpoint-Hash $canonical))
    $malformed = Snapshot @($first, $second)
    Require (-not $malformed.endpointWitnessesVerified -and -not $malformed.speedAssertionEligible) 'array digest is not trust evidence'
    Must-Refuse $malformed
    $manifest.providers.alpha.endpointSha256 = Endpoint-Hash $canonical
    $validJson = $manifest | ConvertTo-Json -Depth 8 -Compress
    foreach ($ambiguous in @(
        $validJson.Replace('"endpointSha256":', ('"ENDPOINTSHA256":"' + ('7' * 64) + '","endpointSha256":')),
        $validJson.Replace('"endpointSha256":', ('"endpoin' + '\u0074' + 'Sha256":"' + ('7' * 64) + '","endpointSha256":')),
        $validJson.Replace('"alpha":', '"ALPHA":{},"alpha":'),
        $validJson.Replace('"alpha":', '"alpha":{},"alpha":')
    )) {
        Set-Content -LiteralPath $path -Value $ambiguous
        try {
            $null = Read-ParityManifest -Path $path -CasesToCheck @($first, $second) -RunCount 20
            throw 'Duplicate witness or alias unexpectedly accepted.'
        } catch { Require ($_.Exception.Message -eq 'Parity manifest contains a repeated JSON property.') 'reject duplicates before conversion' }
    }

    Set-Content -LiteralPath $path -Value ('[' * 40 + '0' + ']' * 40)
    try {
        $null = Read-ParityManifest -Path $path -CasesToCheck @($first, $second) -RunCount 20
        throw 'Deep nested manifest unexpectedly accepted.'
    } catch { Require ($_.Exception.Message -match 'nesting limit') 'bounded manifest depth' }

    [System.IO.File]::WriteAllBytes($path, [byte[]]::new(1MB + 1))
    try {
        $null = Read-ParityManifest -Path $path -CasesToCheck @($first, $second) -RunCount 20
        throw 'Oversized manifest unexpectedly accepted.'
    } catch { Require ($_.Exception.Message -match '1 MiB') 'bounded manifest byte acquisition' }

    Write-Output 'PASS endpoint provenance, duplicate manifest rejection, normalization, legacy parity, and integrity.'
} finally {
    [System.IO.Directory]::Delete($temporary, $true)
}
