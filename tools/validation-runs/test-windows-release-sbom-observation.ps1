# Replay the actual optional SBOM block and its terminal guard on synthetic
# local files; never invoke the Windows verifier, signer or installer.
[CmdletBinding()]
param([string]$Source = (Join-Path $PSScriptRoot "../../scripts/verify-release-assets.ps1"))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scriptFile = [IO.Path]::GetFullPath($Source)
. (Join-Path ([IO.Path]::GetDirectoryName($scriptFile)) 'pre-signing-receipt.ps1')
$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($scriptFile, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'Release verifier did not parse.' }
$helpers = @('Get-CanonicalHash','Read-WindowsReleaseAssetBytes','Read-WindowsReleaseSbom','Assert-WindowsReleaseSbomUnchanged')
foreach ($definition in $ast.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -cin $helpers
}) { . ([scriptblock]::Create($definition.Extent.Text)) }

$text = $ast.Extent.Text
$start = $text.IndexOf('# ---- SBOM ', [StringComparison]::Ordinal)
$end = $text.IndexOf('# ---- split ', [StringComparison]::Ordinal)
if ($start -lt 0 -or $end -le $start) { throw 'The optional SBOM block is missing.' }
$review = [scriptblock]::Create($text.Substring($start, $end - $start))
$finish = {}
$guard = $text.LastIndexOf('if ($null -ne $sbomObservation)', [StringComparison]::Ordinal)
if ($guard -ge 0) {
    $create = $text.LastIndexOf('if (-not [string]::IsNullOrWhiteSpace($ManifestOutput))', [StringComparison]::Ordinal)
    $windowsRecheck = $text.LastIndexOf('Assert-WindowsSignedReleaseByteJoin $signedWindowsReceipt (Read-WindowsReleaseAssetBytes', [StringComparison]::Ordinal)
    $pass = $text.LastIndexOf('Write-Host "[release verify] PASS - release assets', [StringComparison]::Ordinal)
    if ($guard -le $windowsRecheck -or $create -le $guard -or $pass -le $create) {
        throw 'The SBOM recheck must precede both requested manifest operations and release PASS.'
    }
    $finish = [scriptblock]::Create($text.Substring($guard, $create - $guard))
}

function Invoke-SbomPipeline([string]$CandidatePath, [scriptblock]$AfterInitial = {}) {
    $installerDirectoryOverridden = $true
    $SbomPath = $CandidatePath
    $manifestAssets = @()
    . $review
    & $AfterInitial
    . $finish
    return $manifestAssets
}

$fixture = [IO.Directory]::CreateTempSubdirectory('parux-private-fixture-sbom-observation-')
$script:passCount = 0
$script:failureCount = 0
function Check-Case([string]$Name, [scriptblock]$Test) {
    try { & $Test; $script:passCount++; Write-Host "PASS $Name" }
    catch { $script:failureCount++; Write-Host "FAIL ${Name}: $($_.Exception.Message)" }
}
function Expect-Refusal([scriptblock]$Operation) {
    try { $null = & $Operation } catch { return }
    throw 'The optional SBOM was incorrectly accepted.'
}
try {
    $path = Join-Path $fixture.FullName 'SBOM.windows.cyclonedx.json'
    $safe = '{"bomFormat":"CycloneDX","specVersion":"1.5","components":[]}'
    Check-Case 'optional omission has no asset' {
        if (@(Invoke-SbomPipeline '').Count -ne 0) { throw 'No-SBOM mode emitted content.' }
    }
    Check-Case 'ordinary JSON exactly matches manifest bytes' {
        [IO.File]::WriteAllText($path,$safe)
        $rows = @(Invoke-SbomPipeline $path)
        $bytes = [IO.File]::ReadAllBytes($path)
        if ($rows.Count -ne 1 -or $rows[0].sizeBytes -ne $bytes.Length -or
            $rows[0].fileName -cne [IO.Path]::GetFileName($path) -or
            $rows[0].sha256 -cne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()) {
            throw 'The parsed CycloneDX row did not retain the exact observed bytes.'
        }
    }
    Check-Case 'UTF-8 BOM is retained in the byte identity' {
        [IO.File]::WriteAllText($path,$safe,[Text.UTF8Encoding]::new($true))
        $rows = @(Invoke-SbomPipeline $path)
        if ($rows.Count -ne 1 -or $rows[0].sizeBytes -ne $safe.Length + 3 -or
            $rows[0].sha256 -cne (Get-CanonicalHash $path)) { throw 'A supported SBOM prefix was not hashed.' }
    }
    Check-Case 'same-length timestamp-restored replacement after parse refuses' {
        [IO.File]::WriteAllText($path,$safe)
        $stamp = [IO.File]::GetLastWriteTimeUtc($path)
        Expect-Refusal {
            Invoke-SbomPipeline $path {
                [IO.File]::WriteAllText($path,$safe.Replace('1.5','1.6'))
                [IO.File]::SetLastWriteTimeUtc($path,$stamp)
            }
        }
        if ([IO.File]::ReadAllText($path) -cne $safe.Replace('1.5','1.6')) { throw 'Observed input was modified by the verifier.' }
    }
    Check-Case 'removed after parse refuses' {
        [IO.File]::WriteAllText($path,$safe)
        Expect-Refusal { Invoke-SbomPipeline $path { [IO.File]::Delete($path) } }
    }
    Check-Case 'case-aliased and duplicate identity refuse' {
        foreach ($inputJson in @(
            $safe.Replace('"bomFormat":','"BomFormat":'),
            $safe.Replace('"specVersion":"1.5"','"specVersion":"1.5","specVersion":"1.6"'))) {
            [IO.File]::WriteAllText($path,$inputJson)
            Expect-Refusal { Invoke-SbomPipeline $path }
        }
    }
    Check-Case 'array root and non-string spec refuse' {
        foreach ($inputJson in @(('[' + $safe + ']'), $safe.Replace('"1.5"','1.5'))) {
            [IO.File]::WriteAllText($path,$inputJson)
            Expect-Refusal { Invoke-SbomPipeline $path }
        }
    }
    Check-Case 'invalid UTF-8 comments and empty refuse' {
        foreach ($inputJson in @('',('/* comment */' + $safe))) {
            [IO.File]::WriteAllText($path,$inputJson)
            Expect-Refusal { Invoke-SbomPipeline $path }
        }
        $bytes = [Text.Encoding]::UTF8.GetBytes($safe.Replace('1.5','X.5'))
        $bytes[[Array]::IndexOf($bytes,[byte]88)] = [byte]255
        [IO.File]::WriteAllBytes($path,$bytes)
        Expect-Refusal { Invoke-SbomPipeline $path }
    }
    Check-Case 'bounded local snapshot refuses above 16 MiB' {
        $held = [IO.File]::Open($path,[IO.FileMode]::Create)
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes($safe)
            $held.Write($bytes,0,$bytes.Length)
            $held.SetLength(16MB + 1)
        } finally { $held.Dispose() }
        Expect-Refusal { Invoke-SbomPipeline $path }
    }
} finally { $fixture.Delete($true) }
Write-Host "$script:passCount PASS; $script:failureCount FAIL (no native package steps)"
if ($script:failureCount) { exit 1 }
