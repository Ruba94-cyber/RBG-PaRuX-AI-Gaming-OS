# Inert Authenticode and SignTool observations over one disposable synthetic PE.
# No Windows trust provider, credentials, signing subprocess or real candidate.
#Requires -Version 7.0
param([string]$ScriptPath = (Join-Path $PSScriptRoot '../../scripts/sign-first-party.ps1'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$base = Join-Path ([IO.Path]::GetTempPath()) ('parux-reviewed-signer-fixture-' + [Guid]::NewGuid().ToString('N'))
$script:passed = 0
$tool = Join-Path $base 'inert-verifier.ps1'
$root = Join-Path $base 'candidate'
$previousFixture = Get-Variable -Name PaRuXReviewedVerifyFixture -Scope Global -ErrorAction SilentlyContinue
$global:PaRuXReviewedVerifyFixture = @{
    Queries = 0; State = 'correct'; GoodPublic = [byte[]](17, 26, 53, 93); WrongPublic = [byte[]](29, 66, 83, 91)
    VerifierLog = (Join-Path $base 'inert-verifier.log'); Pe = (Join-Path $root 'PaRuX.exe')
}

function Get-AuthenticodeSignature {
    param([string]$LiteralPath, [string]$ErrorAction)
    $global:PaRuXReviewedVerifyFixture.Queries++
    if ($LiteralPath -cne $global:PaRuXReviewedVerifyFixture.Pe) { throw 'Fixture did not bind the exact intended file.' }
    $observation = [pscustomobject]@{
        Path = $LiteralPath
        Status = 'Valid'
        SignatureType = 'Authenticode'
        SignerCertificate = [pscustomobject]@{ RawData = $global:PaRuXReviewedVerifyFixture.GoodPublic }
    }
    switch ($global:PaRuXReviewedVerifyFixture.State) {
        'other-publisher' { $observation.SignerCertificate.RawData = $global:PaRuXReviewedVerifyFixture.WrongPublic }
        'ambiguous' { $observation; $observation; return }
        'catalog' { $observation.SignatureType = 'Catalog' }
        'not-signed' { $observation.SignerCertificate = $null }
        'invalid' { $observation.Status = 'HashMismatch' }
        'wrong-path' { $observation.Path = Join-Path $root 'PaRuX.Other.exe' }
        'changed-signer' { if ($global:PaRuXReviewedVerifyFixture.Queries -gt 1) { $observation.SignerCertificate.RawData = $global:PaRuXReviewedVerifyFixture.WrongPublic } }
        'changed-file' {
            # Portable systems permit this synthetic replacing rename; Windows
            # may refuse it before the modeled signature observation returns.
            if ($global:PaRuXReviewedVerifyFixture.Queries -eq 1) {
                $bytes = [IO.File]::ReadAllBytes($LiteralPath)
                $bytes[75] = 100
                $replacement = Join-Path $root 'synthetic-replacement.bin'
                [IO.File]::WriteAllBytes($replacement, $bytes)
                [IO.File]::Move($replacement, $LiteralPath, $true)
            }
        }
        'unavailable' { throw 'Inert verifier refused the observation.' }
    }
    return $observation
}

function Invoke-PinnedCase([hashtable]$Options, [string]$State, [string]$Expected, [int]$Queries, [bool]$ToolCalled) {
    $global:PaRuXReviewedVerifyFixture.Queries = 0
    $global:PaRuXReviewedVerifyFixture.State = $State
    if ([IO.File]::Exists($global:PaRuXReviewedVerifyFixture.VerifierLog)) { [IO.File]::Delete($global:PaRuXReviewedVerifyFixture.VerifierLog) }
    try {
        & $ScriptPath @Options 6>$null
        if ($Expected) { throw 'Expected a controlled refusal; observed success.' }
    } catch {
        if (!$Expected -or $_.Exception.Message.IndexOf($Expected, [StringComparison]::Ordinal) -lt 0) { throw }
    }
    if ($global:PaRuXReviewedVerifyFixture.Queries -ne $Queries -or [IO.File]::Exists($global:PaRuXReviewedVerifyFixture.VerifierLog) -ne $ToolCalled) {
        throw 'Unexpected signature query or inert SignTool dispatch.'
    }
    $script:passed++
}

try {
    $null = [IO.Directory]::CreateDirectory($root)
    $bytes = [byte[]]::new(80)
    $bytes[0] = 77; $bytes[1] = 90; $bytes[60] = 64; $bytes[64] = 80; $bytes[65] = 69
    [IO.File]::WriteAllBytes($global:PaRuXReviewedVerifyFixture.Pe, $bytes)
    [IO.File]::WriteAllBytes((Join-Path $root 'PaRuX.Other.exe'), $bytes)
    @'
if ($args.Count -ne 3 -or $args[0] -cne 'verify' -or $args[1] -cne '/pa' -or $args[2] -cne $global:PaRuXReviewedVerifyFixture.Pe) {
    throw 'Only the inert verify operation on the exact synthetic file is permitted.'
}
[IO.File]::WriteAllText($global:PaRuXReviewedVerifyFixture.VerifierLog, 'inert verify only')
if ($global:PaRuXReviewedVerifyFixture.State -eq 'tool-failed') { exit 1 }
exit 0
'@ | Set-Content -LiteralPath $tool -Encoding UTF8
    $pins = @{
        Root = $root; VerifyOnly = $true; SignTool = $tool
        PinnedFirstPartyFile = 'PaRuX.exe'
        ExpectedPinnedFileSha256 = (Get-FileHash -LiteralPath $global:PaRuXReviewedVerifyFixture.Pe -Algorithm SHA256).Hash.ToLowerInvariant()
        ExpectedPinnedFileSizeBytes = 80L
        ExpectedSignerCertificateSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($global:PaRuXReviewedVerifyFixture.GoodPublic)).ToLowerInvariant()
    }
    $usageRefusal = 'Pinned local review requires VerifyOnly'
    $signatureRefusal = 'did not confirm a valid embedded Authenticode signature from the reviewed publisher'

    Invoke-PinnedCase $pins 'correct' '' 2 $true
    if ((Get-FileHash -LiteralPath $global:PaRuXReviewedVerifyFixture.Pe -Algorithm SHA256).Hash.ToLowerInvariant() -cne $pins.ExpectedPinnedFileSha256) { throw 'Review changed the bytes.' }
    foreach ($case in @('other-publisher','ambiguous','catalog','not-signed','invalid','wrong-path','unavailable')) {
        Invoke-PinnedCase $pins $case $signatureRefusal 1 $false
    }
    Invoke-PinnedCase $pins 'changed-signer' $signatureRefusal 2 $true
    Invoke-PinnedCase $pins 'tool-failed' 'SignTool Authenticode verification did not confirm' 1 $true
    foreach ($key in @('PinnedFirstPartyFile', 'ExpectedPinnedFileSha256', 'ExpectedPinnedFileSizeBytes', 'ExpectedSignerCertificateSha256', 'VerifyOnly')) {
        $incomplete = $pins.Clone()
        $incomplete.Remove($key)
        Invoke-PinnedCase $incomplete 'correct' $usageRefusal 0 $false
    }
    $mixed = $pins.Clone(); $mixed.TimestampUrl = 'ignored-fixture'
    Invoke-PinnedCase $mixed 'correct' $usageRefusal 0 $false
    $nested = $pins.Clone(); $nested.PinnedFirstPartyFile = '../PaRuX.exe'
    Invoke-PinnedCase $nested 'correct' $usageRefusal 0 $false
    $unsafeRoot = $pins.Clone(); $unsafeRoot.Root = '\\fixture\not-opened\candidate'
    Invoke-PinnedCase $unsafeRoot 'correct' 'explicit ordinary local directory' 0 $false
    $badCertHash = $pins.Clone(); $badCertHash.ExpectedSignerCertificateSha256 = 'invalid'
    Invoke-PinnedCase $badCertHash 'correct' $usageRefusal 0 $false
    $wrongHash = $pins.Clone(); $wrongHash.ExpectedPinnedFileSha256 = '0' * 64
    Invoke-PinnedCase $wrongHash 'correct' 'bytes differ from the reviewed signed file' 0 $false
    $wrongSize = $pins.Clone(); $wrongSize.ExpectedPinnedFileSizeBytes++
    Invoke-PinnedCase $wrongSize 'correct' 'signed file size differs from the reviewed input' 0 $false

    $type = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    $linked = Join-Path $base 'linked'
    $null = New-Item -ItemType $type -Path $linked -Target $root
    $linkedRoot = $pins.Clone(); $linkedRoot.Root = $linked
    Invoke-PinnedCase $linkedRoot 'correct' 'linked, unavailable or non-directory ancestor' 0 $false
    Remove-Item -LiteralPath $linked -Force

    $replacementRefusal = if ($IsWindows) { $signatureRefusal } else { 'selected PE changed or became unavailable' }
    Invoke-PinnedCase $pins 'changed-file' $replacementRefusal 1 $false
    [IO.File]::WriteAllBytes($global:PaRuXReviewedVerifyFixture.Pe, $bytes)
    [IO.File]::Delete((Join-Path $root 'PaRuX.Other.exe'))

    # The unpinned legacy check intentionally remains trust-only.
    Invoke-PinnedCase @{Root=$root;VerifyOnly=$true;SignTool=$tool} 'other-publisher' '' 1 $true
    Write-Host "$passed passed; no actual native verification or signing was invoked."
} finally {
    if ($null -eq $previousFixture) { Remove-Variable -Name PaRuXReviewedVerifyFixture -Scope Global }
    else { $global:PaRuXReviewedVerifyFixture = $previousFixture.Value }
    if (Test-Path -LiteralPath $base) { Remove-Item -LiteralPath $base -Recurse -Force }
}
