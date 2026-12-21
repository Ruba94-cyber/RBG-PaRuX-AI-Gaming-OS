<#
.SYNOPSIS
    Authenticode-signs and verifies every first-party PE (PaRuX*.exe/.dll and parux.exe) under a directory tree.

.DESCRIPTION
    Third-party and runtime binaries (.NET, WindowsAppSDK, llama.cpp, CUDA, ...) are never touched: only files whose
    name starts with "PaRuX" (or is exactly parux.exe) and that are real PE images are signed. The certificate comes
    from PARUX_SIGN_PFX / PARUX_SIGN_PFX_PASSWORD (read inside this process, never printed). Every file is
    re-verified with "signtool verify /pa". With -VerifyOnly nothing is signed; unsigned first-party PEs fail.
    Files that already carry a signature are skipped so repeated runs are cheap and idempotent.

    To independently verify the selected publisher on one exact first-party PE in an ordinary local
    directory, use -VerifyOnly -PinnedFirstPartyFile <leaf> -ExpectedPinnedFileSha256 <reviewed signed-file SHA-256>
    -ExpectedPinnedFileSizeBytes <reviewed signed-file length> -ExpectedSignerCertificateSha256 <reviewed public DER SHA-256>.
    This is not a package roster, installer, release, or all-signatures verification; it writes nothing.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string]$Root,
    [string]$SignTool = "",
    [switch]$VerifyOnly,
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [string]$PinnedFirstPartyFile = "",
    [string]$ExpectedPinnedFileSha256 = "",
    [long]$ExpectedPinnedFileSizeBytes = 0,
    [string]$ExpectedSignerCertificateSha256 = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Find-SignToolExe {
    $command = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }
    $pf86 = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
    if (-not [string]::IsNullOrWhiteSpace($pf86)) {
        $kits = Join-Path $pf86 "Windows Kits\10\bin"
        if (Test-Path $kits) {
            $hit = Get-ChildItem $kits -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending |
                ForEach-Object { Join-Path $_.FullName "x64\signtool.exe" } | Where-Object { Test-Path $_ } | Select-Object -First 1
            if ($hit) { return $hit }
        }
    }
    return $null
}

function Read-FirstPartyPeHeader([IO.Stream]$stream) {
    if ($stream.Length -lt 64) { return $false }
    $stream.Position = 0
    $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::UTF8, $true)
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { return $false }
        $stream.Position = 0x3C
        $peOffset = $reader.ReadInt32()
        if ($peOffset -le 0 -or $peOffset + 4L -gt $stream.Length) { return $false }
        $stream.Position = $peOffset
        return ($reader.ReadUInt32() -eq 0x00004550)
    } finally { $reader.Dispose() }
}

function Test-PeImage([string]$path) {
    try {
        $stream = [IO.File]::OpenRead($path)
        try { return (Read-FirstPartyPeHeader $stream) }
        finally { $stream.Dispose() }
    } catch { return $false }
}

function Read-HeldPeHash([IO.Stream]$stream) {
    $stream.Position = 0
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
    finally { $hash.Dispose() }
}

function Assert-ReviewedEmbeddedSigner([string]$Path, [string]$Expected) {
    $refusal = 'The selected PE did not confirm a valid embedded Authenticode signature from the reviewed publisher.'
    try {
        $observed = @(Get-AuthenticodeSignature -LiteralPath $Path -ErrorAction Stop)
        if ($observed.Count -ne 1 -or [string]$observed[0].Path -cne $Path -or [string]$observed[0].Status -cne 'Valid' -or
            [string]$observed[0].SignatureType -cne 'Authenticode' -or $null -eq $observed[0].SignerCertificate) {
            throw $refusal
        }
        # Catalog signatures are deliberately excluded. This pins the public
        # DER bytes of the observed embedded signer, not a subject name or SHA-1 thumbprint.
        $publicDer = $observed[0].SignerCertificate.RawData
        if ($publicDer -isnot [byte[]] -or $publicDer.Length -lt 1 -or $publicDer.Length -gt 65536) { throw $refusal }
        $hash = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($hash.ComputeHash($publicDer)).Replace('-', '').ToLowerInvariant() }
        finally { $hash.Dispose() }
        if ($actual -cne $Expected) { throw $refusal }
    } catch { throw $refusal }
}

