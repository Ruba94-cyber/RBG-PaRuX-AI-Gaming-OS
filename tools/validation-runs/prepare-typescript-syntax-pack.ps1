#Requires -Version 7.4
<#
.SYNOPSIS
Prepare the optional Windows x64 TypeScript syntax pack from exact publisher archives.
.DESCRIPTION
The input files must already exist locally. No executable is started or installed
and no network access is performed. OutputDirectory must be new, under an
existing ordinary local directory. Existing files are never replaced.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $NodeArchive,
    [Parameter(Mandatory)] [string] $TypeScriptArchive,
    [Parameter(Mandatory)] [string] $OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Formats.Tar

function Get-OrdinaryPath([string] $Path, [bool] $Directory, [bool] $AllowMissing = $false) {
    $full = [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($Path))
    if ($IsWindows -and $full -notmatch '^[A-Za-z]:\\[^:]*$') {
        throw 'Only ordinary local drive paths are supported.'
    }
    $root = [System.IO.Path]::GetPathRoot($full)
    if ([System.IO.DriveInfo]::new($root).DriveType -in 'Network', 'Unknown', 'NoRootDirectory') {
        throw 'Only ordinary local drives are supported.'
    }
    if ($Directory -and $AllowMissing -and $full -eq $root) { throw 'Output cannot be a volume root.' }
    $current = $full
    $first = $true
    while ($true) {
        try {
            $attributes = [System.IO.File]::GetAttributes($current)
        } catch {
            if (!$first -or !$AllowMissing -or
                $_.Exception.InnerException -isnot [System.IO.FileNotFoundException]) { throw }
            $attributes = $null
        }
        if ($null -ne $attributes) {
            if ($attributes.HasFlag([System.IO.FileAttributes]::ReparsePoint)) {
                throw 'Redirected paths are not supported.'
            }
            if ($first -and $AllowMissing) { throw 'Output already exists.' }
            $expectedDirectory = !$first -or $Directory
            if ($attributes.HasFlag([System.IO.FileAttributes]::Directory) -ne $expectedDirectory) {
                throw 'Unexpected input path type.'
            }
        }
        if ($current -eq $root) { break }
        $current = [System.IO.Path]::GetDirectoryName($current)
        $first = $false
    }
    return $full
}

function Open-PinnedFile([string] $Path, [long] $Length, [string] $Sha256) {
    $full = Get-OrdinaryPath $Path $false
    $file = [System.IO.File]::Open($full, 'Open', 'Read', 'Read')
    try {
        if ($file.Length -ne $Length -or
            [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($file)) -ne $Sha256) {
            throw 'An input did not match its exact size and SHA-256 pin.'
        }
        $file.Position = 0
        return $file
    } catch { $file.Dispose(); throw }
}

