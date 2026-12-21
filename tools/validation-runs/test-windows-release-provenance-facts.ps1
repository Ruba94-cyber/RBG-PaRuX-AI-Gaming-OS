# Runs only the provenance section of the release verifier, with inert byte fixtures.
# No signed verifier, package extraction, installation, or release publication is invoked.
[CmdletBinding()]
param([string]$Verifier = (Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'scripts/verify-release-assets.ps1'))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$tokens = $null; $parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Verifier, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -ne 0) { throw 'The release verifier did not parse.' }
$items = @($ast.EndBlock.Statements)
. (Join-Path (Split-Path $Verifier -Parent) 'pre-signing-receipt.ps1')
$byteHelpers = @('Read-WindowsReleaseAssetBytes', 'Assert-WindowsSignedReleaseByteJoin')
foreach ($definition in $items | Where-Object {
    $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -cin $byteHelpers
}) { . ([scriptblock]::Create($definition.Extent.Text)) }
$maximumSignedWindowsEnvelopeBytes = 128KB

$begin = @($items | Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -ceq 'Get-CanonicalHash' })
$end = @($items | Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -ceq 'Test-EmbeddedCommit' })
if ($begin.Count -ne 1 -or $end.Count -ne 1) { throw 'The verifier provenance section no longer has the expected boundaries.' }
$offset = $begin[0].Extent.StartOffset
$body = [scriptblock]::Create($ast.Extent.Text.Substring($offset, $end[0].Extent.StartOffset - $offset))

