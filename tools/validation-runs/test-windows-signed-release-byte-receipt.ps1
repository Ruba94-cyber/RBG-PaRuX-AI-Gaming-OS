# Test exact release-verifier receipt consumers over neutral synthetic bytes.
# No signed verifier, keys, installer, signing or native execution.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scriptRoot = Join-Path $PSScriptRoot '../../scripts'
. (Join-Path $scriptRoot 'pre-signing-receipt.ps1')
$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $scriptRoot 'verify-release-assets.ps1'),
    [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'Release verifier did not parse.' }
$helpers = @('Read-WindowsSignedUpdateReceipt','Read-WindowsReleaseAssetBytes',
    'Assert-WindowsReleaseAssetObservation','Assert-WindowsSignedReleaseByteJoin')
foreach ($definition in $ast.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -cin $helpers
}) { . ([scriptblock]::Create($definition.Extent.Text)) }

$source = $ast.Extent.Text
$invocation = $source.IndexOf('--format json)', [StringComparison]::Ordinal)
$consumed = $source.IndexOf('Read-WindowsSignedUpdateReceipt $signedWindowsLines $Version $SourceCommit', [StringComparison]::Ordinal)
$joined = $source.IndexOf('Assert-WindowsSignedReleaseByteJoin $signedWindowsReceipt $windowsMsi $windowsEnvelope', [StringComparison]::Ordinal)
$extraction = $source.IndexOf('Start-Process -FilePath $msiexec.Source', [StringComparison]::Ordinal)
$finalRead = $source.IndexOf('Assert-WindowsSignedReleaseByteJoin $signedWindowsReceipt (Read-WindowsReleaseAssetBytes', [StringComparison]::Ordinal)
$publish = $source.IndexOf('Write-ReleaseCandidateManifest -Destination $ManifestOutput', [StringComparison]::Ordinal)
if (!($invocation -ge 0 -and $consumed -gt $invocation -and $joined -gt $consumed -and
      $extraction -gt $joined -and $finalRead -gt $extraction -and $publish -gt $finalRead)) {
    throw 'The verified byte receipt must bind the existing extraction and local manifest/report boundary.'
}
$beforeExtract = $source.Substring($joined, $extraction - $joined)
if (!$beforeExtract.Contains("Assert-WindowsReleaseAssetObservation `$msi '.msi' `$windowsMsi") -or
    !$beforeExtract.Contains("Assert-WindowsReleaseAssetObservation `$envelope '.json' `$windowsEnvelope")) {
    throw 'The existing extraction must follow the selected asset observations.'
}

$version = '9.1.4'
$commit = 'a' * 40
$fixture = [IO.Directory]::CreateTempSubdirectory('parux-private-fixture-release-join-').FullName
$script:checks = 0
function Confirm-Refusal([scriptblock]$Operation) {
    $rejected = $false
    try { $null = & $Operation } catch { $rejected = $true }
    if (!$rejected) { throw "An ambiguous or changed release receipt was accepted after $script:checks controls." }
    $script:checks++
}
try {
    $msi = Join-Path $fixture 'fixture.msi'
    $envelope = Join-Path $fixture 'fixture.update.json'
    [IO.File]::WriteAllText($msi, 'dummy inert windows bytes A')
    [IO.File]::WriteAllText($envelope, 'dummy inert metadata row A')
    $msiBytes = Read-WindowsReleaseAssetBytes $msi '.msi'
    $envelopeBytes = Read-WindowsReleaseAssetBytes $envelope '.json' 128KB
    $json = [ordered]@{
        schemaVersion = 1; scope = 'signed update envelope and MSI byte identity only'
        status = 'PASS'; version = $version; sourceCommit = $commit
        envelopeSha256 = $envelopeBytes.Sha256; msiSha256 = $msiBytes.Sha256; msiSizeBytes = $msiBytes.SizeBytes
    } | ConvertTo-Json -Compress
    $proof = Read-WindowsSignedUpdateReceipt @('Ordinary build diagnostic.', $json) $version $commit
    Assert-WindowsSignedReleaseByteJoin $proof $msiBytes $envelopeBytes
    Assert-WindowsReleaseAssetObservation $msi '.msi' $msiBytes
    Assert-WindowsReleaseAssetObservation $envelope '.json' $envelopeBytes
    $checks++
    foreach ($case in @(
        $json.Replace('"schemaVersion":1','"schemaVersion":"1"'),
        $json.Replace('"schemaVersion":1','"schemaVersion":1,"schemaVersion":1'),
        $json.Replace('"schemaVersion":1','"schemaVersion":1,"SchemaVersion":1'),
        $json.Replace('"scope":','"Scope":'),
        $json.Replace('"PASS"','"FAIL"'),
        $json.Replace($version,'9.1.3'),
        $json.Replace($commit,('b' * 40)),
        $json.Replace('"msiSha256":','"hash":'),
        $json.Replace($msiBytes.Sha256,$msiBytes.Sha256.ToUpperInvariant()),
        $json.Replace(":$($msiBytes.SizeBytes)}",':0}'),
        $json.Replace(":$($msiBytes.SizeBytes)}",':4.0}'),
        $json.Replace(":$($msiBytes.SizeBytes)}",':9223372036854775808}'),
        ('[' + $json + ']'),
        ($json + ' ' + ('x' * 4097))
    )) {
        Confirm-Refusal { Read-WindowsSignedUpdateReceipt @($case) $version $commit }
    }
    Confirm-Refusal { Read-WindowsSignedUpdateReceipt @('PASS') $version $commit }
    Confirm-Refusal { Read-WindowsSignedUpdateReceipt @($json,$json) $version $commit }
    $msiNew = [IO.File]::ReadAllText($msi).Replace('A','B')
    [IO.File]::WriteAllText($msi, $msiNew)
    [IO.File]::SetLastWriteTimeUtc($msi, $msiBytes.LastWriteTimeUtc.AddMinutes(1))
    Confirm-Refusal { Assert-WindowsReleaseAssetObservation $msi '.msi' $msiBytes }
    Confirm-Refusal { Assert-WindowsSignedReleaseByteJoin $proof (Read-WindowsReleaseAssetBytes $msi '.msi') $envelopeBytes }
    [IO.File]::WriteAllText($envelope, [IO.File]::ReadAllText($envelope).Replace('A','B'))
    Confirm-Refusal { Assert-WindowsSignedReleaseByteJoin $proof $msiBytes (Read-WindowsReleaseAssetBytes $envelope '.json') }
    Confirm-Refusal { Read-WindowsReleaseAssetBytes $envelope '.json' 1 }
} finally { [IO.Directory]::Delete($fixture, $true) }
Write-Host "PASS $checks inert signed Windows receipt and exact byte-join checks. No signing or extraction."