function Write-PinnedEntry([System.IO.Stream] $InputStream, [string] $Destination, [long] $Length, [string] $Sha256) {
    if ($null -eq $InputStream) { throw 'Missing regular archive content.' }
    $out = [System.IO.File]::Open($Destination, 'CreateNew', 'Write', 'None')
    $hash = [System.Security.Cryptography.IncrementalHash]::CreateHash(
        [System.Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        $buffer = [byte[]]::new(65536)
        $left = $Length
        while ($left -gt 0) {
            $read = $InputStream.Read($buffer, 0, [int][Math]::Min($buffer.Length, $left))
            if ($read -le 0) { throw 'Archive entry is truncated.' }
            $out.Write($buffer, 0, $read)
            $hash.AppendData($buffer, 0, $read)
            $left -= $read
        }
        if ($InputStream.ReadByte() -ne -1 -or [Convert]::ToHexString($hash.GetHashAndReset()) -ne $Sha256) {
            throw 'An extracted file did not match its exact size and SHA-256 pin.'
        }
    } finally { $hash.Dispose(); $out.Dispose() }
}

# Archive and individual file pins intentionally change only in a reviewed update.
$node = $ts = $worker = $stage = $null
try {
    $destination = Get-OrdinaryPath $OutputDirectory $true $true
    $node = Open-PinnedFile $NodeArchive 37858374 '97cde0e6f2bfc44422cdb37ea507ca06f257b8bd70852ee532d44684e46561fc'
    $ts = Open-PinnedFile $TypeScriptArchive 4515854 '33cd0ee1beaa8c9e9d15a9da836c62ddea4c34a42d7c2d349dbc80d94165d22a'
    $worker = Open-PinnedFile (Join-Path $PSScriptRoot 'typescript-ast/worker.mjs') 10579 'e53f339fce6ca5c77f0dc0964465a6299213f50d760c4cd5260417d960d74062'
    $stagePath = Join-Path ([System.IO.Path]::GetDirectoryName($destination)) ('.parux-ts-' + [Guid]::NewGuid().ToString('N'))
    $stagePath = Get-OrdinaryPath $stagePath $true $true
    if ($IsWindows) { $null = [System.IO.Directory]::CreateDirectory($stagePath) }
    else {
        $mode = [System.IO.UnixFileMode]'UserRead, UserWrite, UserExecute'
        $null = [System.IO.Directory]::CreateDirectory($stagePath, $mode)
    }
    $stage = $stagePath
    $null = [System.IO.Directory]::CreateDirectory((Join-Path $stage 'node_modules/typescript/lib'))

    $zip = [System.IO.Compression.ZipArchive]::new($node, [System.IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        $pin = @(
            @{ Name = 'node.exe'; Size = 91081032; Sha = '48d1892809ac34d21aed7b21b3fbf6d6a4273b34a6637215e02f2d8fcefcb38e' },
            @{ Name = 'LICENSE'; Size = 160555; Sha = '64baf6633cdbe45fcb8c0cabcb9c278b325b1ff1f828b51481d4e4e2b4c8c7c6' }
        )
        foreach ($item in $pin) {
            $name = 'node-v24.24.0-win-x64/' + $item.Name
            $matches = @($zip.Entries | Where-Object { $_.FullName -ceq $name })
            if ($matches.Count -ne 1 -or $matches[0].Length -ne $item.Size) {
                throw 'Expected one exact Node archive entry.'
            }
            $entry = $matches[0].Open()
            try { Write-PinnedEntry $entry (Join-Path $stage $item.Name) $item.Size $item.Sha }
            finally { $entry.Dispose() }
        }
    } finally { $zip.Dispose() }

    $targets = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $targets.Add('package/lib/typescript.js', @{ Name = 'lib/typescript.js'; Size = 9144216; Sha = '569177652966bd528c319171c7dd22860dbf72bde116cbc4f644f1d02bb12e39' })
    $targets.Add('package/LICENSE.txt', @{ Name = 'LICENSE.txt'; Size = 9197; Sha = 'a7d00bfd54525bc694b6e32f64c7ebcf5e6b7ae3657be5cc12767bce74654a47' })
    $targets.Add('package/ThirdPartyNoticeText.txt', @{ Name = 'ThirdPartyNoticeText.txt'; Size = 37824; Sha = '1af3c68039c57e539422da82a4faada506ce6d0ea6f90e0b699d02dbcdb7a90c' })
    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $gzip = [System.IO.Compression.GZipStream]::new($ts, [System.IO.Compression.CompressionMode]::Decompress, $true)
    try {
        $tar = [System.Formats.Tar.TarReader]::new($gzip, $true)
        try {
            while ($null -ne ($entry = $tar.GetNextEntry($false))) {
                if (!$targets.ContainsKey($entry.Name)) { continue }
                $item = $targets[$entry.Name]
                if (!$seen.Add($entry.Name) -or $entry.Length -ne $item.Size -or
                    $entry.EntryType -notin 'RegularFile', 'V7RegularFile') {
                    throw 'Expected one exact regular TypeScript archive entry.'
                }
                Write-PinnedEntry $entry.DataStream (Join-Path $stage ('node_modules/typescript/' + $item.Name)) $item.Size $item.Sha
            }
        } finally { $tar.Dispose() }
    } finally { $gzip.Dispose() }
    if ($seen.Count -ne $targets.Count) { throw 'Required TypeScript archive entries are missing.' }

    Write-PinnedEntry $worker (Join-Path $stage 'worker.mjs') 10579 'e53f339fce6ca5c77f0dc0964465a6299213f50d760c4cd5260417d960d74062'
    $null = Get-OrdinaryPath $stage $true
    $null = Get-OrdinaryPath $destination $true $true
    [System.IO.Directory]::Move($stage, $destination)
    $stage = $null
    Write-Output 'Optional Windows x64 syntax pack prepared; executable was not run.'
} finally {
    if ($null -ne $worker) { $worker.Dispose() }
    if ($null -ne $ts) { $ts.Dispose() }
    if ($null -ne $node) { $node.Dispose() }
    if ($null -ne $stage) {
        # Refuse unknown contents and redirected descendants; clean only the paths this invocation allocated.
        $null = Get-OrdinaryPath $stage $true
        foreach ($name in @('worker.mjs', 'node.exe', 'LICENSE', 'node_modules/typescript/LICENSE.txt',
                'node_modules/typescript/ThirdPartyNoticeText.txt', 'node_modules/typescript/lib/typescript.js')) {
            $candidate = Join-Path $stage $name
            if (Test-Path -LiteralPath $candidate) {
                $candidate = Get-OrdinaryPath $candidate $false
                [System.IO.File]::Delete($candidate)
            }
        }
        foreach ($name in @('node_modules/typescript/lib', 'node_modules/typescript', 'node_modules')) {
            $candidate = Join-Path $stage $name
            if (Test-Path -LiteralPath $candidate) {
                $candidate = Get-OrdinaryPath $candidate $true
                [System.IO.Directory]::Delete($candidate, $false)
            }
        }
        [System.IO.Directory]::Delete($stage, $false)
    }
}
