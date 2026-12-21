[CmdletBinding()]
param([string]$Source = (Join-Path $PSScriptRoot "../../scripts/verify-release-assets.ps1"))

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script = [IO.Path]::GetFullPath($Source)
. (Join-Path ([IO.Path]::GetDirectoryName($script)) 'pre-signing-receipt.ps1')
$tokens = $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Release verifier did not parse.' }
$writer = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Write-ReleaseCandidateManifest'
}, $true)
if (-not $writer) { throw 'Expected a separate, testable no-replace writer.' }
$readbackHelpers = @('ConvertTo-ReleaseCandidateManifestBytes', 'Read-HeldReleaseCandidateManifest', 'Confirm-ExistingReleaseCandidateManifest')
foreach ($definition in $ast.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -cin $readbackHelpers
}) { . ([scriptblock]::Create($definition.Extent.Text)) }
. ([scriptblock]::Create($writer.Extent.Text))

$writeCall = $ast.Extent.Text.LastIndexOf('Write-ReleaseCandidateManifest -Destination $ManifestOutput', [StringComparison]::Ordinal)
$releasePass = $ast.Extent.Text.LastIndexOf('[release verify] PASS - release assets', [StringComparison]::Ordinal)
if ($writeCall -lt 0 -or $writeCall -ge $releasePass) { throw 'Release success must follow the requested manifest write.' }
if (-not $writer.Extent.Text.Contains('[IO.FileMode]::CreateNew') -or
    -not $writer.Extent.Text.Contains('[IO.File]::Move($temporary, $manifestPath, $false)')) {
    throw 'Manifest output must exclusively create its stage and use a no-replace final move.'
}

