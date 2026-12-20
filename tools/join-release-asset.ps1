<#
.SYNOPSIS
    Joins <file>.part001, .part002, ... back into <file> and verifies every SHA-256. Plain PowerShell, no third-party tools.

.DESCRIPTION
    Put every part and <file>.parts.sha256.txt in one folder, then run:

        powershell -NoProfile -ExecutionPolicy Bypass -File .\join-release-asset.ps1 -FirstPart .\<file>.part001

    (or pass -Directory and -Name). The exact bytes copied into a uniquely staged file are verified against the
    per-part and joined SHA-256 values before publication. Missing, extra, truncated or corrupt parts never publish an
    output. An existing <file> is not replaced unless -Force, and remains in place until the verified replacement
    can be published atomically. Checksums prove consistency with the supplied list, not publisher authenticity.
    Works on Windows PowerShell 5.1 and PowerShell 7.
#>
[CmdletBinding()]
param(
    [string]$FirstPart = "",
    [string]$Directory = "",
    [string]$Name = "",
    [string]$OutputDirectory = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if (-not [string]::IsNullOrWhiteSpace($FirstPart)) {
    $FirstPart = [IO.Path]::GetFullPath($FirstPart)
    $Directory = Split-Path -Parent $FirstPart
    $leaf = [IO.Path]::GetFileName($FirstPart)
    if ($leaf -notmatch '^(?<n>.+)\.part001$') { throw "-FirstPart must look like <file>.part001." }
    $Name = $Matches['n']
}
if ([string]::IsNullOrWhiteSpace($Directory) -or [string]::IsNullOrWhiteSpace($Name)) { throw "Pass -FirstPart <file>.part001, or both -Directory and -Name." }
if ($Name -in @('.', '..') -or $Name -match '[<>:"/\\|?*\x00-\x1f]' -or
    $Name.EndsWith('.') -or $Name.EndsWith(' ')) { throw "The asset name must be one portable file name." }
$Directory = [IO.Path]::GetFullPath($Directory)
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = $Directory }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)

$listPath = Join-Path $Directory "$Name.parts.sha256.txt"
if (-not (Test-Path -LiteralPath $listPath -PathType Leaf)) { throw "Checksum list not found: $listPath" }
# The producer emits at most 999 part rows and one whole row. Bound the exact list read.
$encoding = [Text.UTF8Encoding]::new($false, $true)
$listStream = [IO.File]::Open($listPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    $length = $listStream.Length
    if ($length -lt 1 -or $length -gt 1MB) { throw "Checksum list size is outside the allowed bound." }
    $listBytes = [byte[]]::new([int]$length)
    $offset = 0
    while ($offset -lt $length) {
        $read = $listStream.Read($listBytes, $offset, [int]($length - $offset))
        if ($read -le 0) { throw "Checksum list changed while it was read." }
        $offset += $read
    }
    if ($listStream.ReadByte() -ne -1) { throw "Checksum list changed while it was read." }
} finally { $listStream.Dispose() }

$expected = [ordered]@{}
foreach ($line in ($encoding.GetString($listBytes).TrimStart([char]0xFEFF) -split '\r?\n')) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    if ($line -notmatch '^(?<h>[0-9a-fA-F]{64})  (?<f>[^\\/]+)$') { throw "Malformed checksum line." }
    $fileName = $Matches['f']
    $hash = $Matches['h'].ToLowerInvariant()
    if ($expected.Contains($fileName)) { throw "Duplicate checksum entry." }
    if ($expected.Count -ge 1000) { throw "Checksum list has too many entries." }
    $expected.Add($fileName, $hash)
}
if (@($expected.Keys) -cnotcontains $Name) { throw "Checksum list has no exact entry for the joined file." }
$wholeExpected = $expected[$Name]
$partNames = @($expected.Keys | Where-Object { $_ -cne $Name })
if ($partNames.Count -lt 2) { throw "Checksum list names fewer than two parts." }
for ($i = 0; $i -lt $partNames.Count; $i++) {
    if ($partNames[$i] -cne ("{0}.part{1:D3}" -f $Name, ($i + 1))) { throw "Checksum list parts must be numbered consecutively from 001." }
}
$onDisk = @(Get-ChildItem -LiteralPath $Directory -File -Filter "$Name.part*" | ForEach-Object { $_.Name } |
    Where-Object { $_.Substring($Name.Length) -match '^\.part\d+$' })
foreach ($extra in $onDisk) { if ($partNames -cnotcontains $extra) { throw "Unexpected part file not in the checksum list: $extra" } }

$final = Join-Path $OutputDirectory $Name
if ((Test-Path -LiteralPath $final) -and -not $Force) { throw "$final already exists; pass -Force to replace it." }

Write-Host "Verifying $($partNames.Count) part(s) against the supplied checksum list ..."
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$temp = Join-Path $OutputDirectory ('.parux-' + [Guid]::NewGuid().ToString('N') + '.joining')
$ownsTemp = $false
$buffer = [byte[]]::new(8MB)
$empty = [byte[]]::new(0)
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $out = [IO.File]::Open($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $ownsTemp = $true
    try {
        foreach ($part in $partNames) {
            $partHash = [Security.Cryptography.SHA256]::Create()
            try {
                $partPath = Join-Path $Directory $part
                if (-not (Test-Path -LiteralPath $partPath -PathType Leaf)) { throw "Missing part: $part" }
                $inputPart = [IO.File]::Open($partPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
                try {
                    $remaining = $inputPart.Length
                    if ($remaining -le 0 -or $remaining -ge 2147483648) { throw "Part size is outside the allowed bound: $part" }
                    while ($remaining -gt 0) {
                        $requested = [int][Math]::Min([long]$buffer.Length, $remaining)
                        $read = $inputPart.Read($buffer, 0, $requested)
                        if ($read -le 0) { throw "Part changed while it was read: $part" }
                        $out.Write($buffer, 0, $read)
                        [void]$sha.TransformBlock($buffer, 0, $read, $null, 0)
                        [void]$partHash.TransformBlock($buffer, 0, $read, $null, 0)
                        $remaining -= $read
                    }
                    if ($inputPart.ReadByte() -ne -1) { throw "Part changed while it was read: $part" }
                } finally { $inputPart.Dispose() }
                [void]$partHash.TransformFinalBlock($empty, 0, 0)
                $actual = [BitConverter]::ToString($partHash.Hash).Replace('-', '').ToLowerInvariant()
                if ($actual -cne $expected[$part]) { throw "SHA-256 mismatch for $part. Obtain a fresh copy of the part." }
            } finally { $partHash.Dispose() }
            Write-Host "  OK $part"
        }
        [void]$sha.TransformFinalBlock($empty, 0, 0)
        $joined = [BitConverter]::ToString($sha.Hash).Replace('-', '').ToLowerInvariant()
        if ($joined -cne $wholeExpected) { throw "Joined file SHA-256 $joined does not equal the expected $wholeExpected." }
        $out.Flush($true)
    } finally { $out.Dispose() }

    if ($Force -and [IO.File]::Exists($final)) {
        # Never delete the previous output to make room. Unsupported replacement fails closed.
        [IO.File]::Replace($temp, $final, [NullString]::Value)
    } else {
        # Unlike Move-Item, this cannot overwrite an output that appeared during verification.
        [IO.File]::Move($temp, $final)
    }
    $ownsTemp = $false
} finally {
    $sha.Dispose()
    if ($ownsTemp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue }
}
Write-Host "Joined: $final"
Write-Host "SHA-256: $joined (matches the supplied list; publisher authenticity was not checked)"
