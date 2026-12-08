#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StateFile,
    [Parameter(Mandatory)][DateTimeOffset]$AfterUtc,
    [Parameter(Mandatory)][string]$Checkpoint,
    [string]$TextEncoder,
    [string]$Vae
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Complete-Check([string]$status, [string]$reason, [int]$exitCode, [int]$files = 0) {
    [ordered]@{
        scenario = 'comfy-calibration-input-files'
        status = $status
        reason = $reason
        verifiedFiles = $files
        nativeLoaderProven = $false
    } | ConvertTo-Json -Compress
    exit $exitCode
}

function Open-OrdinaryFile([string]$path) {
    if (-not [IO.Path]::IsPathFullyQualified($path)) { throw 'A local, fully-qualified file is required.' }
    $full = [IO.Path]::GetFullPath($path)
    if ($IsWindows) {
        if ($full -cnotmatch '^[A-Za-z]:\\[^:]+$') { throw 'A local drive is required.' }
        $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
        if ($drive.DriveType -ne [IO.DriveType]::Fixed) { throw 'A fixed local drive is required.' }
    }
    $file = [IO.FileInfo]::new($full)
    $refuse = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Directory -bor [IO.FileAttributes]::Device
    if (-not $file.Exists -or ($file.Attributes -band $refuse) -ne 0) { throw 'An ordinary file is required.' }
    for ($dir = $file.Directory; $null -ne $dir; $dir = $dir.Parent) {
        if (($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'A redirected folder is not allowed.' }
    }
    return [IO.File]::Open($full, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
}

function Get-BoundedSha256([IO.Stream]$stream, [long]$length) {
    $hasher = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    $buffer = [byte[]]::new(1MB)
    try {
        $left = $length
        while ($left -gt 0) {
            $count = $stream.Read($buffer, 0, [int][Math]::Min($buffer.Length, $left))
            if ($count -eq 0) { return $null }
            $hasher.AppendData($buffer, 0, $count)
            $left -= $count
        }
        return [Convert]::ToHexString($hasher.GetHashAndReset())
    }
    finally {
        [Array]::Clear($buffer)
        $hasher.Dispose()
    }
}

try {
    $stream = Open-OrdinaryFile $StateFile
    try {
        if ($stream.Length -lt 2 -or $stream.Length -gt (1MB)) {
            Complete-Check 'NOT RUN' 'invalid-calibration-state-size' 2
        }
        $bytes = [byte[]]::new([int]$stream.Length)
        $stream.ReadExactly($bytes)
        $data = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -AsHashtable -Depth 20
    }
    finally { $stream.Dispose() }

    if ($data -isnot [System.Collections.IDictionary] -or $data.schemaVersion -ne 1 -or $data.records -isnot [array]) {
        Complete-Check 'NOT RUN' 'unsupported-calibration-state' 2
    }
    $eligible = @($data.records | Where-Object { [DateTimeOffset]$_.completedUtc -ge $AfterUtc } |
        Sort-Object -Descending -Property { [DateTimeOffset]$_.completedUtc })
    if ($eligible.Count -eq 0) { Complete-Check 'NOT RUN' 'no-recent-calibration' 2 }
    if ($eligible.Count -gt 1 -and ([DateTimeOffset]$eligible[0].completedUtc -eq [DateTimeOffset]$eligible[1].completedUtc)) {
        Complete-Check 'NOT RUN' 'ambiguous-calibration-time' 2
    }
    $record = $eligible[0]
    if ($record.outcome -cnotin @('improved', 'no_improvement') -or -not $record.Contains('inputReceipt')) {
        Complete-Check 'NOT RUN' 'latest-calibration-no-successful-input-receipt' 2
    }
    $receipt = $record.inputReceipt
    if ($null -eq $receipt -or $receipt.graphSha256 -notmatch '^[0-9A-Fa-f]{64}$' -or $receipt.files -isnot [array]) {
        Complete-Check 'NOT RUN' 'latest-calibration-no-valid-input-receipt' 2
    }

    $paths = [ordered]@{ checkpoint = $Checkpoint }
    if ($TextEncoder) { $paths['text_encoder'] = $TextEncoder }
    if ($Vae) { $paths['vae'] = $Vae }
    if ($receipt.files.Count -ne $paths.Count) { Complete-Check 'NOT RUN' 'input-roles-do-not-match' 2 }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $checked = 0
    [long]$remaining = 64GB
    foreach ($entry in $receipt.files) {
        [string]$role = $entry.role
        if ($role -cnotin $paths.Keys -or -not $seen.Add($role) -or $entry.sha256 -notmatch '^[0-9A-Fa-f]{64}$' -or
            ($entry.length -isnot [int] -and $entry.length -isnot [long]) -or $entry.length -le 0 -or $entry.length -gt $remaining) {
            Complete-Check 'NOT RUN' 'invalid-calibration-input-receipt' 2 $checked
        }
        $read = Open-OrdinaryFile $paths[$role]
        try {
            if ($read.Length -ne $entry.length) { Complete-Check 'FAIL' 'input-length-mismatch' 1 $checked }
            $hash = Get-BoundedSha256 $read $entry.length
            if ($read.Length -ne $entry.length -or $read.Position -ne $entry.length -or $hash -ine $entry.sha256) {
                Complete-Check 'FAIL' 'input-hash-mismatch' 1 $checked
            }
        }
        finally { $read.Dispose() }
        $remaining -= $entry.length
        $checked++
    }

    Complete-Check 'PASS' 'current-files-match-observed-calibration-inputs' 0 $checked
}
catch {
    # Never echo exception strings: they may contain the operator's paths.
    Complete-Check 'NOT RUN' 'local-calibration-evidence-unavailable' 2
}