function Confirm-ReviewedPeBytes([IO.Stream]$Held, [string]$Path, [string]$Extension, [long]$Length, [string]$Hash) {
    $refusal = 'The selected PE changed or became unavailable during the review.'
    try {
        $current = Get-PaRuXResidentCandidateFile -ArtifactPath $Path -Extension $Extension
        if ($current.FullName -cne $Path -or $current.Length -ne $Length -or $Held.Length -ne $Length) { throw $refusal }
        $readback = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            if ($readback.Length -ne $Length -or (Read-HeldPeHash $readback) -cne $Hash -or (Read-HeldPeHash $Held) -cne $Hash) {
                throw $refusal
            }
        } finally { $readback.Dispose() }
    } catch { throw $refusal }
}

function Invoke-PinnedFirstPartyVerify {
    if (!$VerifyOnly -or !$PSBoundParametersOuter.ContainsKey('PinnedFirstPartyFile') -or
        !$PSBoundParametersOuter.ContainsKey('ExpectedSignerCertificateSha256') -or
        !$PSBoundParametersOuter.ContainsKey('ExpectedPinnedFileSha256') -or
        !$PSBoundParametersOuter.ContainsKey('ExpectedPinnedFileSizeBytes') -or
        $PSBoundParametersOuter.ContainsKey('TimestampUrl') -or
        $PinnedFirstPartyFile -cnotmatch '\A(?i:PaRuX[A-Za-z0-9._-]{0,87}\.(?:exe|dll))\z' -or
        $ExpectedPinnedFileSizeBytes -lt 64 -or $ExpectedPinnedFileSizeBytes -gt 512MB -or
        $ExpectedPinnedFileSha256 -cnotmatch '\A[0-9a-f]{64}\z' -or
        $ExpectedSignerCertificateSha256 -cnotmatch '\A[0-9a-f]{64}\z') {
        throw 'Pinned local review requires VerifyOnly, one first-party PE leaf and its reviewed signed-file length/hash and public signer hash.'
    }
    # Keep the new path exact and local. The existing receipt helper observes
    # every ordinary ancestor before we open the selected file.
    $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
    $ordinaryRoot = if ($windows) { $Root -cmatch '^[A-Za-z]:[\\/][^:]*$' }
        else { $Root.StartsWith('/', [StringComparison]::Ordinal) -and !$Root.StartsWith('//', [StringComparison]::Ordinal) }
    if (!$ordinaryRoot -or $Root -match '[\x00-\x1f"<>|*?]') { throw 'Pinned review requires an explicit ordinary local directory.' }
    $absoluteRoot = [IO.Path]::GetFullPath($Root)
    if ($windows -and [IO.DriveInfo]::new([IO.Path]::GetPathRoot($absoluteRoot)).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'Pinned review requires a fixed local Windows drive.'
    }
    . (Join-Path $PSScriptRoot 'pre-signing-receipt.ps1')
    $extension = [IO.Path]::GetExtension($PinnedFirstPartyFile)
    $path = [IO.Path]::Combine($absoluteRoot, $PinnedFirstPartyFile)
    $file = Get-PaRuXResidentCandidateFile -ArtifactPath $path -Extension $extension
    if ($file.FullName -cne $path -or $file.Length -ne $ExpectedPinnedFileSizeBytes) {
        throw 'The selected PE filename or signed file size differs from the reviewed input.'
    }
    $held = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $length = $held.Length
        if ($length -ne $file.Length -or $length -gt 512MB -or !(Read-FirstPartyPeHeader $held)) {
            throw 'The selected first-party candidate is not an ordinary, bounded PE image.'
        }
        $before = Read-HeldPeHash $held
        if ($before -cne $ExpectedPinnedFileSha256) { throw 'The selected PE bytes differ from the reviewed signed file.' }
        Assert-ReviewedEmbeddedSigner $path $ExpectedSignerCertificateSha256
        Confirm-ReviewedPeBytes $held $path $extension $length $before
        $tool = if ([string]::IsNullOrWhiteSpace($SignTool)) { Find-SignToolExe } else { $SignTool }
        if ([string]::IsNullOrWhiteSpace($tool)) { throw 'signtool.exe was not found for the existing Authenticode verification.' }
        $null = & $tool verify /pa $path 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'SignTool Authenticode verification did not confirm the selected first-party PE.' }
        Assert-ReviewedEmbeddedSigner $path $ExpectedSignerCertificateSha256
        Confirm-ReviewedPeBytes $held $path $extension $length $before
        Write-Host 'The exact selected first-party PE passed reviewed embedded publisher and Authenticode verification; no files were signed.'
    } finally { $held.Dispose() }
}

