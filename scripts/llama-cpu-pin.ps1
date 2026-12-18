<#
 Reviewed llama.cpp CPU archive pins (release tag -> archive file name -> SHA-256).
 Defines functions only. The pins live in packaging/llama-cpu-archive.lock.json so the
 archive digest is NOT trust-on-first-use from the same GitHub API response as the download.
#>
function Get-PaRuXLlamaCpuPin {
    param(
        [Parameter(Mandatory)][string]$Tag,
        [Parameter(Mandatory)][string]$ArchiveName,
        [string]$LockPath = "",
        [switch]$AllowUnpinned
    )
    if ([string]::IsNullOrWhiteSpace($LockPath)) {
        $LockPath = Join-Path (Split-Path -Parent $PSScriptRoot) "packaging\llama-cpu-archive.lock.json"
    }
    if (-not (Test-Path -LiteralPath $LockPath -PathType Leaf)) { throw "llama.cpp CPU archive lock file is missing: $LockPath" }
    $lock = Get-Content -LiteralPath $LockPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $hit = @($lock.pins | Where-Object { $_.tag -ceq $Tag -and $_.archiveName -ceq $ArchiveName })
    if ($hit.Count -gt 1) { throw "Ambiguous llama.cpp CPU pin for $Tag / $ArchiveName." }
    if ($hit.Count -eq 1) {
        $sha = ([string]$hit[0].sha256).ToLowerInvariant()
        if ($sha -notmatch '^[0-9a-f]{64}$') { throw "Invalid SHA-256 pin for $Tag / $ArchiveName." }
        return $sha
    }
    if ($AllowUnpinned) {
        Write-Warning "UNPINNED llama.cpp CPU runtime $Tag ($ArchiveName): trusting the upstream release metadata (-AllowUnpinnedLlamaCpuRuntime). Review and add a pin before distributing."
        return $null
    }
    throw "No reviewed SHA-256 pin for llama.cpp $Tag / $ArchiveName in $LockPath. Review the release, add a pin, or pass -AllowUnpinnedLlamaCpuRuntime explicitly."
}

function Get-PaRuXLlamaCpuArchiveVerificationHash {
    param([string]$PinnedSha256 = "", [string]$UpstreamDigest = "")

    $upstreamSha = if ($UpstreamDigest -match '\Asha256:([0-9A-Fa-f]{64})\z') {
        $Matches[1].ToLowerInvariant()
    } else { "" }
    if ($PinnedSha256) {
        if ($PinnedSha256 -cnotmatch '\A[0-9a-f]{64}\z') { throw 'Invalid reviewed CPU runtime SHA-256.' }
        if ($upstreamSha -and $upstreamSha -cne $PinnedSha256) {
            throw 'Upstream release digest differs from the reviewed pin. Re-review the release before updating the pin.'
        }
        return $PinnedSha256
    }
    # The caller admits an unpinned tag only on its explicit diagnostic path.
    return $upstreamSha
}

function Assert-PaRuXPlainLlamaCpuTree {
    param([Parameter(Mandatory)][string]$Path, [switch]$IncludeContents)

    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor
        [IO.FileAttributes]::Device -bor 0x00440000
    $location = [IO.DirectoryInfo]::new([IO.Path]::GetFullPath($Path))
    if ($location.FullName.StartsWith('\\')) { throw 'The fetched CPU runtime requires a local cache.' }
    $ancestors = [Collections.Generic.Stack[string]]::new()
    for ($cursor = $location; $null -ne $cursor; $cursor = $cursor.Parent) { $ancestors.Push($cursor.FullName) }
    while ($ancestors.Count -gt 0) {
        $attributes = [IO.File]::GetAttributes($ancestors.Pop())
        if (($attributes -band $unavailable) -or -not ($attributes -band [IO.FileAttributes]::Directory)) {
            throw 'Fetched CPU runtime directory must have only ordinary local ancestors.'
        }
    }
    if (-not $IncludeContents) { return }

    # Inspect one level at a time; never enumerate inside a redirected child.
    $directories = [Collections.Generic.Stack[string]]::new()
    $directories.Push($location.FullName)
    while ($directories.Count -gt 0) {
        foreach ($entry in Get-ChildItem -LiteralPath ($directories.Pop()) -Force -ErrorAction Stop) {
            if ($entry.Attributes -band $unavailable) { throw 'Fetched CPU runtime contains a non-ordinary entry.' }
            if ($entry.PSIsContainer) { $directories.Push($entry.FullName) }
        }
    }
}

function Remove-PaRuXFreshLlamaCpuArchiveDirectory {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$CacheRoot)

    # In a failure, leave a suspicious directory untouched rather than traversing it.
    try {
        $directory = [IO.DirectoryInfo]::new([IO.Path]::GetFullPath($Path))
        $parent = [IO.DirectoryInfo]::new([IO.Path]::GetFullPath($CacheRoot))
        if ($null -eq $directory.Parent -or $directory.Parent.FullName -cne $parent.FullName -or
            $directory.Name -cnotmatch '\Aparux-llama-cpu-[0-9a-f]{32}\z') {
            throw 'The fetched CPU scratch directory is not an owned cache child.'
        }
        Assert-PaRuXPlainLlamaCpuTree -Path $directory.FullName -IncludeContents
        Remove-Item -LiteralPath $directory.FullName -Recurse -Force -ErrorAction Stop
    }
    catch { Write-Warning 'Could not safely remove the temporary fetched CPU runtime directory.' }
}

function Expand-PaRuXFreshLlamaCpuArchive {
    param([Parameter(Mandatory)][string]$ArchivePath, [Parameter(Mandatory)][string]$CacheRoot,
        [AllowEmptyString()][ValidatePattern('\A(?:[0-9a-f]{64})?\z')][string]$ExpectedSha256 = "")

    Assert-PaRuXPlainLlamaCpuTree -Path $CacheRoot
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $stream = [IO.File]::Open($ArchivePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $directory = $null
    try {
        # The digest and the extractor use the same held stream, not a second
        # lookup of the archive path. No new digest authority for unpinned input.
        if ($ExpectedSha256) {
            $algorithm = [Security.Cryptography.SHA256]::Create()
            try { $actualSha = [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
            finally { $algorithm.Dispose() }
            if ($actualSha -cne $ExpectedSha256) { throw 'Fetched CPU runtime archive SHA-256 does not match the reviewed pin or upstream digest.' }
            $stream.Position = 0
        }

        $scratchPath = Join-Path $CacheRoot ('parux-llama-cpu-' + [Guid]::NewGuid().ToString('N'))
        $directory = New-Item -Path $scratchPath -ItemType Directory -ErrorAction Stop
        Assert-PaRuXPlainLlamaCpuTree -Path $directory.FullName
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
        try { [IO.Compression.ZipFileExtensions]::ExtractToDirectory($archive, $directory.FullName) }
        finally { $archive.Dispose() }
        Assert-PaRuXPlainLlamaCpuTree -Path $directory.FullName -IncludeContents
        return $directory.FullName
    }
    catch {
        if ($null -ne $directory) {
            Remove-PaRuXFreshLlamaCpuArchiveDirectory -Path $directory.FullName -CacheRoot $CacheRoot
        }
        throw
    }
    finally { $stream.Dispose() }
}
