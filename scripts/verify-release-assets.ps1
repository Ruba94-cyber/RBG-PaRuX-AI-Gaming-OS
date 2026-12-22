<#
.SYNOPSIS
    Verifies a PaRuX release candidate locally without GitHub Actions.

.DESCRIPTION
    Checks the exact Windows MSI, detached signed envelope and machine-readable provenance against
    one version/source commit. The RSA signature, canonical update URL, manifest schema, MSI size and
    MSI SHA-256 are validated by PaRuX.ReleaseVerifier, which compiles the same verifier/trust anchor
    used by Desktop and the elevated Update Helper.

    With -RequireAndroid, the exact signed APK and Android provenance must also exist, match the same
    version/source commit/hash, and pass Android apksigner verification. -RequireTag additionally
    requires vX.Y.Z to resolve to the same source commit. This is an offline/local release gate; it
    creates or dispatches no GitHub Actions workflow.

    Split assets: GitHub release files are limited to 2 GiB, so a larger asset (for example the Corporate Lite ZIP) is
    published as <file>.part001... plus <file>.parts.sha256.txt (tools/split-release-asset.ps1). Every checksum
    list found in -InstallerDirectory (or -SplitAssetDirectory) is verified: each part's size (< 2 GiB) and SHA-256,
    consecutive numbering, no parts without their checksum list or unlisted parts, the streamed concatenation equal to the listed joined-file hash and,
    when the joined file is present, byte-identical to it. Nothing is relaxed for unsplit assets.

    Payload binding: provenance records the byte length and SHA-256 of every file that was harvested into the MSI.
    The verifier extracts the MSI with an administrative image (msiexec /a into a temp directory; this
    installs nothing), requires that tree to equal the provenance payload exactly, requires the four
    primary binaries inside it to embed the source commit, and, when -PublishDirectory is given,
    requires that directory to equal the same payload. A publish directory from another commit paired
    with a valid MSI therefore fails.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string]$Version,
    [string]$SourceCommit = "",
    [string]$InstallerDirectory = "",
    [string]$AndroidDirectory = "",
    [switch]$RequireAndroid,
    [switch]$RequireTag,
    # Optional: the published (pre-MSI) tree, normally artifacts\publish\win-x64. It must match the
    # provenance payload hashes (and therefore the MSI) file for file.
    [string]$PublishDirectory = "",
    # CycloneDX SBOM bound into the manifest. Defaults to artifacts\sbom\SBOM.windows.cyclonedx.json
    # when that file exists and -InstallerDirectory was not overridden.
    [string]$SbomPath = "",
    # Android version checks: versionName must equal -Version; versionCode must exceed the previous
    # release's. The previous code comes from -PreviousAndroidVersionCode, else -PreviousManifest
    # (an earlier release-candidate manifest), else the Git history of the Gradle file.
    [string]$AndroidGradleFile = "",
    [string]$PreviousManifest = "",
    [int]$PreviousAndroidVersionCode = -1,
    # When set, a single release-candidate manifest binding commit, version and every verified asset
    # hash is written here after all checks passed. Local file only; nothing is uploaded.
    [string]$ManifestOutput = "",
    # Opt in to checking an already-written exact manifest, after all normal
    # verification. Requires -ManifestOutput; never creates or replaces it.
    [switch]$ConfirmExistingManifest,
    # Directory holding <file>.partNNN + <file>.parts.sha256.txt. Defaults to -InstallerDirectory.
    [string]$SplitAssetDirectory = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ($ConfirmExistingManifest -and [string]::IsNullOrWhiteSpace($ManifestOutput)) {
    throw 'ConfirmExistingManifest requires the exact existing ManifestOutput path.'
}
# An extraction performed through an emulated host is not native package proof.
. (Join-Path $root 'tools/validation-runs/require-native-windows-amd64.ps1')
Assert-PaRuXNativeWindowsAmd64

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must be canonical major.minor.patch." }
$parts = $Version.Split('.')
$canonical = "$([int]$parts[0]).$([int]$parts[1]).$([int]$parts[2])"
if ($Version -cne $canonical) { throw "Version must not contain leading zeroes." }

if ([string]::IsNullOrWhiteSpace($SourceCommit)) {
    $headLines = @(& git -C $root rev-parse HEAD 2>$null)
    $headExit = $LASTEXITCODE
    if ($headExit -ne 0 -or $headLines.Count -eq 0) { throw "Could not resolve current Git HEAD." }
    $SourceCommit = $headLines[0]
}
$SourceCommit = ([string]$SourceCommit).Trim().ToLowerInvariant()
if ($SourceCommit -notmatch '^[0-9a-f]{40}$') { throw "SourceCommit must be a canonical 40-hex Git SHA." }

if ($RequireTag) {
    $tag = "v$Version"
    $tagLines = @(& git -C $root rev-parse --verify -q "$tag^{commit}" 2>$null)
    $tagExit = $LASTEXITCODE
    $tagCommit = if ($tagLines.Count -gt 0) { $tagLines[0] } else { '' }
    if ($tagExit -ne 0 -or [string]::IsNullOrWhiteSpace([string]$tagCommit)) {
        throw "Required release tag $tag is unavailable."
    }
    $tagCommit = ([string]$tagCommit).Trim().ToLowerInvariant()
    if ($tagCommit -ne $SourceCommit) {
        throw "Release tag $tag resolves to $tagCommit, not expected source $SourceCommit."
    }
}

$installerDirectoryOverridden = -not [string]::IsNullOrWhiteSpace($InstallerDirectory)
if ([string]::IsNullOrWhiteSpace($InstallerDirectory)) {
    $InstallerDirectory = Join-Path $root "artifacts\installer"
}
$InstallerDirectory = [IO.Path]::GetFullPath($InstallerDirectory)
if (-not (Test-Path $InstallerDirectory -PathType Container)) {
    throw "Installer directory not found: $InstallerDirectory"
}

$msi = Join-Path $InstallerDirectory "PaRuX-$Version-win-x64.msi"
$envelope = Join-Path $InstallerDirectory "PaRuX-$Version-win-x64.update.json"
$provenancePath = Join-Path $InstallerDirectory "PaRuX-$Version-release-provenance.json"
foreach ($required in @($msi, $envelope, $provenancePath)) {
    if (-not (Test-Path $required -PathType Leaf)) { throw "Required release artifact is missing: $required" }
}