$PSBoundParametersOuter = $PSBoundParameters
if ($PSBoundParametersOuter.ContainsKey('PinnedFirstPartyFile') -or $PSBoundParametersOuter.ContainsKey('ExpectedSignerCertificateSha256') -or
    $PSBoundParametersOuter.ContainsKey('ExpectedPinnedFileSha256') -or $PSBoundParametersOuter.ContainsKey('ExpectedPinnedFileSizeBytes')) {
    Invoke-PinnedFirstPartyVerify
    return
}

$Root = [IO.Path]::GetFullPath($Root)
if (-not (Test-Path -LiteralPath $Root -PathType Container)) { throw "Sign root not found: $Root" }
if ([string]::IsNullOrWhiteSpace($SignTool)) { $SignTool = Find-SignToolExe }
if ([string]::IsNullOrWhiteSpace($SignTool)) { throw "signtool.exe was not found. Install the Windows SDK or add signtool to PATH." }

$targets = @(Get-ChildItem -LiteralPath $Root -Recurse -File |
    Where-Object { ($_.Name -like 'PaRuX*' -or $_.Name -ieq 'parux.exe') -and $_.Extension -in @('.exe', '.dll') } |
    Where-Object { Test-PeImage $_.FullName })
if ($targets.Count -eq 0) { throw "No first-party PE files found under $Root." }

$pending = @()
foreach ($file in $targets) {
    $sig = Get-AuthenticodeSignature -LiteralPath $file.FullName
    if ($null -eq $sig.SignerCertificate) { $pending += $file.FullName }
}

if ($VerifyOnly) {
    if ($pending.Count -gt 0) { throw "Unsigned first-party PE files: $(($pending | ForEach-Object { [IO.Path]::GetFileName($_) }) -join ', ')" }
} elseif ($pending.Count -gt 0) {
    $pfx = $env:PARUX_SIGN_PFX
    $pfxPassword = $env:PARUX_SIGN_PFX_PASSWORD
    if ([string]::IsNullOrWhiteSpace($pfx) -or -not (Test-Path -LiteralPath $pfx -PathType Leaf)) { throw "PARUX_SIGN_PFX does not point to a file." }
    if ([string]::IsNullOrWhiteSpace($pfxPassword)) { throw "PARUX_SIGN_PFX_PASSWORD is required." }
    Write-Host "Authenticode signing $($pending.Count) first-party PE file(s) under $Root ..."
    for ($i = 0; $i -lt $pending.Count; $i += 20) {
        $batch = @($pending[$i..([Math]::Min($i + 19, $pending.Count - 1))])
        $output = & $SignTool sign /fd SHA256 /td SHA256 /tr $TimestampUrl /f $pfx /p $pfxPassword @batch 2>&1
        if ($LASTEXITCODE -ne 0) {
            $text = ($output | Out-String).Replace($pfxPassword, '***')
            throw "Authenticode signing failed (exit $LASTEXITCODE): $text"
        }
    }
}

foreach ($file in $targets) {
    $null = & $SignTool verify /pa $file.FullName 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Authenticode verification failed for $($file.FullName)." }
}
Write-Host "Authenticode: $($targets.Count) first-party PE file(s) verified under $Root ($($pending.Count) newly signed)."
