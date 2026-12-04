[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$verify = Join-Path $root 'scripts/verify-release-assets.ps1'
$tokens = $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($verify, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'Release verifier did not parse.' }
# Exercise the exact split-directory admission block, without running signing, dotnet or msiexec.
$source = $ast.Extent.Text
$start = $source.IndexOf('# ---- split (multi-part) assets', [StringComparison]::Ordinal)
$end = $source.IndexOf('function Find-ApkSigner', $start, [StringComparison]::Ordinal)
$stage = [scriptblock]::Create($source.Substring($start, $end - $start))

function Run-Inventory([string]$directory) {
    $InstallerDirectory = $directory
    $SplitAssetDirectory = $directory
    $manifestAssets = @()
    function Get-CanonicalHash([string]$path) {
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    . $stage
    $manifestAssets
}

function Assert-Refused([string]$directory, [string]$reason) {
    try { $null = @(Run-Inventory $directory) }
    catch {
        if ($_.Exception.Message -like $reason) { return }
        throw
    }
    throw "Expected refusal: $reason"
}

$fixture = Join-Path ([IO.Path]::GetTempPath()) ('parux-split-evidence-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($fixture) | Out-Null
try {
    Assert-Refused (Join-Path $fixture 'not present') '*Split asset directory*'
    if ((@(Run-Inventory $fixture)).Count -ne 0) { throw 'Empty directory invented split evidence.' }
    $base = 'corporate-example.bin'
    $part1 = Join-Path $fixture "$base.part001"
    $part2 = Join-Path $fixture "$base.part002"
    $list = Join-Path $fixture "$base.parts.sha256.txt"
    $joined = Join-Path $fixture $base
    [IO.File]::WriteAllText($part1, 'first half')
    [IO.File]::WriteAllText($part2, 'second half')
    Assert-Refused $fixture '*no matching checksum list*'
    [IO.File]::WriteAllText($joined, 'first halfsecond half')
    $lines = foreach ($path in @($part1, $part2, $joined)) {
        "$((Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant())  $([IO.Path]::GetFileName($path))"
    }
    [IO.File]::WriteAllLines($list, [string[]]$lines)
    $items = @(Run-Inventory $fixture)
    if ($items.Count -ne 4 -or @($items | Where-Object { $_.fileName -ceq $base }).Count -ne 1) {
        throw 'Exact split set did not report all four assets.'
    }
    [IO.File]::Delete($joined)
    if ((@(Run-Inventory $fixture)).Count -ne 3) { throw 'Parts-only package lost existing support.' }

    $orphan = Join-Path $fixture 'other-package.zip.part001'
    [IO.File]::WriteAllText($orphan, 'unrelated part')
    Assert-Refused $fixture '*no matching checksum list*'
    [IO.File]::Delete($orphan)

    $extra = Join-Path $fixture "$base.part003"
    [IO.File]::WriteAllText($extra, 'extra')
    Assert-Refused $fixture '*unlisted part file*'
    [IO.File]::Delete($extra)
    [IO.File]::WriteAllText($part1, 'altered')
    Assert-Refused $fixture '*SHA-256 mismatch*'

    [IO.File]::WriteAllText($part1, 'first half')
    [IO.File]::WriteAllBytes($list, [byte[]]::new(524289))
    Assert-Refused $fixture '*oversized split-asset checksum list*'
    [IO.File]::WriteAllLines($list, [string[]]$lines)
    [IO.File]::Delete($part2)
    [IO.Directory]::CreateDirectory($part2) | Out-Null
    Assert-Refused $fixture '*part must be a regular file*'

    Write-Host 'PASS: missing directory, empty directory, orphan part, bound split, parts-only, mixed orphan, extra part, changed bytes, oversized list, and directory in place of a part.'
} finally {
    [IO.Directory]::Delete($fixture, $true)
}
