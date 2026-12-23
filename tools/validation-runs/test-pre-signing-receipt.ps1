[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$subjects = @('scripts/build-msi.ps1', 'scripts/build-corporate-lite.ps1',
    'scripts/build-corporate-app-shell.ps1', 'scripts/pre-signing-receipt.ps1',
    'tools/validation-runs/verify-main-local.ps1')
foreach ($item in $subjects) {
    $tokens = $errors = $null
    $null = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root $item),
        [ref]$tokens, [ref]$errors)
    if (@($errors).Count -ne 0) { throw "PowerShell parse errors in ${item}: $errors" }
}
. (Join-Path $root 'scripts/pre-signing-receipt.ps1')

$zipBuilder = [IO.File]::ReadAllText((Join-Path $root 'scripts/build-corporate-lite.ps1'))
$msiBuilder = [IO.File]::ReadAllText((Join-Path $root 'scripts/build-msi.ps1'))
$zipOpen = $zipBuilder.IndexOf('Open-PaRuXUnsignedCandidateOutput -Path $zipPath', [StringComparison]::Ordinal)
$zipLegacyDelete = $zipBuilder.IndexOf('if (Test-Path $zipPath) { Remove-Item $zipPath -Force }', [StringComparison]::Ordinal)
$zipAdmit = $zipBuilder.IndexOf("Get-PaRuXResidentCandidateFile -ArtifactPath `$zipPath -Extension '.zip'", [StringComparison]::Ordinal)
$zipHash = $zipBuilder.IndexOf('Get-FileHash -LiteralPath $zipPath -Algorithm SHA256', [StringComparison]::Ordinal)
$msiAdmit = $msiBuilder.IndexOf("Get-PaRuXResidentCandidateFile -ArtifactPath `$msi.FullName -Extension '.msi'", [StringComparison]::Ordinal)
$msiHash = $msiBuilder.IndexOf('Get-FileHash -Algorithm SHA256 -LiteralPath $msi.FullName', [StringComparison]::Ordinal)
if ($zipOpen -lt 0 -or $zipLegacyDelete -le $zipOpen -or $zipAdmit -le $zipLegacyDelete -or $zipHash -le $zipAdmit -or
    $msiAdmit -lt 0 -or $msiHash -le $msiAdmit -or
    -not $zipBuilder.Contains('if ($unsignedCandidate) { Write-PaRuXUnsignedCandidateChecksum -Path $checksumPath') -or
    -not $msiBuilder.Contains('if ($unsignedCandidate) { Write-PaRuXUnsignedCandidateChecksum -Path $hashFile')) {
    throw 'Both unsigned builder checksum paths and the Corporate ZIP must use the exclusive output or admission guard.'
}

$validationPath = Join-Path $root 'tools/validation-runs/verify-main-local.ps1'
$tokens = $errors = $null
$validationAst = [System.Management.Automation.Language.Parser]::ParseFile($validationPath, [ref]$tokens, [ref]$errors)
$exactCalls = @($validationAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -eq 'Assert-PaRuXCandidateSource'
}, $true))
$validated = $validationAst.Extent.Text.IndexOf('$results.exactSourceVerified = $true', [StringComparison]::Ordinal)
# Extra early checks are welcome; the first must precede any build and the last must precede the marker.
if ($exactCalls.Count -lt 2 -or $validated -lt 0 -or
    $exactCalls[0].Extent.StartOffset -ge $validationAst.Extent.Text.IndexOf("Invoke-Checked 'Restore server tests'") -or
    $exactCalls[-1].Extent.StartOffset -le $validationAst.Extent.Text.LastIndexOf('Invoke-VerifiedSuite', $validated, [StringComparison]::Ordinal) -or
    $exactCalls[-1].Extent.EndOffset -ge $validated) {
    throw 'The Windows validation marker is not guarded before the build and immediately before acceptance.'
}

function Assert-ThrowsLike([scriptblock]$Action, [string]$Expected) {
    try { & $Action } catch {
        if ($_.Exception.Message -like $Expected) { return }
        throw
    }
    throw "Expected fixture failure: $Expected"
}