function Read-WindowsSignedUpdateReceipt([object[]]$Lines, [string]$ExpectedVersion, [string]$ExpectedCommit) {
    # Normal dotnet build messages may accompany the single machine output.
    # Never accept a missing, duplicated, oversized or ambiguous JSON receipt.
    if ($Lines.Count -gt 4096) { throw 'Windows signed update verification emitted too much output.' }
    $jsonLines = @($Lines | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_.StartsWith('{') })
    if ($jsonLines.Count -ne 1 -or $jsonLines[0].Length -gt 4096) {
        throw 'Windows signed update verification did not provide one bounded byte receipt.'
    }
    $document = $null
    try {
        $document = [Text.Json.JsonDocument]::Parse($jsonLines[0])
        if ($document.RootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'object' }
        $fields = [Collections.Generic.Dictionary[string,Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
        foreach ($member in $document.RootElement.EnumerateObject()) {
            if (!$fields.TryAdd($member.Name, $member.Value)) { throw 'duplicate' }
        }
        $required = @('schemaVersion','scope','status','version','sourceCommit','envelopeSha256','msiSha256','msiSizeBytes')
        if ($fields.Count -ne $required.Count -or @($required | Where-Object { !$fields.ContainsKey($_) }).Count -ne 0) {
            throw 'shape'
        }
        [long]$size = 0
        if ($fields['schemaVersion'].ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            $fields['schemaVersion'].GetRawText() -cne '1' -or
            $fields['scope'].GetString() -cne 'signed update envelope and MSI byte identity only' -or
            $fields['status'].GetString() -cne 'PASS' -or
            $fields['version'].GetString() -cne $ExpectedVersion -or
            $fields['sourceCommit'].GetString() -cne $ExpectedCommit -or
            !$fields['msiSizeBytes'].TryGetInt64([ref]$size) -or $size -le 0 -or
            $fields['msiSizeBytes'].GetRawText() -cnotmatch '\A[1-9][0-9]{0,18}\z') {
            throw 'invalid release or size'
        }
        $msiHash = $fields['msiSha256'].GetString()
        $envelopeHash = $fields['envelopeSha256'].GetString()
        if ($msiHash -cnotmatch '\A[0-9a-f]{64}\z' -or $envelopeHash -cnotmatch '\A[0-9a-f]{64}\z') {
            throw 'invalid hash'
        }
        return [pscustomobject]@{ MsiSizeBytes = $size; MsiSha256 = $msiHash; EnvelopeSha256 = $envelopeHash }
    } catch { throw 'Windows signed update verification returned an invalid release byte receipt.' }
    finally { if ($null -ne $document) { $document.Dispose() } }
}

function Read-WindowsReleaseAssetBytes([string]$Path, [string]$Extension, [long]$MaximumBytes = [long]::MaxValue) {
    $file = Get-PaRuXResidentCandidateFile -ArtifactPath $Path -Extension $Extension
    $beforeLength = $file.Length
    $beforeWrite = $file.LastWriteTimeUtc
    $beforeCreation = $file.CreationTimeUtc
    $held = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $size = $held.Length
        if ($size -le 0 -or $size -gt $MaximumBytes -or $size -ne $beforeLength) { throw 'Windows release input size is unconfirmed.' }
        $sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($held)).ToLowerInvariant()
        $observed = Get-PaRuXResidentCandidateFile -ArtifactPath $Path -Extension $Extension
        if ($held.Position -ne $size -or $held.Length -ne $size -or $observed.Length -ne $size -or
            $observed.LastWriteTimeUtc -ne $beforeWrite -or $observed.CreationTimeUtc -ne $beforeCreation) {
            throw 'Windows release input changed during byte observation.'
        }
        return [pscustomobject]@{ SizeBytes = $size; Sha256 = $sha256; LastWriteTimeUtc = $observed.LastWriteTimeUtc;
            CreationTimeUtc = $observed.CreationTimeUtc }
    } finally { $held.Dispose() }
}