$root = Join-Path ([IO.Path]::GetTempPath()) ('parux-release-provenance-facts-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
$msi = Join-Path $root 'candidate.msi'
$envelope = Join-Path $root 'envelope.json'
$provenancePath = Join-Path $root 'receipt.json'
$payloadRoot = Join-Path $root 'neutral-payload'
$Version = '1.9.4'
$SourceCommit = '0123456789abcdef0123456789abcdef01234567'
$counts = @{ Pass = 0; Fail = 0 }

function New-ProvenanceFixture {
    $payload = @('PaRuX.exe', 'PaRuX.Server/PaRuX.Server.exe', 'Cli/parux.exe', 'UpdateHelper/PaRuX.UpdateHelper.exe', 'empty.fixture')
    return [ordered]@{
        schemaVersion = 1
        repository = 'Ruba94-cyber/PaRuX-AI-Gaming-OS'
        version = $Version
        sourceCommit = $SourceCommit
        signingVerification = 'rsa-sha256-self-verified'
        buildMode = 'release'
        sourceTreeClean = $true
        payloadFiles = @($payload | ForEach-Object {
            $file = Get-Item -LiteralPath (Join-Path $payloadRoot $_)
            [ordered]@{ path = $_; sizeBytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant() }
        })
        artifacts = @(@($msi, $envelope) | ForEach-Object {
            [ordered]@{
                fileName = [IO.Path]::GetFileName($_)
                sizeBytes = (Get-Item -LiteralPath $_).Length
                sha256 = (Get-FileHash -LiteralPath $_).Hash.ToLowerInvariant()
            }
        })
    }
}

function Check([string]$Label, [bool]$Expected, [scriptblock]$Change, [switch]$VerifyTree, [switch]$VerifyRedist, [string]$ExpectedError = '') {
    $data = New-ProvenanceFixture
    & $Change $data
    $json = ConvertTo-Json -InputObject $data -Depth 6
    if ($Label -ceq 'root wrapper array') { $json = '[' + $json + ']' }
    [IO.File]::WriteAllText($provenancePath, $json, [Text.UTF8Encoding]::new($false))
    $ok = $false
    $errorMessage = ''
    try {
        # Dot-source only the bounded AST slice, not the native entrypoint.
        . $body
        $ok = ($manifestAssets.Count -eq 2 -and $expectedPayload.Count -eq 5)
        if ($VerifyTree -or $VerifyRedist) {
            $ok = $false
            $tree = Get-TreeHashes $payloadRoot
            if ($VerifyRedist) { $tree = Split-AndAssertRedistPayload $tree }
            Assert-TreeMatchesProvenance $tree 'Inert expected payload'
            $ok = $true
        }
    }
    catch { $errorMessage = $_.Exception.Message }
    if ($ok -eq $Expected -and ($ExpectedError.Length -eq 0 -or $errorMessage -like "*$ExpectedError*")) {
        $counts.Pass++
        Write-Host "PASS $Label"
    } else {
        $counts.Fail++
        Write-Host "FAIL $Label"
    }
}

try {
    [IO.File]::WriteAllBytes($msi, [byte[]](1, 2, 3, 4, 5, 6))
    [IO.File]::WriteAllBytes($envelope, [byte[]](7, 8, 9))
    # This fixture records independent inert bytes as though returned by the
    # already-completed verifier. Provenance mutations cannot alter this input.
    $signedWindowsReceipt = [pscustomobject]@{
        MsiSizeBytes = (Get-Item -LiteralPath $msi).Length
        MsiSha256 = (Get-FileHash -LiteralPath $msi).Hash.ToLowerInvariant()
        EnvelopeSha256 = (Get-FileHash -LiteralPath $envelope).Hash.ToLowerInvariant()
    }

    foreach ($path in @('PaRuX.exe', 'PaRuX.Server/PaRuX.Server.exe', 'Cli/parux.exe', 'UpdateHelper/PaRuX.UpdateHelper.exe', 'empty.fixture')) {
        $file = Join-Path $payloadRoot $path
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $file)
        $bytes = if ($path -eq 'empty.fixture') { [byte[]]@() } else { [Text.Encoding]::UTF8.GetBytes($path) }
        # The fixture tree is never interpreted as an application or MSI.
        if ($null -eq $bytes) { $bytes = [byte[]]@() }
        [IO.File]::WriteAllBytes($file, $bytes)
    }
    Check 'canonical typed object' $true {}
    Check 'compatible extensions' $true { param($d) $d.note = 'fixture'; $d.artifacts[0].kind = 'windows-msi'; $d.payloadFiles[0].annotation = 'fixture' }
    Check 'explicit dirty source' $false { param($d) $d.sourceTreeClean = $false }
    Check 'clean Boolean absent' $false { param($d) $d.Remove('sourceTreeClean') }
    Check 'clean Boolean untyped string' $false { param($d) $d.sourceTreeClean = 'true' }
    Check 'clean Boolean replaced by number' $false { param($d) $d.sourceTreeClean = 1 }
    Check 'clean Boolean case alias' $false { param($d) $d.Remove('sourceTreeClean'); $d['SourceTreeClean'] = $true }
    Check 'schema untyped string' $false { param($d) $d.schemaVersion = '1' }
    Check 'schema Boolean' $false { param($d) $d.schemaVersion = $true }
    Check 'schema fractional matching after cast' $false { param($d) $d.schemaVersion = 1.25 }
    Check 'schema case alias' $false { param($d) $d.Remove('schemaVersion'); $d['SchemaVersion'] = 1 }
    Check 'version singleton array' $false { param($d) $d.version = @($Version) }
    Check 'known wrong revision' $false { param($d) $d.sourceCommit = 'a' * 40 }
    Check 'build mode alias' $false { param($d) $d.Remove('buildMode'); $d['BuildMode'] = 'release' }
    Check 'root wrapper array' $false {}
    Check 'missing artifacts' $false { param($d) $d.Remove('artifacts') }
    Check 'duplicate exact artifact' $false { param($d) $d.artifacts += $d.artifacts[0] }
    Check 'same exact artifacts in reverse order' $true {
        param($d) $d.artifacts = @($d.artifacts[1], $d.artifacts[0])
    }
    Check 'additional unrelated artifact' $false {
        param($d) $d.artifacts += [ordered]@{ fileName = 'extra.fixture'; sizeBytes = 4; sha256 = 'a' * 64 }
    } -ExpectedError 'only the MSI and its signed envelope'
    Check 'additional case alias of the MSI' $false {
        param($d) $d.artifacts += [ordered]@{
            fileName = $d.artifacts[0].fileName.ToUpperInvariant()
            sizeBytes = $d.artifacts[0].sizeBytes
            sha256 = $d.artifacts[0].sha256
        }
    } -ExpectedError 'only the MSI and its signed envelope'
    Check 'artifact numeric text' $false { param($d) $d.artifacts[0].sizeBytes = '6' }
    Check 'artifact rounded fraction' $false { param($d) $d.artifacts[0].sizeBytes = 6.1 }
    Check 'artifact floating integer' $false { param($d) $d.artifacts[0].sizeBytes = 6.0 }
    Check 'artifact exact name alias' $false { param($d) $x = $d.artifacts[0].fileName; $d.artifacts[0].Remove('fileName'); $d.artifacts[0]['FileName'] = $x }
    Check 'artifact exact size alias' $false { param($d) $d.artifacts[0].Remove('sizeBytes'); $d.artifacts[0]['SizeBytes'] = 6 }
    Check 'artifact singleton hash array' $false { param($d) $d.artifacts[0].sha256 = @($d.artifacts[0].sha256) }
    Check 'artifact known hash mismatch' $false { param($d) $d.artifacts[0].sha256 = 'a' * 64 }
    $priorMsiFixture = [IO.File]::ReadAllBytes($msi)
    try {
        # The producer provenance is freshly consistent with the currently
        # selected neutral file, but the prior verifier observed different bytes.
        [IO.File]::WriteAllBytes($msi, [byte[]](6, 5, 4, 3, 2, 1))
        Check 'fresh provenance cannot substitute different verifier bytes' $false {} -ExpectedError 'do not match the signed verifier receipt'
    } finally { [IO.File]::WriteAllBytes($msi, $priorMsiFixture) }

    Check 'payload key alias' $false { param($d) $x = $d.payloadFiles[0].path; $d.payloadFiles[0].Remove('path'); $d.payloadFiles[0]['Path'] = $x }
    Check 'payload false hash type' $false { param($d) $d.payloadFiles[0].sha256 = $true }
    Check 'payload uppercase digest' $false { param($d) $d.payloadFiles[0].sha256 = 'A' * 64 }
    Check 'payload existing case-colliding paths' $false { param($d) $d.payloadFiles += [ordered]@{ path = 'parux.EXE'; sizeBytes = 9; sha256 = 'a' * 64 } }
    Check 'exact tree with an empty ordinary file' $true {} -VerifyTree
    Check 'matching hash but contradictory size' $false { param($d) $d.payloadFiles[0].sizeBytes++ } -VerifyTree -ExpectedError 'size mismatch PaRuX.exe'
    Check 'matching size but contradictory hash' $false { param($d) $d.payloadFiles[0].sha256 = 'a' * 64 } -VerifyTree -ExpectedError 'hash mismatch PaRuX.exe'
    Check 'payload size absent' $false { param($d) $d.payloadFiles[0].Remove('sizeBytes') }
    Check 'payload noncanonical size key' $false { param($d) $d.payloadFiles[0].Remove('sizeBytes'); $d.payloadFiles[0]['SizeBytes'] = 9 }
    Check 'payload size negative' $false { param($d) $d.payloadFiles[0].sizeBytes = -1 }
    Check 'payload size Boolean' $false { param($d) $d.payloadFiles[0].sizeBytes = $true }
    Check 'payload size numeric string' $false { param($d) $d.payloadFiles[0].sizeBytes = '9' }
    Check 'payload size floating' $false { param($d) $d.payloadFiles[0].sizeBytes = 9.0 }
    Check 'payload size large integer retained at preflight' $true { param($d) $d.payloadFiles[0].sizeBytes = 2147483648L }
    Check 'missing primary entry' $false { param($d) $d.payloadFiles = @($d.payloadFiles[1], $d.payloadFiles[2], $d.payloadFiles[3]) }
    $hidden = Join-Path $payloadRoot '.hidden-fixture'
    [IO.File]::WriteAllText($hidden, 'neutral bytes')
    if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
        [IO.File]::SetAttributes($hidden, [IO.FileAttributes]::Hidden)
    }
    try {
        Check 'unexpected hidden payload is not skipped' $false {} -VerifyTree -ExpectedError 'unexpected .hidden-fixture'
        Check 'declared hidden payload is measured' $true {
            param($d)
            $d.payloadFiles += [ordered]@{
                path = '.hidden-fixture'; sizeBytes = (Get-Item -LiteralPath $hidden -Force).Length
                sha256 = (Get-FileHash -LiteralPath $hidden).Hash.ToLowerInvariant()
            }
        } -VerifyTree
    } finally { Remove-Item -LiteralPath $hidden -Force }

    # The ordinary fixture file uses its parent's exact bytes. Do not
    # substitute a symlink for that file even when the hash would match.
    foreach ($directoryLink in @($false,$true)) {
        $linked = if ($directoryLink) { Join-Path $payloadRoot 'linked-dir' } else { Join-Path $payloadRoot 'linked.fixture' }
        $target = if ($directoryLink) { Join-Path $payloadRoot 'Cli' } else { Join-Path $payloadRoot 'empty.fixture' }
        try { $null = New-Item -ItemType SymbolicLink -Path $linked -Target $target -ErrorAction Stop }
        catch { Write-Host 'SKIP local symbolic link fixture (links unavailable)'; continue }
        try {
            Check "linked payload entry (directory=$directoryLink)" $false {
                param($d)
                if (-not $directoryLink) {
                    $d.payloadFiles += [ordered]@{ path = 'linked.fixture'; sizeBytes = 0
                        sha256 = (Get-FileHash -LiteralPath $target).Hash.ToLowerInvariant() }
                }
            } -VerifyTree -ExpectedError 'linked or unavailable entry'
        } finally { Remove-Item -LiteralPath $linked -Force }
    }

    # Metadata-only shim for deferred statuses. It does not recall data or
    # configure a provider. The actual file remains an ordinary local fixture.
    function Get-ChildItem {
        [CmdletBinding()]
        param([string]$LiteralPath, [switch]$Force, [switch]$Recurse, [switch]$File)
        foreach ($entry in Microsoft.PowerShell.Management\Get-ChildItem @PSBoundParameters) {
            if ($entry.Name -ceq 'empty.fixture') {
                [pscustomobject]@{ FullName = $entry.FullName; PSIsContainer = $false
                    Attributes = ([int]$entry.Attributes) -bor $deferredFixtureFlag }
            } else { $entry }
        }
    }
    try {
        foreach ($deferredFixtureFlag in @(0x1000, 0x40000, 0x400000)) {
            Check "deferred payload flag $deferredFixtureFlag" $false {} -VerifyTree -ExpectedError 'linked or unavailable entry'
        }
    } finally { Remove-Item Function:Get-ChildItem }

    # A Windows-equivalent competing spelling must not overwrite one row
    # on providers that can hold both files. Test it only where distinct.
    $alias = Join-Path $payloadRoot 'parux.EXE'
    if (-not (Test-Path -LiteralPath $alias)) {
        [IO.File]::Copy((Join-Path $payloadRoot 'PaRuX.exe'), $alias)
        try { Check 'Windows-equivalent file spellings' $false {} -VerifyTree -ExpectedError 'Windows-equivalent paths' }
        finally { Remove-Item -LiteralPath $alias }
    }
    $fakeLock = Join-Path $root 'packaging/redist-installers.lock.json'
    $fakeHelper = Join-Path $root 'scripts/redist/Invoke-PaRuXRedist.ps1'
    $redist = Join-Path $payloadRoot 'Redist'
    foreach ($directory in @((Split-Path -Parent $fakeLock), (Split-Path -Parent $fakeHelper), $redist)) {
        $null = New-Item -ItemType Directory -Force -Path $directory
    }
    # Empty independent lock plus a neutral repository helper fixture, never executed.
    [IO.File]::WriteAllText($fakeLock, '{"components":[]}')
    [IO.File]::WriteAllText($fakeHelper, 'neutral nonexecuted fixture')
    Copy-Item -LiteralPath $fakeLock, $fakeHelper -Destination $redist
    Check 'Redist stays independently hash-verified and separate from the core tree' $true {} -VerifyRedist
    [IO.File]::WriteAllText((Join-Path $redist 'Invoke-PaRuXRedist.ps1'), 'different neutral fixture')
    Check 'Redist independent hash mismatch remains rejected' $false {} -VerifyRedist -ExpectedError 'hash mismatch Redist/Invoke-PaRuXRedist.ps1'

}
finally { Remove-Item -LiteralPath $root -Recurse -Force }

Write-Host "PASS $($counts.Pass); FAIL $($counts.Fail)"
if ($counts.Fail -ne 0) { throw 'Windows release provenance fixture checks failed.' }
