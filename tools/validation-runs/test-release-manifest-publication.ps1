[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script = Join-Path $root 'scripts/verify-release-assets.ps1'
$tokens = $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Release verifier did not parse.' }
$writer = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Write-ReleaseCandidateManifest'
}, $true)
if (-not $writer) { throw 'Expected a separate, testable no-replace writer.' }
. ([scriptblock]::Create($writer.Extent.Text))

$writeCall = $ast.Extent.Text.LastIndexOf('Write-ReleaseCandidateManifest -Destination $ManifestOutput', [StringComparison]::Ordinal)
$releasePass = $ast.Extent.Text.LastIndexOf('[release verify] PASS - release assets', [StringComparison]::Ordinal)
if ($writeCall -lt 0 -or $writeCall -ge $releasePass) { throw 'Release success must follow the requested manifest write.' }
if (-not $writer.Extent.Text.Contains('[IO.FileMode]::CreateNew') -or
    -not $writer.Extent.Text.Contains('[IO.File]::Move($temporary, $manifestPath, $false)')) {
    throw 'Manifest output must exclusively create its stage and use a no-replace final move.'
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
    Write-Host 'PASS: fresh JSON manifest, existing artifact/manifest/directory refusal, no staging residue, no native verification.'
} finally { $fixture.Delete($true) }