# Bound one materialized CycloneDX snapshot. Its JSON and the manifest
# measurement describe the same bytes rather than separate opens of a path.
function Read-WindowsReleaseSbom([string]$Path) {
    $maximumBytes = 16MB
    $file = Get-PaRuXResidentCandidateFile -ArtifactPath $Path -Extension '.json'
    $beforeLength = $file.Length
    $beforeWrite = $file.LastWriteTimeUtc
    $beforeCreation = $file.CreationTimeUtc
    $held = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $size = $held.Length
        if ($size -le 0 -or $size -gt $maximumBytes -or $size -ne $beforeLength) {
            throw 'Windows release SBOM must be a nonempty local JSON file of at most 16 MiB.'
        }
        $bytes = [byte[]]::new([int]$size)
        $position = 0
        while ($position -lt $bytes.Length) {
            $count = $held.Read($bytes, $position, $bytes.Length - $position)
            if ($count -le 0) { throw 'Windows release SBOM was incomplete.' }
            $position += $count
        }
        $offset = if ($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191) { 3 } else { 0 }
        $document = $null
        try {
            $text = [Text.UTF8Encoding]::new($false, $true).GetString($bytes, $offset, $bytes.Length - $offset)
            $document = [Text.Json.JsonDocument]::Parse($text)
            if ($document.RootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
                throw 'Expected a CycloneDX object.'
            }
            $fields = [Collections.Generic.Dictionary[string,Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
            foreach ($property in $document.RootElement.EnumerateObject()) {
                if ($property.Name -in @('bomFormat', 'specVersion')) {
                    if ($property.Name -cnotin @('bomFormat', 'specVersion') -or !$fields.TryAdd($property.Name, $property.Value)) {
                        throw 'Ambiguous CycloneDX identity.'
                    }
                }
            }
            if (!$fields.ContainsKey('bomFormat') -or !$fields.ContainsKey('specVersion') -or
                $fields['bomFormat'].ValueKind -ne [Text.Json.JsonValueKind]::String -or
                $fields['specVersion'].ValueKind -ne [Text.Json.JsonValueKind]::String -or
                $fields['bomFormat'].GetString() -cne 'CycloneDX' -or
                [string]::IsNullOrWhiteSpace($fields['specVersion'].GetString())) {
                throw 'Expected a CycloneDX object.'
            }
        } catch { throw 'Windows release SBOM is not an unambiguous CycloneDX JSON object.' }
        finally { if ($null -ne $document) { $document.Dispose() } }

        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        $observed = Get-PaRuXResidentCandidateFile -ArtifactPath $Path -Extension '.json'
        if ($held.Position -ne $size -or $held.Length -ne $size -or $observed.Length -ne $size -or
            $observed.LastWriteTimeUtc -ne $beforeWrite -or $observed.CreationTimeUtc -ne $beforeCreation) {
            throw 'Windows release SBOM changed during the byte observation.'
        }
        return [pscustomobject]@{
            SizeBytes = $size; Sha256 = $digest; LastWriteTimeUtc = $beforeWrite; CreationTimeUtc = $beforeCreation
        }
    } finally { $held.Dispose() }
}

function Assert-WindowsReleaseSbomUnchanged([string]$Path, $Expected) {
    $actual = Read-WindowsReleaseAssetBytes $Path '.json' 16MB
    if ($actual.SizeBytes -ne $Expected.SizeBytes -or $actual.Sha256 -cne $Expected.Sha256 -or
        $actual.LastWriteTimeUtc -ne $Expected.LastWriteTimeUtc -or $actual.CreationTimeUtc -ne $Expected.CreationTimeUtc) {
        throw 'Windows release SBOM changed after its exact JSON was verified. No manifest was written or confirmed.'
    }
}

function Assert-WindowsReleaseAssetObservation([string]$Path, [string]$Extension, $Expected) {
    $current = Get-PaRuXResidentCandidateFile -ArtifactPath $Path -Extension $Extension
    if ($current.Length -ne $Expected.SizeBytes -or $current.LastWriteTimeUtc -ne $Expected.LastWriteTimeUtc -or
        $current.CreationTimeUtc -ne $Expected.CreationTimeUtc) {
        throw 'Windows release input changed before MSI payload review.'
    }
}

function Assert-WindowsSignedReleaseByteJoin($Receipt, $Msi, $Envelope) {
    if ($Msi.SizeBytes -ne $Receipt.MsiSizeBytes -or $Msi.Sha256 -cne $Receipt.MsiSha256 -or
        $Envelope.Sha256 -cne $Receipt.EnvelopeSha256) {
        throw 'Current Windows release bytes do not match the signed verifier receipt.'
    }
}

. (Join-Path $PSScriptRoot 'pre-signing-receipt.ps1')
# Validate the selected ordinary leaves before handing them to the existing verifier.
$null = Get-PaRuXResidentCandidateFile -ArtifactPath $msi -Extension '.msi'
$null = Get-PaRuXResidentCandidateFile -ArtifactPath $envelope -Extension '.json'
$maximumSignedWindowsEnvelopeBytes = 128KB # SignedAppUpdateVerifier.MaximumEnvelopeBytes
Write-Host "[release verify] authenticating signed Windows update + MSI bytes"
$signedWindowsLines = @(& dotnet run --project (Join-Path $root "tools\PaRuX.ReleaseVerifier\PaRuX.ReleaseVerifier.csproj") -c Release -- `
    --msi $msi `
    --envelope $envelope `
    --version $Version `
    --source-commit $SourceCommit `
    --format json)
if ($LASTEXITCODE -ne 0) { throw "PaRuX.ReleaseVerifier rejected the Windows release candidate." }
$signedWindowsReceipt = Read-WindowsSignedUpdateReceipt $signedWindowsLines $Version $SourceCommit

function Get-CanonicalHash([string]$path) {
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-UniqueReleaseAssetNames($Assets) {
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($asset in $Assets) {
        if (-not $names.Add($asset.fileName)) {
            throw 'Verified release inputs reuse a Windows asset filename; choose distinct names.'
        }
    }
}

function ConvertTo-ReleaseCandidateManifestBytes($Manifest) {
    $json = $Manifest | ConvertTo-Json -Depth 6
    return ,([Text.UTF8Encoding]::new($false).GetBytes($json))
}

function Read-HeldReleaseCandidateManifest([IO.Stream]$Held, [int]$Length) {
    if ($Held.Length -ne $Length) { throw 'Existing candidate manifest size differs.' }
    $bytes = [byte[]]::new($Length)
    $offset = 0
    while ($offset -lt $Length) {
        $read = $Held.Read($bytes, $offset, $Length - $offset)
        if ($read -le 0) { throw 'Existing candidate manifest read ended early.' }
        $offset += $read
    }
    if ($Held.ReadByte() -ne -1 -or $Held.Length -ne $Length) { throw 'Existing candidate manifest length changed.' }
    return ,$bytes
}

function Confirm-ExistingReleaseCandidateManifest([string]$Destination, $Manifest) {
    $refusal = 'The selected existing candidate manifest could not be confirmed as the exact newly verified bytes. No file was written.'
    try {
        $path = [IO.Path]::GetFullPath($Destination)
        if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT -and
            ($path -cnotmatch '^[A-Za-z]:[\\/]' -or
                [IO.DriveInfo]::new([IO.Path]::GetPathRoot($path)).DriveType -ne [IO.DriveType]::Fixed)) { throw $refusal }
        $expected = ConvertTo-ReleaseCandidateManifestBytes $Manifest
        if ($expected.Length -le 0 -or $expected.Length -gt 1MB) { throw $refusal }
        $before = Get-PaRuXResidentCandidateFile -ArtifactPath $path -Extension '.json'
        if ($before.FullName -cne $path -or $before.Length -ne $expected.Length) { throw $refusal }
        $write = $before.LastWriteTimeUtc
        $creation = $before.CreationTimeUtc
        $attributes = $before.Attributes
        $expectedBytes = [Convert]::ToBase64String($expected)
        function Read-CurrentManifestObservation {
            $file = Get-PaRuXResidentCandidateFile -ArtifactPath $path -Extension '.json'
            if ($file.FullName -cne $path -or $file.Length -ne $expected.Length -or
                $file.LastWriteTimeUtc -ne $write -or $file.CreationTimeUtc -ne $creation -or $file.Attributes -ne $attributes) {
                throw $refusal
            }
        }
        $held = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            if ([Convert]::ToBase64String((Read-HeldReleaseCandidateManifest $held $expected.Length)) -cne $expectedBytes) { throw $refusal }
            Read-CurrentManifestObservation
            # Reopen only the same ordinary path, never a link or fallback.
            # The first stream remains held. This is not a filesystem lease.
            $current = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            try {
                if ([Convert]::ToBase64String((Read-HeldReleaseCandidateManifest $current $expected.Length)) -cne $expectedBytes) { throw $refusal }
                Read-CurrentManifestObservation
            } finally { $current.Dispose() }
        } finally { $held.Dispose() }
    } catch { throw $refusal }
}

function Write-ReleaseCandidateManifest([string]$Destination, $Manifest) {
    $manifestPath = [IO.Path]::GetFullPath($Destination)
    if (Test-Path -LiteralPath $manifestPath) {
        throw 'Candidate manifest destination already exists; choose a new file.'
    }
    $parent = [IO.Path]::GetDirectoryName($manifestPath)
    [IO.Directory]::CreateDirectory($parent) | Out-Null
    $temporary = [IO.Path]::Combine($parent, '.parux-manifest-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    $created = $false
    try {
        $bytes = ConvertTo-ReleaseCandidateManifestBytes $Manifest
        $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        $created = $true
        try {
            $stream.Write($bytes, 0, $bytes.Length)
            $stream.Flush($true)
        } finally { $stream.Dispose() }
        # The same-directory no-replace move also refuses a file that appears
        # after the early check, including a verified asset or existing receipt.
        [IO.File]::Move($temporary, $manifestPath, $false)
        $created = $false
    } finally {
        if ($created) { [IO.File]::Delete($temporary) }
    }
    return $manifestPath
}

function Assert-WindowsReleaseProvenanceFacts($Provenance, [string]$ExpectedVersion, [string]$ExpectedCommit) {
    if ($Provenance -isnot [pscustomobject]) { throw "Windows release provenance must be a JSON object." }
    $keys = @($Provenance.PSObject.Properties.Name)
    if ($keys -cnotcontains 'schemaVersion' -or
        ($Provenance.schemaVersion -isnot [int] -and $Provenance.schemaVersion -isnot [long]) -or
        $Provenance.schemaVersion -ne 1) { throw "Unsupported Windows release provenance schema." }
    if ($keys -cnotcontains 'repository' -or $Provenance.repository -isnot [string] -or
        $Provenance.repository -cne "Ruba94-cyber/PaRuX-AI-Gaming-OS") { throw "Windows provenance repository mismatch." }
    if ($keys -cnotcontains 'version' -or $Provenance.version -isnot [string] -or
        $Provenance.version -cne $ExpectedVersion) { throw "Windows provenance version mismatch." }
    if ($keys -cnotcontains 'sourceCommit' -or $Provenance.sourceCommit -isnot [string] -or
        $Provenance.sourceCommit -cne $ExpectedCommit) { throw "Windows provenance source commit mismatch." }
    if ($keys -cnotcontains 'signingVerification' -or $Provenance.signingVerification -isnot [string] -or
        $Provenance.signingVerification -cne "rsa-sha256-self-verified") { throw "Windows provenance does not record signer self-verification." }
    if ($keys -cnotcontains 'buildMode' -or $Provenance.buildMode -isnot [string] -or
        $Provenance.buildMode -cne "release") { throw "Windows provenance does not record a release-mode build." }
    if ($keys -cnotcontains 'sourceTreeClean' -or $Provenance.sourceTreeClean -isnot [bool] -or
        -not $Provenance.sourceTreeClean) { throw "Windows provenance does not record a clean source tree." }
    if ($keys -cnotcontains 'payloadFiles' -or $Provenance.payloadFiles -isnot [array] -or
        $Provenance.payloadFiles.Length -eq 0) {
        throw "Windows provenance carries no payloadFiles array; the MSI contents are not bound to the build output. Rebuild with the current build-msi.ps1."
    }
    if ($keys -cnotcontains 'artifacts' -or $Provenance.artifacts -isnot [array]) {
        throw "Windows provenance does not carry an artifacts array."
    }
}

$provenanceText = Get-Content -LiteralPath $provenancePath -Raw
# ConvertFrom-Json can enumerate a single-row root array to a scalar in Windows PowerShell.
if ([string]::IsNullOrWhiteSpace($provenanceText) -or -not $provenanceText.TrimStart().StartsWith('{')) {
    throw "Windows release provenance must be a JSON object."
}
$provenance = $provenanceText | ConvertFrom-Json
Assert-WindowsReleaseProvenanceFacts $provenance $Version $SourceCommit

$winArtifacts = @($provenance.artifacts)
# The signed Windows producer emits exactly the MSI and its envelope. Separate
# Android, split assets and SBOM evidence do not belong to this receipt.
if ($winArtifacts.Count -ne 2) {
    throw "Windows provenance must list only the MSI and its signed envelope."
}
foreach ($artifactRow in $winArtifacts) {
    if ($artifactRow -isnot [pscustomobject] -or $artifactRow.PSObject.Properties.Name -cnotcontains 'fileName' -or
        $artifactRow.fileName -isnot [string] -or [string]::IsNullOrWhiteSpace($artifactRow.fileName)) {
        throw "Windows provenance contains a malformed artifact name."
    }
}
$manifestAssets = @()
$androidVersionReport = $null
$windowsMsi = Read-WindowsReleaseAssetBytes $msi '.msi'
$windowsEnvelope = Read-WindowsReleaseAssetBytes $envelope '.json' $maximumSignedWindowsEnvelopeBytes
Assert-WindowsSignedReleaseByteJoin $signedWindowsReceipt $windowsMsi $windowsEnvelope
foreach ($path in @($msi, $envelope)) {
    $name = [IO.Path]::GetFileName($path)
    $entry = @($winArtifacts | Where-Object { $_.fileName -ceq $name })
    if ($entry.Count -ne 1) { throw "Windows provenance must contain exactly one entry for $name." }
    $artifact = $entry[0]
    $keys = @($artifact.PSObject.Properties.Name)
    $observed = if ($path -ceq $msi) { $windowsMsi } else { $windowsEnvelope }
    $actualSize = $observed.SizeBytes
    $actualHash = $observed.Sha256
    if ($keys -cnotcontains 'sizeBytes' -or ($artifact.sizeBytes -isnot [int] -and $artifact.sizeBytes -isnot [long]) -or
        $artifact.sizeBytes -le 0 -or $artifact.sizeBytes -ne $actualSize) { throw "Windows provenance size mismatch for $name." }
    if ($keys -cnotcontains 'sha256' -or $artifact.sha256 -isnot [string] -or $artifact.sha256 -cne $actualHash) {
        throw "Windows provenance SHA-256 mismatch for $name."
    }
    $manifestAssets += [ordered]@{ fileName = $name; sizeBytes = $actualSize; sha256 = $actualHash }
}

# ---- source-tree/build-mode facts and payload binding -------------------------------------------
$expectedPayload = @{}
foreach ($entry in @($provenance.payloadFiles)) {
    if ($entry -isnot [pscustomobject] -or $entry.PSObject.Properties.Name -cnotcontains 'path' -or
        $entry.path -isnot [string] -or [string]::IsNullOrWhiteSpace($entry.path) -or
        $entry.PSObject.Properties.Name -cnotcontains 'sizeBytes' -or
        ($entry.sizeBytes -isnot [int] -and $entry.sizeBytes -isnot [long]) -or $entry.sizeBytes -lt 0 -or
        $entry.PSObject.Properties.Name -cnotcontains 'sha256' -or $entry.sha256 -isnot [string] -or
        $entry.sha256 -cnotmatch '\A[0-9a-f]{64}\z') { throw "Windows provenance contains a malformed payload row." }
    $key = ([string]$entry.path).Replace('\', '/')
    if ($expectedPayload.ContainsKey($key)) { throw "Windows provenance payload lists $key more than once." }
    $expectedPayload[$key] = @{ sizeBytes = [long]$entry.sizeBytes; sha256 = [string]$entry.sha256 }
}
$primaryBinaries = @("PaRuX.exe", "PaRuX.Server/PaRuX.Server.exe", "Cli/parux.exe", "UpdateHelper/PaRuX.UpdateHelper.exe")
foreach ($binary in $primaryBinaries) {
    if (-not $expectedPayload.ContainsKey($binary)) { throw "Windows provenance payload does not list primary binary $binary." }
}

Write-Host "[release verify] Windows provenance: PASS"

function Get-TreeHashes([string]$directory) {
    $fullDirectory = [IO.Path]::GetFullPath($directory)
    if ($fullDirectory -eq [IO.Path]::GetPathRoot($fullDirectory)) { throw 'A volume root cannot be a release payload.' }
    $directory = $fullDirectory.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    # Offline, RecallOnOpen and RecallOnDataAccess can require a provider;
    # reparse points can redirect outside the exact payload. Inspect each
    # ancestor before walking and admit no such file or directory.
    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor 0x00440000
    $ancestors = [Collections.Generic.Stack[string]]::new()
    for ($at = [IO.DirectoryInfo]::new($directory); $null -ne $at; $at = $at.Parent) {
        $ancestors.Push($at.FullName)
    }
    while ($ancestors.Count -gt 0) {
        $item = Get-Item -LiteralPath ($ancestors.Pop()) -Force -ErrorAction Stop
        if (-not $item.PSIsContainer -or ($item.Attributes -band $unavailable)) {
            throw 'Payload path contains a linked, unavailable or non-directory ancestor.'
        }
    }

    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($directory)
    $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $files = [Collections.Generic.List[IO.FileInfo]]::new()
    while ($pending.Count -gt 0) {
        # Do not recurse through the provider: reject individual entries
        # before traversing a directory, and include all hidden payload.
        foreach ($item in Get-ChildItem -LiteralPath ($pending.Pop()) -Force -ErrorAction Stop) {
            if ($item.Attributes -band $unavailable) { throw 'Payload contains a linked or unavailable entry.' }
            $relative = $item.FullName.Substring($directory.Length + 1).Replace('\', '/')
            if (-not $paths.Add($relative)) { throw 'Payload contains Windows-equivalent paths.' }
            if ($paths.Count -gt 20000) { throw 'Payload exceeds the verification inventory limit.' }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
            elseif ($item -is [IO.FileInfo]) { $files.Add($item) }
            else { throw 'Payload contains a non-file entry.' }
        }
    }

    $result = @{}
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($directory.Length + 1).Replace('\', '/')
        $current = Get-Item -LiteralPath $file.FullName -Force -ErrorAction Stop
        if ($current -isnot [IO.FileInfo] -or ($current.Attributes -band $unavailable)) {
            throw 'Payload entry is no longer a locally available regular file.'
        }
        $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            $length = $stream.Length
            $digest = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($stream.Position -ne $length -or $stream.Length -ne $length) {
                throw "Payload file length changed while it was read: $relative"
            }
            $result[$relative] = @{ sizeBytes = $length; sha256 = $digest }
        }
        finally { $stream.Dispose() }
    }
    return $result
}

function Assert-TreeMatchesProvenance([hashtable]$actual, [string]$what) {
    $problems = @()
    foreach ($key in $expectedPayload.Keys) {
        if (-not $actual.ContainsKey($key)) { $problems += "missing $key" }
        elseif ($actual[$key].sizeBytes -ne $expectedPayload[$key].sizeBytes) { $problems += "size mismatch $key" }
        elseif ($actual[$key].sha256 -cne $expectedPayload[$key].sha256) { $problems += "hash mismatch $key" }
    }
    foreach ($key in $actual.Keys) {
        if (-not $expectedPayload.ContainsKey($key)) { $problems += "unexpected $key" }
    }
    if ($problems.Count -gt 0) {
        $shown = ($problems | Select-Object -First 5) -join '; '
        throw "$what differs from the provenance payload ($($problems.Count) problem(s)): $shown"
    }
}

# The optional MSI features (controller drivers, Sunshine) carry vendor payloads that build-msi.ps1 stages from
# packaging/redist-installers.lock.json AFTER the publish tree is hashed, so they are not in payloadFiles. Instead of
# skipping them, every Redist/ file must match an independent reference: vendor binaries the lock's pinned SHA-256,
# licence/source-offer texts, the lock and the installer helper the committed files in this repository.
function Split-AndAssertRedistPayload([hashtable]$actual) {
    $redistKeys = @($actual.Keys | Where-Object { $_.StartsWith('Redist/', [StringComparison]::Ordinal) })
    if ($redistKeys.Count -eq 0) { return $actual }
    $lockPath = Join-Path $root 'packaging\redist-installers.lock.json'
    $lock = Get-Content -LiteralPath $lockPath -Raw | ConvertFrom-Json
    $expected = @{
        'Redist/redist-installers.lock.json' = Get-CanonicalHash $lockPath
        'Redist/Invoke-PaRuXRedist.ps1'      = Get-CanonicalHash (Join-Path $root 'scripts\redist\Invoke-PaRuXRedist.ps1')
    }
    foreach ($c in @($lock.components)) {
        $folder = [string]$c.payloadFolder
        $expected["Redist/$folder/$([string]$c.asset.name)"] = ([string]$c.asset.sha256).ToLowerInvariant()
        $texts = @()
        foreach ($section in @('license', 'sourceOffer')) {
            $node = if ($c.PSObject.Properties.Name -contains $section) { $c.$section } else { $null }
            if ($null -ne $node -and $node.PSObject.Properties.Name -contains 'textFile') { $texts += [string]$node.textFile }
        }
        foreach ($text in $texts) {
            if ([string]::IsNullOrWhiteSpace($text)) { continue }
            $expected["Redist/$folder/$([IO.Path]::GetFileName($text))"] = Get-CanonicalHash (Join-Path $root $text)
        }
    }
    $problems = @()
    foreach ($key in $expected.Keys) {
        if (-not $actual.ContainsKey($key)) { $problems += "missing $key" }
        elseif ($actual[$key].sha256 -cne $expected[$key]) { $problems += "hash mismatch $key" }
    }
    foreach ($key in $redistKeys) { if (-not $expected.ContainsKey($key)) { $problems += "unexpected $key" } }
    if ($problems.Count -gt 0) {
        throw "MSI optional Redist payload differs from packaging/redist-installers.lock.json ($($problems.Count) problem(s)): $(($problems | Select-Object -First 5) -join '; ')"
    }
    Write-Host "[release verify] MSI optional Redist payload ($($expected.Count) files) matches the redist lock and repository: PASS"
    $rest = @{}
    foreach ($key in $actual.Keys) { if (-not $key.StartsWith('Redist/', [StringComparison]::Ordinal)) { $rest[$key] = $actual[$key] } }
    return $rest
}

function Test-EmbeddedCommit([string]$payloadRoot) {
    $report = @()
    foreach ($relative in $primaryBinaries) {
        $binary = Join-Path $payloadRoot ($relative.Replace('/', '\'))
        $productVersion = [string][Diagnostics.FileVersionInfo]::GetVersionInfo($binary).ProductVersion
        # >= 12 hex characters: a 7-9 character prefix is too short to identify a commit.
        $match = [regex]::Match($productVersion, '^(?<v>\d+\.\d+\.\d+)\+(?<c>[0-9a-fA-F]{12,40})$')
        if (-not $match.Success) { throw "$relative does not embed a source commit (>= 12 hex characters) in its product version ('$productVersion')." }
        if ([string]$match.Groups['v'].Value -cne $Version) { throw "$relative embeds version $($match.Groups['v'].Value), expected $Version." }
        $embedded = $match.Groups['c'].Value.ToLowerInvariant()
        if (-not $SourceCommit.StartsWith($embedded, [StringComparison]::Ordinal)) {
            throw "$relative embeds source commit $embedded, expected $SourceCommit."
        }
        $report += [ordered]@{ file = $relative; productVersion = $productVersion }
    }
    return $report
}

function Assert-BundledCuda13Payload([string]$payloadRoot) {
    $serverRoot = Join-Path $payloadRoot "PaRuX.Server"
    $baselineRoot = Join-Path $serverRoot "runtime-baseline"
    $lockPath = Join-Path $baselineRoot "baseline-lock.json"
    $stagingManifestPath = Join-Path $baselineRoot "staging-manifest.json"
    if (-not (Test-Path -LiteralPath $lockPath -PathType Leaf)) {
        throw "MSI baseline runtime lock is missing."
    }
    if (-not (Test-Path -LiteralPath $stagingManifestPath -PathType Leaf)) {
        throw "MSI baseline runtime staging manifest is missing."
    }

    $lock = Get-Content -LiteralPath $lockPath -Raw | ConvertFrom-Json
    $artifacts = @($lock.artifacts)
    $cudaServer = @($artifacts | Where-Object { [string]$_.id -ceq "llama.cpp-cuda13" })
    $cudaRuntime = @($artifacts | Where-Object { [string]$_.id -ceq "cuda-runtime-13.5" })
    if ($cudaServer.Count -ne 1 -or $cudaRuntime.Count -ne 1) {
        throw "MSI runtime lock must contain exactly one CUDA 13.5 server and CUDA Runtime archive."
    }
    $cudaServer = $cudaServer[0]
    $cudaRuntime = $cudaRuntime[0]
    if ([string]$cudaServer.version -cne "b13035" -or [string]$cudaRuntime.version -cne "13.5") {
        throw "MSI baseline CUDA runtime version does not match the accepted 1.9.7 payload."
    }
    if ([string]$cudaServer.destination -cne [string]$cudaRuntime.destination) {
        throw "CUDA server and dependency archives must be co-staged into one runtime directory."
    }
    foreach ($artifact in @($cudaServer, $cudaRuntime)) {
        if ([string]$artifact.sha256 -notmatch '^[0-9a-fA-F]{64}$' -or [int64]$artifact.sizeBytes -le 0) {
            throw "CUDA runtime lock entry $($artifact.id) is missing its archive size or SHA-256 lock."
        }
    }
    if ([string]$cudaRuntime.license -cne "NVIDIA CUDA Toolkit EULA" -or
        [string]$cudaRuntime.licenseUrl -cne "https://docs.nvidia.com/cuda/eula/index.html") {
        throw "CUDA runtime lock does not identify NVIDIA's CUDA Toolkit EULA."
    }

    $expectedDlls = @("cudart64_13.dll", "cublas64_13.dll", "cublasLt64_13.dll")
    $requiredDlls = @($cudaRuntime.requiredFiles | ForEach-Object { [string]$_ } | Sort-Object -Unique)
    $redistributableDlls = @($cudaRuntime.redistributableFiles | ForEach-Object { [string]$_ } | Sort-Object -Unique)
    if (($requiredDlls -join "|") -cne (($expectedDlls | Sort-Object -Unique) -join "|") -or
        ($redistributableDlls -join "|") -cne (($expectedDlls | Sort-Object -Unique) -join "|")) {
        throw "CUDA runtime files differ from the explicitly reviewed EULA Attachment A list."
    }
    if (-not (@($cudaServer.requiredFiles | ForEach-Object { [string]$_ }) -contains "llama-server.exe")) {
        throw "CUDA server lock does not require llama-server.exe."
    }

    $destination = [string]$cudaServer.destination
    $serverPrefix = "PaRuX.Server/"
    if (-not $destination.StartsWith($serverPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "CUDA runtime destination is outside the MSI PaRuX.Server payload."
    }
    $runtimeRelative = $destination.Substring($serverPrefix.Length).Replace('/', '\')
    $cudaRoot = [IO.Path]::GetFullPath((Join-Path $serverRoot $runtimeRelative))
    $serverPathPrefix = [IO.Path]::GetFullPath($serverRoot).TrimEnd('\') + '\'
    if (-not $cudaRoot.StartsWith($serverPathPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "CUDA runtime destination escaped the MSI PaRuX.Server payload."
    }
    foreach ($file in @("llama-server.exe") + $expectedDlls) {
        if (-not (Test-Path -LiteralPath (Join-Path $cudaRoot $file) -PathType Leaf)) {
            throw "MSI CUDA 13.5 baseline is missing required file $file."
        }
    }

    $manifest = Get-Content -LiteralPath $stagingManifestPath -Raw | ConvertFrom-Json
    if ([int]$manifest.schemaVersion -ne 1) { throw "Unsupported MSI runtime staging-manifest schema." }
    $manifestPaths = @($manifest.files | ForEach-Object { [string]$_.path })
    foreach ($file in @("llama-server.exe") + $expectedDlls) {
        $manifestPath = ($destination.Substring($serverPrefix.Length).Replace('\', '/') + "/" + $file)
        if (-not ($manifestPaths | Where-Object { $_ -ieq $manifestPath })) {
            throw "MSI runtime staging manifest does not hash the required CUDA payload file $file."
        }
    }

    $noticePath = Join-Path $payloadRoot "NVIDIA_CUDA_NOTICE.txt"
    if (-not (Test-Path -LiteralPath $noticePath -PathType Leaf)) { throw "NVIDIA CUDA redistribution notice is missing from the MSI." }
    $notice = Get-Content -LiteralPath $noticePath -Raw
    foreach ($token in @("Attachment A", "https://docs.nvidia.com/cuda/eula/index.html") + $expectedDlls) {
        if (-not $notice.Contains($token)) { throw "NVIDIA CUDA notice is missing required text: $token" }
    }
}

$msiexec = Get-Command msiexec -ErrorAction SilentlyContinue
if (-not $msiexec) { throw "msiexec is required to extract the MSI payload for verification (administrative image; nothing is installed)." }
$extractRoot = Join-Path ([IO.Path]::GetTempPath()) ("parux-msi-payload-" + [Guid]::NewGuid().ToString('N'))
$embeddedCommitReport = @()
try {
    New-Item -ItemType Directory -Path $extractRoot -Force | Out-Null
    Assert-WindowsReleaseAssetObservation $msi '.msi' $windowsMsi
    Assert-WindowsReleaseAssetObservation $envelope '.json' $windowsEnvelope
    $process = Start-Process -FilePath $msiexec.Source -ArgumentList @('/a', "`"$msi`"", '/qn', "TARGETDIR=`"$extractRoot`"") -Wait -PassThru -NoNewWindow
    if ($process.ExitCode -ne 0) { throw "msiexec administrative extraction of the MSI failed with exit code $($process.ExitCode)." }
    $primaryHits = @(Get-ChildItem -LiteralPath $extractRoot -Recurse -File -Filter "PaRuX.exe" | Where-Object { $_.Name -ceq "PaRuX.exe" })
    if ($primaryHits.Count -ne 1) { throw "Expected exactly one PaRuX.exe in the extracted MSI payload, found $($primaryHits.Count)." }
    $payloadRoot = $primaryHits[0].DirectoryName
    Assert-TreeMatchesProvenance (Split-AndAssertRedistPayload (Get-TreeHashes $payloadRoot)) "MSI payload"
    Write-Host "[release verify] MSI payload ($($expectedPayload.Count) files) equals provenance: PASS"
    Assert-BundledCuda13Payload $payloadRoot
    Write-Host "[release verify] NVIDIA CUDA 13.5 baseline assets and notice: PASS"
    $embeddedCommitReport = Test-EmbeddedCommit $payloadRoot
    Write-Host "[release verify] embedded source commit in $($primaryBinaries.Count) primary binaries of the MSI: PASS"
}
finally {
    if ((Test-Path -LiteralPath $extractRoot) -and $extractRoot.StartsWith([IO.Path]::GetTempPath(), [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $extractRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
if (-not [string]::IsNullOrWhiteSpace($PublishDirectory)) {
    if (-not (Test-Path -LiteralPath $PublishDirectory -PathType Container)) { throw "Publish directory not found: $PublishDirectory" }
    Assert-TreeMatchesProvenance (Get-TreeHashes $PublishDirectory) "Publish directory"
    Write-Host "[release verify] publish directory equals provenance payload: PASS"
}

# ---- SBOM -----------------------------------------------------------------------------------------
$sbomAsset = $null
$sbomObservation = $null
if ([string]::IsNullOrWhiteSpace($SbomPath) -and -not $installerDirectoryOverridden) {
    $defaultSbom = Join-Path $root "artifacts\sbom\SBOM.windows.cyclonedx.json"
    if (Test-Path -LiteralPath $defaultSbom -PathType Leaf) { $SbomPath = $defaultSbom }
}
if (-not [string]::IsNullOrWhiteSpace($SbomPath)) {
    $SbomPath = [IO.Path]::GetFullPath($SbomPath)
    $sbomObservation = Read-WindowsReleaseSbom $SbomPath
    $sbomAsset = [ordered]@{ fileName = [IO.Path]::GetFileName($SbomPath); sizeBytes = $sbomObservation.SizeBytes; sha256 = $sbomObservation.Sha256 }
    $manifestAssets += $sbomAsset
    Write-Host "[release verify] SBOM bound: $($sbomAsset.fileName) $($sbomAsset.sha256)"
}

# ---- split (multi-part) assets ------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($SplitAssetDirectory)) { $SplitAssetDirectory = $InstallerDirectory }
$SplitAssetDirectory = [IO.Path]::GetFullPath($SplitAssetDirectory)
$githubAssetLimit = 2147483648
if (-not (Test-Path -LiteralPath $SplitAssetDirectory -PathType Container)) {
    throw "Split asset directory does not exist or is not readable."
}
$splitDirectory = Get-Item -LiteralPath $SplitAssetDirectory -Force -ErrorAction Stop
if ($splitDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "Split asset directory must not be a linked directory."
}
# Discover both halves of the declaration before checking hashes. Enumerating
# lists alone silently accepts a folder containing only orphan numbered parts.
$splitEntries = @(Get-ChildItem -LiteralPath $SplitAssetDirectory -Force -ErrorAction Stop)
$checksumLists = @($splitEntries | Where-Object { $_.Name -like "*.parts.sha256.txt" })
$numberedParts = @($splitEntries | Where-Object { $_.Name -match '^.+\.part[0-9]+$' })
$checksumNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$checksumFiles = [Collections.Generic.Dictionary[string, IO.FileInfo]]::new([StringComparer]::Ordinal)
foreach ($list in $checksumLists) {
    if ($list -isnot [IO.FileInfo] -or ($list.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $list.Length -le 0 -or $list.Length -gt 512KB -or -not $list.Name.EndsWith('.parts.sha256.txt', [StringComparison]::Ordinal)) {
        throw "$($list.Name): invalid or oversized split-asset checksum list."
    }
    [void]$checksumNames.Add($list.Name)
    $checksumFiles.Add($list.Name, $list)
}
foreach ($part in $numberedParts) {
    if ($part -isnot [IO.FileInfo] -or ($part.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "$($part.Name): split asset part must be a regular file."
    }
    $base = $part.Name -replace '\.part[0-9]+$', ''
    if (-not $checksumNames.Contains("$base.parts.sha256.txt")) {
        throw "$($part.Name): no matching checksum list."
    }
}
# Directory enumeration is not a manifest ordering contract. Keep each
# verified list's exact numbered-part order, with stable ordinal list order.
[string[]]$orderedChecksumNames = @($checksumNames)
[Array]::Sort($orderedChecksumNames, [StringComparer]::Ordinal)
foreach ($checksumName in $orderedChecksumNames) {
    $list = $checksumFiles[$checksumName]
    $joinedName = $list.Name.Substring(0, $list.Name.Length - ".parts.sha256.txt".Length)
    $entries = [ordered]@{}
    foreach ($line in [IO.File]::ReadAllLines($list.FullName)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -notmatch '^(?<h>[0-9a-fA-F]{64})  (?<f>[^\\/]+)$') { throw "$($list.Name): malformed line '$line'." }
        if ($entries.Contains($Matches['f'])) { throw "$($list.Name): $($Matches['f']) listed twice." }
        $entries[$Matches['f']] = $Matches['h'].ToLowerInvariant()
    }
    if (-not $entries.Contains($joinedName)) { throw "$($list.Name): no SHA-256 for the joined file $joinedName." }
    $partNames = @($entries.Keys | Where-Object { $_ -cne $joinedName })
    if ($partNames.Count -lt 2) { throw "$($list.Name): fewer than two parts listed." }
    for ($i = 0; $i -lt $partNames.Count; $i++) {
        $wantName = "{0}.part{1:D3}" -f $joinedName, ($i + 1)
        if ($partNames[$i] -cne $wantName) { throw "$($list.Name): part #$($i + 1) must be $wantName, found $($partNames[$i])." }
    }
    $unlisted = @($numberedParts | Where-Object {
        $_.Name.StartsWith($joinedName + '.part', [StringComparison]::OrdinalIgnoreCase) -and
            $_.Name.Substring($joinedName.Length) -match '^\.part[0-9]+$' -and $partNames -cnotcontains $_.Name
    })
    if ($unlisted.Count -gt 0) { throw "$($list.Name): unlisted part file $($unlisted[0].Name)." }
    $concat = [Security.Cryptography.SHA256]::Create()
    $buffer = New-Object byte[] (8MB)
    foreach ($part in $partNames) {
        $partPath = Join-Path $SplitAssetDirectory $part
        if (-not (Test-Path -LiteralPath $partPath -PathType Leaf)) { throw "Split asset part is missing: $part" }
        $partSize = (Get-Item -LiteralPath $partPath).Length
        if ($partSize -ge $githubAssetLimit -or $partSize -le 0) { throw "$part is $partSize bytes; each part must be 1..2 GiB-1 so GitHub accepts it." }
        $partHash = [Security.Cryptography.SHA256]::Create()
        $in = [IO.File]::OpenRead($partPath)
        try {
            while (($read = $in.Read($buffer, 0, $buffer.Length)) -gt 0) {
                [void]$partHash.TransformBlock($buffer, 0, $read, $null, 0)
                [void]$concat.TransformBlock($buffer, 0, $read, $null, 0)
            }
        } finally { $in.Dispose() }
        [void]$partHash.TransformFinalBlock([byte[]]::new(0), 0, 0)
        $actualPart = [BitConverter]::ToString($partHash.Hash).Replace('-', '').ToLowerInvariant()
        if ($actualPart -cne $entries[$part]) { throw "Split asset part $part SHA-256 mismatch." }
        $manifestAssets += [ordered]@{ fileName = $part; sizeBytes = $partSize; sha256 = $actualPart }
    }
    [void]$concat.TransformFinalBlock([byte[]]::new(0), 0, 0)
    $joinedHash = [BitConverter]::ToString($concat.Hash).Replace('-', '').ToLowerInvariant()
    if ($joinedHash -cne $entries[$joinedName]) { throw "Concatenated parts of $joinedName do not hash to the listed joined SHA-256." }
    $joinedPath = Join-Path $SplitAssetDirectory $joinedName
    if (Test-Path -LiteralPath $joinedPath -PathType Leaf) {
        if ((Get-CanonicalHash $joinedPath) -cne $joinedHash) { throw "$joinedName on disk differs from the concatenation of its parts." }
        $manifestAssets += [ordered]@{ fileName = $joinedName; sizeBytes = (Get-Item -LiteralPath $joinedPath).Length; sha256 = $joinedHash }
        if ($joinedName -like '*.zip') {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($joinedPath)
            try { if ($zip.Entries.Count -eq 0) { throw "$joinedName has an empty ZIP central directory." } } finally { $zip.Dispose() }
        }
    } else {
        Write-Host "[release verify] $joinedName itself is not present; parts verified against the list only."
    }
    $manifestAssets += [ordered]@{ fileName = $list.Name; sizeBytes = $list.Length; sha256 = (Get-CanonicalHash $list.FullName) }
    Write-Host "[release verify] split asset $joinedName ($($partNames.Count) parts, joined SHA-256 $joinedHash): PASS"
}

function Assert-AndroidReleasePackageBadging([string]$Badging, [int]$ToolExitCode,
    [string]$ExpectedVersion, [int]$ExpectedVersionCode) {
    if ($ToolExitCode -ne 0) { throw 'aapt2 could not read the Android release package manifest.' }
    $packages = @($Badging -split '\r?\n' | Where-Object { $_ -match '^\s*package\s*:' })
    if ($packages.Count -ne 1) { throw 'aapt2 must report exactly one APK package declaration.' }

    $identityFields = "\Apackage:[ \t]+name='(?<id>[^']+)'[ \t]+versionCode='(?<code>[1-9][0-9]{0,9})'[ \t]+versionName='(?<version>[^']*)'"
    $optionalFields = "(?:[ \t]+(?<suffixKey>[A-Za-z][A-Za-z0-9._-]*)='[^']*')*[ \t]*\z"
    $package = [regex]::Match($packages[0], $identityFields + $optionalFields)
    if (-not $package.Success) { throw 'Could not read the exact APK package declaration.' }
    foreach ($suffixKey in $package.Groups['suffixKey'].Captures) {
        if (@('name', 'versionCode', 'versionName') -icontains $suffixKey.Value) {
            throw 'APK package declaration repeats a package identity field.'
        }
    }
    # This is the stable release applicationId, not the debug applicationIdSuffix variant.
    if ($package.Groups['id'].Value -cne 'com.parux.android') { throw 'APK package name does not equal the PaRuX release application ID.' }
    if ($package.Groups['version'].Value -cne $ExpectedVersion) { throw 'APK versionName does not equal the requested release version.' }
    $actualVersionCode = 0
    if (-not [int]::TryParse($package.Groups['code'].Value, [Globalization.NumberStyles]::None,
            [Globalization.CultureInfo]::InvariantCulture, [ref]$actualVersionCode) -or
        $actualVersionCode -ne $ExpectedVersionCode) { throw 'APK versionCode does not match Gradle versionCode.' }
}

function Find-ApkSigner {
    $command = Get-Command apksigner.bat -ErrorAction SilentlyContinue
    if (-not $command) { $command = Get-Command apksigner -ErrorAction SilentlyContinue }
    if ($command) { return $command.Source }
    $roots = @($env:ANDROID_SDK_ROOT, $env:ANDROID_HOME)
    if ($env:LOCALAPPDATA) { $roots += (Join-Path $env:LOCALAPPDATA "Android\Sdk") }
    foreach ($sdkRoot in @($roots | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)) {
        $buildTools = Join-Path $sdkRoot "build-tools"
        if (-not (Test-Path $buildTools -PathType Container)) { continue }
        $candidate = Get-ChildItem $buildTools -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            ForEach-Object {
                $bat = Join-Path $_.FullName "apksigner.bat"
                $plain = Join-Path $_.FullName "apksigner"
                if (Test-Path $bat -PathType Leaf) { $bat }
                elseif (Test-Path $plain -PathType Leaf) { $plain }
            } | Select-Object -First 1
        if ($candidate) { return $candidate }
    }
    return $null
}

if ($RequireAndroid) {
    if ([string]::IsNullOrWhiteSpace($AndroidDirectory)) {
        $AndroidDirectory = Join-Path $root "src\PaRuX.Android\app\build\outputs\apk\release"
    }
    $AndroidDirectory = [IO.Path]::GetFullPath($AndroidDirectory)
    $apk = Join-Path $AndroidDirectory "PaRuX-$Version-android.apk"
    $androidProvenancePath = Join-Path $AndroidDirectory "PaRuX-$Version-android-provenance.json"
    foreach ($required in @($apk, $androidProvenancePath)) {
        if (-not (Test-Path $required -PathType Leaf)) { throw "Required Android release artifact is missing: $required" }
    }

    $apkSigner = Find-ApkSigner
    if (-not $apkSigner) { throw "apksigner is required to independently verify the Android release artifact." }
    Write-Host "[release verify] authenticating Android APK signature"
    & $apkSigner verify --verbose --print-certs $apk
    if ($LASTEXITCODE -ne 0) { throw "apksigner rejected $apk" }

    $android = Get-Content -LiteralPath $androidProvenancePath -Raw | ConvertFrom-Json
    if ([int]$android.schemaVersion -ne 1) { throw "Unsupported Android provenance schema." }
    if ([string]$android.repository -cne "Ruba94-cyber/PaRuX-AI-Gaming-OS") { throw "Android provenance repository mismatch." }
    if ([string]$android.version -cne $Version) { throw "Android provenance version mismatch." }
    if ([string]$android.sourceCommit -cne $SourceCommit) { throw "Android provenance source commit mismatch." }
    if ([string]$android.signingVerification -cne "apksigner-verified") { throw "Android provenance does not record apksigner verification." }
    $apkEntries = @($android.artifacts | Where-Object { [string]$_.fileName -ceq [IO.Path]::GetFileName($apk) })
    if ($apkEntries.Count -ne 1) { throw "Android provenance must contain exactly one APK entry." }
    if ([long]$apkEntries[0].sizeBytes -ne (Get-Item -LiteralPath $apk).Length) { throw "Android provenance APK size mismatch." }
    if ([string]$apkEntries[0].sha256 -cne (Get-CanonicalHash $apk)) { throw "Android provenance APK SHA-256 mismatch." }
    # versionName/versionCode: the Gradle source, the APK's own manifest and -Version must agree, and
    # the code must be strictly newer than the previous release so Android accepts it as an upgrade.
    if ([string]::IsNullOrWhiteSpace($AndroidGradleFile)) { $AndroidGradleFile = Join-Path $root "src\PaRuX.Android\app\build.gradle.kts" }
    function Read-GradleVersion([string]$text) {
        $n = [regex]::Match($text, 'versionName\s*=\s*"(?<v>[^"]+)"')
        $c = [regex]::Match($text, 'versionCode\s*=\s*(?<v>\d+)')
        if (-not $n.Success -or -not $c.Success) { return $null }
        return @{ Name = $n.Groups['v'].Value; Code = [int]$c.Groups['v'].Value }
    }
    if (-not (Test-Path -LiteralPath $AndroidGradleFile -PathType Leaf)) { throw "Android Gradle file not found: $AndroidGradleFile" }
    $gradle = Read-GradleVersion (Get-Content -LiteralPath $AndroidGradleFile -Raw)
    if ($null -eq $gradle) { throw "Could not read versionName/versionCode from $AndroidGradleFile." }
    if ($gradle.Name -cne $Version) { throw "Android versionName '$($gradle.Name)' does not equal release version $Version." }

    $aapt2 = Get-Command aapt2 -CommandType Application -ErrorAction SilentlyContinue
    $aapt2Path = if ($aapt2) { $aapt2.Source } else { $null }
    if (-not $aapt2Path) {
        foreach ($sdkRoot in @($env:ANDROID_SDK_ROOT, $env:ANDROID_HOME, $(if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA "Android\Sdk" }))) {
            if ([string]::IsNullOrWhiteSpace($sdkRoot) -or -not (Test-Path (Join-Path $sdkRoot "build-tools"))) { continue }
            $hit = Get-ChildItem (Join-Path $sdkRoot "build-tools") -Directory | Sort-Object Name -Descending |
                ForEach-Object { Join-Path $_.FullName "aapt2.exe" } | Where-Object { Test-Path $_ } | Select-Object -First 1
            if ($hit) { $aapt2Path = $hit; break }
        }
    }
    if (-not $aapt2Path) { throw "aapt2 is required to read versionName/versionCode from the APK itself." }
    $badging = @(& $aapt2Path dump badging $apk 2>&1) -join "`n"
    $aapt2ExitCode = $LASTEXITCODE
    Assert-AndroidReleasePackageBadging $badging $aapt2ExitCode $Version $gradle.Code

    $previousCode = $PreviousAndroidVersionCode
    $previousSource = "parameter"
    if ($previousCode -lt 0 -and -not [string]::IsNullOrWhiteSpace($PreviousManifest)) {
        if (-not (Test-Path -LiteralPath $PreviousManifest -PathType Leaf)) { throw "Previous manifest not found: $PreviousManifest" }
        $prev = Get-Content -LiteralPath $PreviousManifest -Raw | ConvertFrom-Json
        if ($prev.PSObject.Properties.Name -contains 'android' -and $null -ne $prev.android) { $previousCode = [int]$prev.android.versionCode; $previousSource = "previous manifest" }
    }
    if ($previousCode -lt 0) {
        $fullGradle = [IO.Path]::GetFullPath($AndroidGradleFile)
        $fullRoot = [IO.Path]::GetFullPath($root).TrimEnd('\') + '\'
        if ($fullGradle.StartsWith($fullRoot, [StringComparison]::OrdinalIgnoreCase)) {
            $relativeGradle = $fullGradle.Substring($fullRoot.Length).Replace('\', '/')
            $commits = @(& git -C $root log --format=%H -n 400 -- $relativeGradle 2>$null)
            if ($LASTEXITCODE -eq 0) {
                foreach ($commit in $commits) {
                    $old = @(& git -C $root show "${commit}:$relativeGradle" 2>$null) -join "`n"
                    if ($LASTEXITCODE -ne 0) { continue }
                    $oldVersion = Read-GradleVersion $old
                    if ($null -ne $oldVersion -and $oldVersion.Name -cne $Version) { $previousCode = $oldVersion.Code; $previousSource = "git history ($($oldVersion.Name) @ $($commit.Substring(0, 12)))"; break }
                }
            }
        }
    }
    if ($previousCode -lt 0) { throw "Could not determine the previous Android versionCode; pass -PreviousAndroidVersionCode or -PreviousManifest." }
    if ($gradle.Code -le $previousCode) { throw "Android versionCode $($gradle.Code) must be greater than the previous release's $previousCode ($previousSource)." }
    $androidVersionReport = [ordered]@{ versionName = $gradle.Name; versionCode = $gradle.Code; previousVersionCode = $previousCode; previousSource = $previousSource }
    Write-Host "[release verify] Android versionName=$($gradle.Name) versionCode=$($gradle.Code) > previous $previousCode ($previousSource): PASS"

    $manifestAssets += [ordered]@{ fileName = [IO.Path]::GetFileName($apk); sizeBytes = (Get-Item -LiteralPath $apk).Length; sha256 = (Get-CanonicalHash $apk) }
    Write-Host "[release verify] Android provenance + signing: PASS"
} else {
    Write-Host "[release verify] Android artifact not required by this invocation; signed Android publication remains a separate explicit gate."
}

# All sources share one output namespace even when they were verified in
# separate directories. Do not bless an ambiguous handoff without a manifest either.
Assert-UniqueReleaseAssetNames $manifestAssets

# Re-observe the two exact signed byte inputs even when no manifest was
# requested. This is a second observation, not an atomic path/loader binding.
Assert-WindowsSignedReleaseByteJoin $signedWindowsReceipt (Read-WindowsReleaseAssetBytes $msi '.msi') `
    (Read-WindowsReleaseAssetBytes $envelope '.json' $maximumSignedWindowsEnvelopeBytes)

# Check the optional artifact again before success even without ManifestOutput.
if ($null -ne $sbomObservation) {
    Assert-WindowsReleaseSbomUnchanged $SbomPath $sbomObservation
}

if (-not [string]::IsNullOrWhiteSpace($ManifestOutput)) {
    $treeLines = ($expectedPayload.Keys | Sort-Object { $_ } -CaseSensitive | ForEach-Object { "$_`:$($expectedPayload[$_].sha256)" }) -join "`n"
    $payloadTreeHash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($treeLines))).Replace('-', '').ToLowerInvariant()
    $manifest = [ordered]@{
        schemaVersion = 1
        version = $Version
        sourceCommit = $SourceCommit
        tagVerified = [bool]$RequireTag
        androidIncluded = [bool]$RequireAndroid
        buildMode = [string]$provenance.buildMode
        sourceTreeClean = [bool]$provenance.sourceTreeClean
        payloadFileCount = $expectedPayload.Count
        payloadTreeSha256 = $payloadTreeHash
        android = $androidVersionReport
        embeddedCommitBinaries = $embeddedCommitReport
        assets = $manifestAssets
    }
    if ($ConfirmExistingManifest) {
        Confirm-ExistingReleaseCandidateManifest -Destination $ManifestOutput -Manifest $manifest
        Write-Host '[release verify] existing candidate manifest matches the newly verified bytes; nothing was written.'
    } else {
        $manifestPath = Write-ReleaseCandidateManifest -Destination $ManifestOutput -Manifest $manifest
        Write-Host "[release verify] candidate manifest written: $manifestPath"
    }
}

Write-Host "[release verify] PASS - release assets are internally consistent for $Version @ $SourceCommit"