$assetNameGuard = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Assert-UniqueReleaseAssetNames'
}, $true)
# A verifier without a guard allows both independently valid assets below.
$assetNameGuardCall = if ($null -ne $assetNameGuard) {
    [scriptblock]::Create($assetNameGuard.Extent.Text + "`n" + 'Assert-UniqueReleaseAssetNames $args[0]')
} else { {} }
$msi = [ordered]@{ fileName = 'PaRuX-9.1.2-win-x64.msi'; sizeBytes = 4; sha256 = 'a' * 64 }
$sbom = [ordered]@{ fileName = 'SBOM.windows.cyclonedx.json'; sizeBytes = 8; sha256 = 'b' * 64 }
& $assetNameGuardCall @($msi, $sbom)
foreach ($conflictingName in @($msi.fileName, $msi.fileName.ToUpperInvariant())) {
    $sbom.fileName = $conflictingName
    $rejected = $false
    try { & $assetNameGuardCall @($msi, $sbom) }
    catch {
        if ($_.Exception.Message -cne 'Verified release inputs reuse a Windows asset filename; choose distinct names.') { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw 'A conflicting asset name escaped the candidate release gate.' }
}
$checkAssetNames = $ast.Extent.Text.LastIndexOf('Assert-UniqueReleaseAssetNames $manifestAssets', [StringComparison]::Ordinal)
if ($checkAssetNames -lt 0 -or $checkAssetNames -ge $writeCall -or $checkAssetNames -ge $releasePass) {
    throw 'The combined namespace check must precede manifest publication and release PASS.'
}

$fixture = [IO.Directory]::CreateTempSubdirectory('parux-manifest-publish-')
try {
    $manifest = [ordered]@{ schemaVersion = 1; version = '9.1.2'; assets = @(
        [ordered]@{ fileName = 'fixture.msi'; sizeBytes = 4; sha256 = 'a' * 64 }) }
    $output = Join-Path $fixture.FullName 'sub folder/manifest.json'
    if ((Write-ReleaseCandidateManifest $output $manifest) -cne [IO.Path]::GetFullPath($output)) {
        throw 'The verified manifest writer returned the wrong destination.'
    }
    $bytes = [IO.File]::ReadAllBytes($output)
    if ($bytes[0] -ne 0x7B -or ([Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json).version -cne '9.1.2') {
        throw 'The newly written manifest does not contain the exact JSON.'
    }

    $asset = Join-Path $fixture.FullName 'fixture.msi'
    [IO.File]::WriteAllBytes($asset, [byte[]](17, 7, 9, 3))
    $folder = $fixture.CreateSubdirectory('a-directory')
    foreach ($existing in @($output, $asset, $folder.FullName)) {
        $failure = $null
        try { Write-ReleaseCandidateManifest $existing @{ version = 'other' } | Out-Null } catch { $failure = $_ }
        if ($null -eq $failure -or $failure.Exception.Message -notlike '*destination already exists*') {
            throw 'An existing destination must be refused.'
        }
    }
    if ([Convert]::ToHexString([IO.File]::ReadAllBytes($output)) -cne [Convert]::ToHexString($bytes) -or
        [Convert]::ToHexString([IO.File]::ReadAllBytes($asset)) -cne '11070903') {
        throw 'A refused publication altered existing bytes.'
    }
    if (@(Get-ChildItem -LiteralPath $fixture.FullName -Recurse -Filter '.parux-manifest-*.tmp' -Force).Count) {
        throw 'The manifest writer left staging files.'
    }
    Write-Host 'PASS: unique asset names, fresh JSON manifest, existing artifact/manifest/directory refusal, no staging residue, no native verification.'
} finally { $fixture.Delete($true) }

# Test the new branch after all inherited create/no-replace controls, with
# the same fixtures executable against the exact predecessor.
$readCall = $ast.Extent.Text.LastIndexOf('Confirm-ExistingReleaseCandidateManifest -Destination $ManifestOutput', [StringComparison]::Ordinal)
$lastVerification = $ast.Extent.Text.LastIndexOf('Assert-WindowsSignedReleaseByteJoin $signedWindowsReceipt (Read-WindowsReleaseAssetBytes', [StringComparison]::Ordinal)
$fixture = [IO.Directory]::CreateTempSubdirectory('parux-private-fixture-manifest-confirm-')
$checks = 0
function Check-RefusedManifest([string]$path, $value) {
    $message = $null
    try { Confirm-ExistingReleaseCandidateManifest $path $value } catch { $message = $_.Exception.Message }
    if ($message -cne 'The selected existing candidate manifest could not be confirmed as the exact newly verified bytes. No file was written.') {
        throw 'An unavailable or nonidentical existing manifest failed without the expected refusal.'
    }
    $script:checks++
}
try {
    # Extract the actual final verify/create-or-confirm branch, with inert
    # already-verified fields only. This never invokes the signed verifier.
    $publication = $ast.Extent.Text
    $terminalStart = $publication.LastIndexOf('if (-not [string]::IsNullOrWhiteSpace($ManifestOutput))', [StringComparison]::Ordinal)
    if ($terminalStart -le $lastVerification -or $releasePass -le $terminalStart) { throw 'Final publication boundary not found.' }
    $terminalEnd = $publication.LastIndexOf('Write-Host "[release verify] PASS - release assets', [StringComparison]::Ordinal)
    $terminal = [ScriptBlock]::Create($publication.Substring($terminalStart, $terminalEnd - $terminalStart))
    $ManifestOutput = Join-Path $fixture.FullName 'terminal.json'
    $expectedPayload = @{'folder/test.exe' = @{ sha256 = 'a' * 64 }}
    $Version = '9.1.2'; $SourceCommit = 'b' * 40; $RequireTag = $false; $RequireAndroid = $false
    $provenance = [pscustomobject]@{ buildMode = 'explicit fixture'; sourceTreeClean = $true }
    $androidVersionReport = $null; $embeddedCommitReport = @()
    $manifestAssets = @([ordered]@{ fileName='fixture.msi'; sizeBytes=4; sha256='a' * 64 })
    $ConfirmExistingManifest = $false
    & $terminal
    $terminalBytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($ManifestOutput))
    $ConfirmExistingManifest = $true
    & $terminal
    if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($ManifestOutput)) -cne $terminalBytes) {
        throw 'Final verification did not preserve the exact receipt.'
    }
    $checks++
    $output = Join-Path $fixture.FullName 'candidate.json'
    $manifest = [ordered]@{
        schemaVersion = 1; version = '9.1.2'; sourceCommit = 'b' * 40; tagVerified = $false
        androidIncluded = $false; buildMode = 'explicit fixture'
        assets = @(
            [ordered]@{ fileName = 'fixture.msi'; sizeBytes = 4; sha256 = 'a' * 64 },
            [ordered]@{ fileName = 'fixture.parts.sha256.txt'; sizeBytes = 7; sha256 = 'c' * 64 }
        )
    }
    $null = Write-ReleaseCandidateManifest $output $manifest
    $before = [IO.File]::GetLastWriteTimeUtc($output)
    $exact = [Convert]::ToBase64String([IO.File]::ReadAllBytes($output))
    Confirm-ExistingReleaseCandidateManifest $output $manifest
    if ([IO.File]::GetLastWriteTimeUtc($output) -ne $before -or
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($output)) -cne $exact) { throw 'Readback rewrote the receipt.' }
    $checks++
    if ($readCall -le $lastVerification -or $readCall -ge $writeCall -or $releasePass -le $writeCall) {
        throw 'Explicit readback must follow verified inputs, separate from default create-only output.'
    }
    $source = $ast.Extent.Text
    if (-not $source.Contains('[switch]$ConfirmExistingManifest') -or
        -not $source.Contains('if ($ConfirmExistingManifest -and [string]::IsNullOrWhiteSpace($ManifestOutput))') -or
        -not $source.Contains('[Array]::Sort($orderedChecksumNames, [StringComparer]::Ordinal)')) {
        throw 'Explicit opt-in, required destination, and stable split enumeration must be part of the actual route.'
    }
    $checks++

    $orderingStart = $source.IndexOf('[string[]]$orderedChecksumNames = @($checksumNames)', [StringComparison]::Ordinal)
    $orderingEnd = $source.IndexOf('foreach ($checksumName in $orderedChecksumNames)', $orderingStart, [StringComparison]::Ordinal)
    $ordering = [ScriptBlock]::Create($source.Substring($orderingStart, $orderingEnd - $orderingStart))
    $checksumNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in @('z.parts.sha256.txt','a.parts.sha256.txt','B.parts.sha256.txt')) { [void]$checksumNames.Add($name) }
    . $ordering
    if (($orderedChecksumNames -join '/') -cne 'B.parts.sha256.txt/a.parts.sha256.txt/z.parts.sha256.txt') {
        throw 'Final manifest asset ordering must not depend on discovered split-list order.'
    }
    $checks++

    $manifest.sourceCommit = 'd' * 40
    Check-RefusedManifest $output $manifest
    $manifest.sourceCommit = 'b' * 40
    $missingParent = Join-Path $fixture.FullName 'never-created'
    Check-RefusedManifest (Join-Path $missingParent 'missing.json') $manifest
    if (Test-Path -LiteralPath $missingParent) { throw 'Readback created a parent folder.' }
    $checks++
    $orphan = Join-Path $fixture.FullName 'interrupted.json'
    [IO.File]::WriteAllText($orphan, '{')
    Check-RefusedManifest $orphan $manifest
    $large = Join-Path $fixture.FullName 'over-bound.json'
    [IO.File]::WriteAllBytes($large, [byte[]]::new(1MB + 1))
    Check-RefusedManifest $large ([ordered]@{ surplus = 'x' * (1MB + 1) })
    $folder = $fixture.CreateSubdirectory('folder.json')
    Check-RefusedManifest $folder.FullName $manifest

    # Link creation is unavailable without policy on some Windows machines.
    $linked = Join-Path $fixture.FullName 'retargeted.json'
    $hasLink = $false
    try { $null = New-Item -ItemType SymbolicLink -Path $linked -Target $output; $hasLink = $true } catch {}
    if ($hasLink) { Check-RefusedManifest $linked $manifest }

    # Exercise exact production helper through a deterministic changed path
    # observation between the held first read and second open. This metadata
    # fixture does not attempt to mutate an open no-share file.
    $original = ${function:Get-PaRuXResidentCandidateFile}
    $script:observedManifest = 0
    function Get-PaRuXResidentCandidateFile([string]$ArtifactPath, [string]$Extension) {
        $file = & $original -ArtifactPath $ArtifactPath -Extension $Extension
        if (++$script:observedManifest -eq 2) {
            return [pscustomobject]@{
                FullName=$file.FullName; Length=$file.Length; LastWriteTimeUtc=$file.LastWriteTimeUtc.AddSeconds(1)
                CreationTimeUtc=$file.CreationTimeUtc; Attributes=$file.Attributes
            }
        }
        return $file
    }
    Check-RefusedManifest $output $manifest
    Set-Item Function:\Get-PaRuXResidentCandidateFile $original
    Confirm-ExistingReleaseCandidateManifest $output $manifest
    if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($output)) -cne $exact -or
        [IO.File]::ReadAllText($orphan) -cne '{' -or
        (Get-ChildItem -LiteralPath $fixture.FullName -Recurse -Filter '.parux-manifest-*.tmp' -Force)) {
        throw 'Refusing divergent/existing readback changed artifact bytes or left stage output.'
    }
    $checks++
    Write-Host "PASS: $checks explicit existing candidate manifest controls. No signing/installer/provider ran."
} finally { $fixture.Delete($true) }
