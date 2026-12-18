# Inert ZIP and isolated builder slices only: no fetch, package build, runtime, signing or installation.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$helper = Join-Path $root 'scripts/llama-cpu-pin.ps1'
$builder = Join-Path $root 'scripts/build-corporate-lite.ps1'
$tokens = $null; $diagnostics = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($builder, [ref]$tokens, [ref]$diagnostics)
if ($diagnostics.Count) { throw 'Corporate builder syntax is invalid.' }
. $helper

function Get-ExactSlice([string]$First, [string]$End) {
    $text = $ast.Extent.Text
    $startAt = $text.IndexOf($First, [StringComparison]::Ordinal)
    if ($startAt -lt 0) { throw "Missing builder boundary: $First" }
    $endAt = $text.IndexOf($End, $startAt, [StringComparison]::Ordinal)
    if ($endAt -le $startAt) { throw "Missing builder boundary: $End" }
    return [scriptblock]::Create($text.Substring($startAt, $endAt - $startAt))
}
function Assert-Equal($Actual, $Expected, [string]$Check) {
    if ($Actual -cne $Expected) { throw "Unexpected result: $Check." }
}

$base = Join-Path ([IO.Path]::GetTempPath()) ('parux-fresh-cpu-fixture-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $base
try {
    $assets = (New-Item -ItemType Directory -Path (Join-Path $base 'assets [fixture]')).FullName
    $stage = (New-Item -ItemType Directory -Path (Join-Path $base 'output stage')).FullName
    $RuntimeTag = 'b-fixture'
    $legacy = (New-Item -ItemType Directory -Path (Join-Path $assets ('llama-cpu-' + $RuntimeTag))).FullName
    $zip = Join-Path $assets 'inert.zip'
    [IO.File]::WriteAllText((Join-Path $legacy 'llama-server.exe'), ('L' * 4096))
    [IO.File]::WriteAllText((Join-Path $legacy 'stale.txt'), 'stale shell')
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $writer = [IO.StreamWriter]::new($archive.CreateEntry('wrapper/llama-server.exe').Open())
        try { $writer.Write(('Z' * 4096)) } finally { $writer.Dispose() }
        $writer = [IO.StreamWriter]::new($archive.CreateEntry('wrapper/inert-data.txt').Open())
        try { $writer.Write('fresh asset') } finally { $writer.Dispose() }
    } finally { $archive.Dispose() }

    $pinnedZipSha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    $assetDigest = 'sha256:' + $pinnedZipSha
    $prepare = Get-ExactSlice '    $trustedZipSha = ' '    # Qwen3-4B Q4_K_M'
    . $prepare

    Assert-Equal ([IO.Path]::GetFileName($RuntimeDir).StartsWith('parux-llama-cpu-')) $true 'fresh directory name'
    Assert-Equal ([IO.File]::ReadAllText((Join-Path $RuntimeDir 'wrapper/llama-server.exe'))) ('Z' * 4096) 'exact archive bytes'
    Assert-Equal (Test-Path -LiteralPath (Join-Path $RuntimeDir 'stale.txt')) $false 'no cached member reused'
    Assert-Equal ([IO.File]::ReadAllText((Join-Path $legacy 'stale.txt'))) 'stale shell' 'legacy extraction unchanged'
    $ownedScratch = $fetchedRuntimeScratch

    $stageCpu = Get-ExactSlice 'if ($null -ne $fetchedRuntimeScratch) {' 'if (-not $NoModel) { Copy-Item $ModelPath'
    # Anchor the staging slice after the validation block, not the Fetch assignments.
    . $stageCpu
    Assert-Equal ([IO.File]::ReadAllText((Join-Path $runtimeDest 'inert-data.txt'))) 'fresh asset' 'exact wrapper staged'
    Assert-Equal ([IO.File]::ReadAllText((Join-Path $runtimeDest 'llama-server.exe'))) ('Z' * 4096) 'fresh engine bytes staged'
    $existingStageRefused = $false
    try { . $stageCpu }
    catch { $existingStageRefused = $_.Exception.Message -like '*fresh Corporate data staging folder*' }
    Assert-Equal $existingStageRefused $true 'no reuse of occupied data stage'
    $cleanup = Get-ExactSlice '            Remove-PaRuXFreshLlamaCpuArchiveDirectory -Path $fetchedRuntimeScratch -CacheRoot $assets' '        }'
    . $cleanup
    Assert-Equal (Test-Path -LiteralPath $ownedScratch) $false 'exact scratch retired'
    Assert-Equal (Test-Path -LiteralPath $legacy) $true 'legacy tree survives'
    Assert-Equal ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()) $pinnedZipSha 'archive unchanged'

    $second = Expand-PaRuXFreshLlamaCpuArchive -ArchivePath $zip -CacheRoot $assets
    Assert-Equal ($second -cne $ownedScratch) $true 'next extraction has distinct ownership'
    Remove-PaRuXFreshLlamaCpuArchiveDirectory -Path $second -CacheRoot $assets
    Assert-Equal (Get-PaRuXLlamaCpuArchiveVerificationHash -PinnedSha256 $pinnedZipSha) $pinnedZipSha 'reviewed pin remains authoritative'
    Assert-Equal (Get-PaRuXLlamaCpuArchiveVerificationHash -UpstreamDigest ('sha256:' + $pinnedZipSha.ToUpperInvariant())) $pinnedZipSha 'explicit unpinned uses upstream digest'
    Assert-Equal (Get-PaRuXLlamaCpuArchiveVerificationHash) '' 'no digest authority invented'
    $conflictRefused = $false
    try { $null = Get-PaRuXLlamaCpuArchiveVerificationHash -PinnedSha256 $pinnedZipSha -UpstreamDigest ('sha256:' + ('0' * 64)) }
    catch { $conflictRefused = $_.Exception.Message -like '*differs from the reviewed pin*' }
    Assert-Equal $conflictRefused $true 'conflicting upstream digest refused'

    $wrongHashRefused = $false
    try { $null = Expand-PaRuXFreshLlamaCpuArchive -ArchivePath $zip -CacheRoot $assets -ExpectedSha256 ('0' * 64) }
    catch { $wrongHashRefused = $_.Exception.Message -like '*SHA-256 does not match*' }
    Assert-Equal $wrongHashRefused $true 'mismatched held archive refused'
    Assert-Equal @(Get-ChildItem -LiteralPath $assets -Directory -Filter 'parux-llama-cpu-*').Count 0 'no scratch created on digest mismatch'

    $invalid = Join-Path $assets 'invalid.zip'
    [IO.File]::WriteAllText($invalid, 'not a ZIP')
    $failed = $false
    try { $null = Expand-PaRuXFreshLlamaCpuArchive -ArchivePath $invalid -CacheRoot $assets }
    catch { $failed = $true }
    Assert-Equal $failed $true 'invalid archive rejected'
    Assert-Equal @(Get-ChildItem -LiteralPath $assets -Directory -Filter 'parux-llama-cpu-*').Count 0 'failed owned extraction retired'

    $sibling = (New-Item -ItemType Directory -Path (Join-Path $base ('parux-llama-cpu-' + ('0' * 32)))).FullName
    Remove-PaRuXFreshLlamaCpuArchiveDirectory -Path $sibling -CacheRoot $assets -WarningAction SilentlyContinue
    Assert-Equal (Test-Path -LiteralPath $sibling) $true 'sibling is not owned'
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        # Unix permits replacement of a path with an open reader. Simulate it
        # after hashing and immediately before the owned directory is created.
        $original = Join-Path $assets 'replaceable.zip'
        $replacement = Join-Path $assets 'replacement.zip'
        [IO.File]::Copy($zip, $original)
        [IO.File]::WriteAllText($replacement, 'not the opened ZIP')
        function New-Item {
            [CmdletBinding()]
            param([string]$Path, [string]$ItemType)
            [IO.File]::Move($replacement, $original, $true)
            Microsoft.PowerShell.Management\New-Item @PSBoundParameters
        }
        try { $held = Expand-PaRuXFreshLlamaCpuArchive -ArchivePath $original -CacheRoot $assets -ExpectedSha256 $pinnedZipSha }
        finally { Remove-Item -LiteralPath 'Function:\New-Item' }
        Assert-Equal ([IO.File]::ReadAllText((Join-Path $held 'wrapper/inert-data.txt'))) 'fresh asset' 'extraction uses originally verified held bytes'
        Assert-Equal ([IO.File]::ReadAllText($original)) 'not the opened ZIP' 'replacement path is not erased or reused'
        Remove-PaRuXFreshLlamaCpuArchiveDirectory -Path $held -CacheRoot $assets
        Assert-Equal (Test-Path -LiteralPath $held) $false 'held archive extraction retired'
        $cacheLink = Join-Path $base 'cache-link'
        $null = [IO.Directory]::CreateSymbolicLink($cacheLink, $assets)
        $blocked = $false
        try { $null = Expand-PaRuXFreshLlamaCpuArchive -ArchivePath $zip -CacheRoot $cacheLink }
        catch { $blocked = $true }
        Assert-Equal $blocked $true 'linked cache rejected'
        $withLink = Expand-PaRuXFreshLlamaCpuArchive -ArchivePath $zip -CacheRoot $assets
        $childLink = Join-Path $withLink 'sibling-link'
        $null = [IO.Directory]::CreateSymbolicLink($childLink, $sibling)
        Remove-PaRuXFreshLlamaCpuArchiveDirectory -Path $withLink -CacheRoot $assets -WarningAction SilentlyContinue
        Assert-Equal (Test-Path -LiteralPath $withLink) $true 'linked child refuses recursive cleanup'
        Assert-Equal (Test-Path -LiteralPath $sibling) $true 'linked target stays untouched'
        Remove-Item -LiteralPath $childLink
        Remove-PaRuXFreshLlamaCpuArchiveDirectory -Path $withLink -CacheRoot $assets
        Remove-Item -LiteralPath $cacheLink
    }
    'Fresh Corporate CPU archive preparation, staging and ownership checks PASS.'
} finally { Remove-Item -LiteralPath $base -Recurse -Force -ErrorAction SilentlyContinue }