$fixture = Join-Path ([IO.Path]::GetTempPath()) ('parux-pre-sign-fixture-' + [Guid]::NewGuid().ToString('N'))
$gitRepo = Join-Path $fixture 'repo'
try {
    New-Item -ItemType Directory -Path $gitRepo -Force | Out-Null
    & git -C $gitRepo init -q
    if ($LASTEXITCODE -ne 0) { throw 'Fixture git init failed.' }
    $tracked = Join-Path $gitRepo 'source.txt'
    [IO.File]::WriteAllText($tracked, 'fixture commit')
    & git -C $gitRepo add -- source.txt
    if ($LASTEXITCODE -ne 0) { throw 'Fixture git add failed.' }
    & git -C $gitRepo -c user.email=fixture@example.invalid -c user.name=Fixture -c commit.gpgsign=false commit -qm fixture
    if ($LASTEXITCODE -ne 0) { throw 'Fixture git commit failed.' }
    $commit = & git -C $gitRepo rev-parse HEAD
    Assert-PaRuXCandidateSource -RepoRoot $gitRepo -ExpectedCommit $commit
    Assert-ThrowsLike { Assert-PaRuXCandidateSource -RepoRoot $gitRepo -ExpectedCommit ('0' * 40) } '*exact Git HEAD*'
    Assert-ThrowsLike { Assert-PaRuXCandidateSource -RepoRoot $gitRepo -ExpectedCommit 'abbrev' } '*40-hex source commit*'
    [IO.File]::AppendAllText($tracked, 'dirty')
    Assert-ThrowsLike { Assert-PaRuXCandidateSource -RepoRoot $gitRepo -ExpectedCommit $commit } '*clean tracked*'
    [IO.File]::WriteAllText($tracked, 'fixture commit')
    $untracked = Join-Path $gitRepo 'untracked.txt'
    [IO.File]::WriteAllText($untracked, 'untracked')
    Assert-ThrowsLike { Assert-PaRuXCandidateSource -RepoRoot $gitRepo -ExpectedCommit $commit } '*clean tracked*'
    Remove-Item -LiteralPath $untracked
    Assert-PaRuXCandidateSource -RepoRoot $gitRepo -ExpectedCommit $commit

    $lateZip = Join-Path $fixture 'late-existing.zip'
    [IO.File]::WriteAllText($lateZip, 'previous candidate bytes')
    $collision = $false
    try { (Open-PaRuXUnsignedCandidateOutput -Path $lateZip).Dispose() }
    catch [IO.IOException] { $collision = $true }
    if (-not $collision -or [IO.File]::ReadAllText($lateZip) -cne 'previous candidate bytes') {
        throw 'Exclusive candidate creation removed or replaced late-existing ZIP bytes.'
    }
    $newZip = Join-Path $fixture 'new-candidate.zip'
    $synthetic = Open-PaRuXUnsignedCandidateOutput -Path $newZip
    try { $synthetic.WriteByte(42) } finally { $synthetic.Dispose() }
    if ([IO.File]::ReadAllBytes($newZip).Length -ne 1 -or [IO.File]::ReadAllBytes($newZip)[0] -ne 42) {
        throw 'Exclusive candidate creation failed for an empty slot.'
    }
    $checksum = Join-Path $fixture 'new-candidate.sha256.txt'
    $line = ('a' * 64) + '  new-candidate.zip'
    Write-PaRuXUnsignedCandidateChecksum -Path $checksum -Line $line
    $collision = $false
    try { Write-PaRuXUnsignedCandidateChecksum -Path $checksum -Line 'wrong' }
    catch [IO.IOException] { $collision = $true }
    if (-not $collision -or [IO.File]::ReadAllText($checksum) -cne $line + [Environment]::NewLine) {
        throw 'Exclusive checksum output was replaced or did not preserve the ASCII checksum format.'
    }
    Write-Host 'Unsigned ZIP and checksum fixtures refused late collisions and kept the existing bytes.'

    $unexpectedPasses = @()
    foreach ($mask in @('assume-unchanged', 'skip-worktree')) {
        & git -C $gitRepo update-index "--$mask" -- source.txt
        if ($LASTEXITCODE -ne 0) { throw 'Fixture could not mask its tracked file.' }
        try {
            foreach ($changed in @($false, $true)) {
                if ($changed) { [IO.File]::AppendAllText($tracked, 'hidden change') }
                if (@(& git -C $gitRepo status --porcelain=v1).Count -ne 0 -or $LASTEXITCODE -ne 0) {
                    throw 'Fixture no longer demonstrates a clean-looking masked path.'
                }
                try { Assert-PaRuXCandidateSource -RepoRoot $gitRepo -ExpectedCommit $commit }
                catch {
                    if ($_.Exception.Message -notlike '*refuses assumed-unchanged or skipped tracked files*') { throw }
                    continue
                }
                $unexpectedPasses += "$mask/$changed"
            }
        } finally {
            & git -C $gitRepo update-index "--no-$mask" -- source.txt
            if ($LASTEXITCODE -ne 0) { throw 'Fixture could not clear its tracked mask.' }
            [IO.File]::WriteAllText($tracked, 'fixture commit')
        }
        Assert-PaRuXCandidateSource -RepoRoot $gitRepo -ExpectedCommit $commit
    }
    if ($unexpectedPasses.Count -ne 0) {
        throw ('Masked source fixtures incorrectly passed: ' + ($unexpectedPasses -join ', '))
    }

    foreach ($kind in ('windows-msi', 'corporate-portable')) {
        $extension = if ($kind -eq 'windows-msi') { '.msi' } else { '.zip' }
        $file = Join-Path $fixture ('inert-test' + $extension)
        [IO.File]::WriteAllText($file, "Not a real distribution: $kind")
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        $otherHash = '0' * 64
        $sidecar = $file + '.pre-signing-receipt.json'
        Assert-ThrowsLike {
            Write-PaRuXPreSigningReceipt -Kind $kind -ArtifactPath $file -SourceCommit $commit -ExpectedHash $otherHash
        } '*changed after the build*'
        if (Test-Path -LiteralPath $sidecar) { throw 'Changed bytes produced a receipt.' }
        Write-PaRuXPreSigningReceipt -Kind $kind -ArtifactPath $file -SourceCommit $commit -ExpectedHash $hash
        $utf8 = [IO.File]::ReadAllText($sidecar)
        $result = $utf8 | ConvertFrom-Json
        if ($result.schemaVersion -ne 1 -or $result.kind -cne $kind -or $result.sha256 -cne $hash -or
            $result.sourceCommit -cne $commit -or $result.fileName -cne [IO.Path]::GetFileName($file) -or
            $result.sizeBytes -ne (Get-Item -LiteralPath $file).Length -or @($result.PSObject.Properties).Count -ne 6) {
            throw 'Fixture receipt does not match the inventory tuple.'
        }
        Assert-ThrowsLike {
            Write-PaRuXPreSigningReceipt -Kind $kind -ArtifactPath $file -SourceCommit $commit -ExpectedHash $hash
        } '*refusing to replace*'
        if ([IO.File]::ReadAllText($sidecar) -cne $utf8) { throw 'Existing receipt was altered.' }
    }
    Assert-ThrowsLike {
        Write-PaRuXPreSigningReceipt -Kind 'windows-msi' -ArtifactPath $file -SourceCommit $commit -ExpectedHash $hash
    } '*expected distribution*'
    # Only ordinary local synthetic bytes are used. Override metadata, not
    # filesystem treatment, so even the exact parent cannot hydrate anything.
    $boundary = [IO.Directory]::CreateDirectory((Join-Path $fixture 'candidate-boundary')).FullName
    $nested = [IO.Directory]::CreateDirectory((Join-Path $boundary 'nested')).FullName
    $isolated = Join-Path $nested 'synthetic.msi'
    [IO.File]::WriteAllText($isolated, 'neutral synthetic MSI bytes')
    $isolatedHash = (Get-FileHash -LiteralPath $isolated -Algorithm SHA256).Hash.ToLowerInvariant()
    $isolatedReceipt = $isolated + '.pre-signing-receipt.json'

    function Test-RefusedCandidateMetadata([string]$flaggedPath, [int]$mask, [bool]$ancestor) {
        $observed = [Collections.Generic.List[string]]::new()
        function Get-Item {
            [CmdletBinding()]
            param([string]$LiteralPath, [switch]$Force)
            $observed.Add($LiteralPath)
            $item = Microsoft.PowerShell.Management\Get-Item @PSBoundParameters
            if ($LiteralPath -ceq $flaggedPath) {
                $values = [int]$item.Attributes -bor $mask
                $item | Add-Member -MemberType NoteProperty -Name Attributes -Value $values -Force
            }
            return $item
        }
        try {
            Write-PaRuXPreSigningReceipt -Kind 'windows-msi' -ArtifactPath $isolated -SourceCommit $commit -ExpectedHash $isolatedHash
            return $false
        } catch {
            $message = if ($ancestor) { '*linked, unavailable or non-directory ancestor*' }
                else { '*artifact is linked or unavailable*' }
            if ($_.Exception.Message -notlike $message) { throw }
            if ($ancestor -and ($observed.Contains($nested) -or $observed.Contains($isolated))) {
                throw 'Deferred or linked ancestor was traversed.'
            }
            if (Test-Path -LiteralPath $isolatedReceipt) { throw 'Refused metadata left a receipt.' }
            return $true
        } finally {
            if (Test-Path -LiteralPath $isolatedReceipt) { Remove-Item -LiteralPath $isolatedReceipt -Force }
        }
    }

    $metadataPasses = 0
    foreach ($attribute in @(0x1000, 0x40000, 0x400000)) {
        if (Test-RefusedCandidateMetadata $isolated $attribute $false) { $metadataPasses++ }
        if (Test-RefusedCandidateMetadata $boundary $attribute $true) { $metadataPasses++ }
    }
    if (Test-RefusedCandidateMetadata $boundary 0x400 $true) { $metadataPasses++ }
    Write-Host "Metadata preflight: $metadataPasses/7 fixture checks passed."
    if ($metadataPasses -ne 7) { throw 'Unsigned receipt metadata fixtures incorrectly admitted an unavailable candidate.' }
    Write-PaRuXPreSigningReceipt -Kind 'windows-msi' -ArtifactPath $isolated -SourceCommit $commit -ExpectedHash $isolatedHash
    if (-not (Test-Path -LiteralPath $isolatedReceipt)) { throw 'Resident candidate receipt was not created.' }
    if (@(Get-ChildItem -LiteralPath $fixture -File -Filter '*.tmp').Count -ne 0) { throw 'Temporary receipt residue.' }
    Write-Host 'PASS: five PowerShell ASTs, exact validation wiring, clean, dirty and four masked Git fixtures, receipt metadata and no-overwrite behavior.'
} finally {
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
