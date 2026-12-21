$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script = Join-Path $root 'scripts/test-msi.ps1'
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$null, [ref]$errors)
if ($errors.Count) { throw "MSI harness failed the parser: $errors" }
foreach ($name in @('Format-MsiUtc', 'Complete-MsiRunTime', 'New-MsiAcceptanceResult', 'Test-MsiDowngradeEvidence', 'Get-MsiHeldInputEvidence', 'Get-MsiInputEvidence', 'Assert-MsiMeasuredInput', 'Assert-MsiInputEvidence', 'Invoke-Msi', 'Invoke-CheckedMsi', 'ConvertTo-MsiProductVersion', 'Assert-MsiUpgradePair', 'Test-MsiAvailablePayloadMetadata', 'Assert-OrdinaryMsiPayloadParents', 'Invoke-MsiMissingCliRepair', 'New-MsiRepairObservation', 'Read-MsiInspectionPin', 'Get-PlainMsiInspectionFile', 'Assert-MsiInspectionInputsUnchanged', 'Invoke-MsiPinnedPairInspection')) {
    $function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if (-not $function) { throw "Expected evidence function not found: $name" }
    Invoke-Expression $function.Extent.Text
}

# Bound the reported clock interval without executing a package.
$start = [DateTime]::new(2026, 12, 6, 4, 29, 0, [DateTimeKind]::Utc)
if ((Format-MsiUtc $start "yyyyMMdd'T'HHmmss'Z'") -cne '20261206T042900Z' -or
    (Complete-MsiRunTime $start $start.AddSeconds(5)) -cne '2026-12-06T04:29:05Z') {
    throw 'The timestamps did not serialize as canonical UTC.'
}
$rejected = $false
try { Complete-MsiRunTime $start $start.AddTicks(-1) | Out-Null }
catch { $rejected = $_.Exception.Message -like '*clock moved backwards*' }
if (-not $rejected) { throw 'A backward clock could report an MSI pass.' }

# Compile the production adapter without calling any Windows APIs.
Add-Type -Path (Join-Path $PSScriptRoot 'msi-readonly-properties.cs')
$family = '{F69DACAC-90BA-435D-9990-872ACE68B543}'
$otherFamily = '{F69DACAC-90BA-435D-9990-872ACE68B544}'
$pair = Assert-MsiUpgradePair @('4.10.1', $family.ToLowerInvariant()) @('4.10.0', $family)
if ($pair.currentProductVersion -cne '4.10.1' -or $pair.previousProductVersion -cne '4.10.0' -or
    $pair.upgradeCode -cne $family.ToLowerInvariant()) {
    throw 'Valid product version or family comparison did not retain the observed metadata.'
}
if ((Assert-MsiUpgradePair @('4.10.0', $family) @('4.9.9', $family)).currentProductVersion -cne '4.10.0') {
    throw 'ProductVersion comparison used a nonnumeric ordering.'
}
foreach ($case in @(
    @{ C = @('4.10.0', $family); P = @('4.10.0', $family); Error = '*must be newer*' }
    @{ C = @('4.9.9', $family); P = @('4.10.0', $family); Error = '*must be newer*' }
    @{ C = @('4.10.0.1', $family); P = @('4.10.0', $family); Error = '*three-part*' }
    @{ C = @('256.1.1', $family); P = @('4.10.0', $family); Error = '*exceeds*' }
    @{ C = @('4.256.1', $family); P = @('4.10.0', $family); Error = '*exceeds*' }
    @{ C = @('4.11.65536', $family); P = @('4.10.0', $family); Error = '*exceeds*' }
    @{ C = @('4.10.1', $otherFamily); P = @('4.10.0', $family); Error = '*same valid UpgradeCode*' }
    @{ C = @('4.10.1', ''); P = @('4.10.0', $family); Error = '*same valid UpgradeCode*' }
)) {
    $rejected = $false
    try { Assert-MsiUpgradePair $case.C $case.P | Out-Null }
    catch { $rejected = $_.Exception.Message -like $case.Error }
    if (-not $rejected) { throw 'MSI upgrade pair preflight accepted unusable inputs.' }
}
$preflight = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Assert-MsiUpgradePair'
}, $true)
$firstMutation = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'New-Item'
}, $true)
if (-not $preflight -or -not $firstMutation -or $preflight.Extent.EndOffset -ge $firstMutation.Extent.StartOffset) {
    throw 'Run version and family preflight before writing test state or dispatching lifecycle commands.'
}

# Inspect the actual dispatch graph without running the native host checks.
$dispatches = @($ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -in @('Invoke-Msi', 'Invoke-CheckedMsi')
}, $true))
$native = @($dispatches | Where-Object { $_.GetCommandName() -eq 'Invoke-Msi' })
$checked = @($dispatches | Where-Object { $_.GetCommandName() -eq 'Invoke-CheckedMsi' })
if ($native.Count -ne 1 -or $checked.Count -ne 6 -or $native[0].Extent.Text -notlike '*$Operation*') {
    throw 'The acceptance lifecycle no longer dispatches every MSI operation through the input check.'
}

$result = New-MsiAcceptanceResult
if (@($result.Values | Where-Object { $_ -cne 'NOT RUN' }).Count -ne 0) {
    throw 'A fresh MSI summary cannot claim installation or upgrade.'
}
# Exercise the extracted production command without invoking Windows Installer.
$logRoot = [IO.Path]::GetTempPath()
function Start-Process {
    param([string]$FilePath, [string]$ArgumentList, [switch]$Wait, [switch]$PassThru)
    if ($FilePath -cne 'msiexec.exe' -or -not $Wait -or -not $PassThru -or $ArgumentList -notlike '* /norestart *') {
        throw 'Unexpected installer invocation.'
    }
    [pscustomobject]@{ ExitCode = $script:simulatedExitCode }
}
$msiResult = New-MsiAcceptanceResult
foreach ($expectSuccess in @($true, $false)) {
    foreach ($script:simulatedExitCode in @(3010, 1641)) {
        $msiResult.rebootCheck = 'NOT RUN'
        $rejected = $false
        try { Invoke-Msi '/shadow-fixture' 'inert' $expectSuccess | Out-Null }
        catch { $rejected = $_.Exception.Message -like '*indicating a restart*' }
        if (-not $rejected -or $msiResult.rebootCheck -cne 'FAIL') {
            throw "MSI restart code $script:simulatedExitCode could advance a run."
        }
    }
}
$msiResult.rebootCheck = 'NOT RUN'
$script:simulatedExitCode = 0
if ((Invoke-Msi '/shadow-fixture' 'inert') -ne 0) { throw 'Zero exit code was rejected.' }
$script:simulatedExitCode = 1603
if ((Invoke-Msi '/shadow-fixture' 'inert' $false) -ne 1603 -or $msiResult.rebootCheck -cne 'NOT RUN') {
    throw 'Downgrade failure must still proceed to the WiX message check.'
}
Remove-Item Function:Start-Process

$log = Join-Path ([IO.Path]::GetTempPath()) ('parux-msi-fixture-' + [Guid]::NewGuid().ToString('N') + '.log')
try {
    if (Test-MsiDowngradeEvidence 1603 $log) { throw 'No log incorrectly passed.' }
    Set-Content -LiteralPath $log -Value 'MSI installation ended prematurely.'
    if (Test-MsiDowngradeEvidence 1603 $log) { throw 'Unrelated failure incorrectly passed.' }
    Set-Content -LiteralPath $log -Value 'LaunchConditions: A newer version of PaRuX is already installed.'
    if (Test-MsiDowngradeEvidence 0 $log) { throw 'Successful downgrade incorrectly passed.' }
    if (Test-MsiDowngradeEvidence 1618 $log) { throw 'Concurrent installation incorrectly passed.' }
    if (-not (Test-MsiDowngradeEvidence 1603 $log)) { throw 'Authored downgrade guard evidence was rejected.' }
} finally {
    Remove-Item -LiteralPath $log -Force -ErrorAction SilentlyContinue
}
$fixtureMsi = Join-Path ([IO.Path]::GetTempPath()) ('parux-msi-bytes-' + [Guid]::NewGuid().ToString('N') + '.msi')
try {
    [IO.File]::WriteAllBytes($fixtureMsi, [byte[]](97, 98, 99)) # inert bytes, never executed
    $baseline = Get-MsiInputEvidence $fixtureMsi
    if ($baseline.sizeBytes -ne 3 -or $baseline.sha256 -cne 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad') {
        throw 'MSI evidence did not record the exact input length and SHA-256.'
    }
    Assert-MsiInputEvidence $fixtureMsi $baseline
    [IO.File]::WriteAllBytes($fixtureMsi, [byte[]](97, 98, 100))
    $rejected = $false
    try { Assert-MsiInputEvidence $fixtureMsi $baseline }
    catch { $rejected = $_.Exception.Message -like 'An MSI input changed*' }
    if (-not $rejected) { throw 'A same-length change to MSI input was accepted.' }
    $script:launches = 0
    function Start-Process {
        param([string]$FilePath, [string]$ArgumentList, [switch]$Wait, [switch]$PassThru)
        $script:launches++
        if ($ArgumentList -notlike '* /norestart *' -or
            ($ArgumentList -notlike '/i *' -and $ArgumentList -notlike '/x *' -and $ArgumentList -notlike '/fp *')) {
            throw 'Unexpected installer arguments.'
        }
        [pscustomobject]@{ ExitCode = $script:simulatedExitCode }
    }
    foreach ($operation in @('/i', '/x', '/fp')) {
        $rejected = $false
        try { Invoke-CheckedMsi $fixtureMsi $baseline $operation 'inert' | Out-Null }
        catch { $rejected = $_.Exception.Message -like 'An MSI input changed*' }
        if (-not $rejected -or $script:launches -ne 0) { throw 'Changed package was not stopped before invocation.' }
    }
    [IO.File]::WriteAllBytes($fixtureMsi, [byte[]](97, 98, 99))
    $script:simulatedExitCode = 0
    if ((Invoke-CheckedMsi $fixtureMsi $baseline '/x' 'inert') -ne 0) { throw 'Matching uninstall input was rejected.' }
    $script:simulatedExitCode = 1638
    if ((Invoke-CheckedMsi $fixtureMsi $baseline '/i' 'inert' $false) -ne 1638 -or $script:launches -ne 2) {
        throw 'Matching downgrade input or its exit code was rejected.'
    }
    Remove-Item Function:Start-Process
} finally {
    Remove-Item -LiteralPath $fixtureMsi -Force -ErrorAction SilentlyContinue
}
Write-Host 'MSI evidence regression passed; no native installation was executed.'

# Exercise the exact probe helper with disposable inert bytes, never Windows Installer.
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('parux-msi-repair-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
try {
    $fixtureCandidate = Join-Path $fixtureRoot 'candidate.msi'
    $probe = Join-Path $fixtureRoot 'parux.exe'
    $ownerState = Join-Path $fixtureRoot 'owner.state'
    [IO.File]::WriteAllText($fixtureCandidate, 'exact fixture MSI')
    $candidate = Get-MsiInputEvidence $fixtureCandidate
    [IO.File]::WriteAllText($ownerState, 'state unchanged')

    function Assert-Installed {
        if (-not (Test-Path -LiteralPath $probe -PathType Leaf) -or
            [IO.File]::ReadAllText($ownerState) -cne 'state unchanged') { throw 'Fixture installed state not intact.' }
    }
    function Invoke-Msi {
        param([string]$Arguments, [string]$Name)
        if ($Arguments -cne "/fp `"$fixtureCandidate`" /qn" -or $Name -cne '03a-repair-missing-cli' -or
            (Test-Path -LiteralPath $probe)) { throw 'Incorrect repair dispatch or probe was not absent.' }
        $script:repairDispatches++
        if ($case.Mode -eq 'NativeFailure') { throw 'Simulated repair failure.' }
        if ($case.Mode -ne 'Missing') {
            [IO.File]::WriteAllText($probe, $(if ($case.Mode -eq 'WrongBytes') {'ficturE cli'} else {'fixture cli'}))
        }
        if ($case.Mode -eq 'CandidateChanged') { [IO.File]::WriteAllText($fixtureCandidate, 'other fixture MSI') }
        if ($case.Mode -eq 'StateChanged') { [IO.File]::WriteAllText($ownerState, 'state changed') }
        0
    }

    $repairCases = @(
        @{ Mode = 'Restored'; ExpectedError = $null; Calls = 1 }
        @{ Mode = 'Missing'; ExpectedError = '*did not restore the missing*'; Calls = 1 }
        @{ Mode = 'WrongBytes'; ExpectedError = '*did not restore*'; Calls = 1 }
        @{ Mode = 'CandidateBefore'; ExpectedError = '*input changed*'; Calls = 0 }
        @{ Mode = 'CandidateChanged'; ExpectedError = '*input changed*'; Calls = 1 }
        @{ Mode = 'StateChanged'; ExpectedError = '*state not intact*'; Calls = 1 }
        @{ Mode = 'NativeFailure'; ExpectedError = '*Simulated repair failure*'; Calls = 1 }
    )
    foreach ($case in $repairCases) {
        [IO.File]::WriteAllText($fixtureCandidate, $(if ($case.Mode -eq 'CandidateBefore') {'other fixture MSI'} else {'exact fixture MSI'}))
        [IO.File]::WriteAllText($probe, 'fixture cli')
        [IO.File]::WriteAllText($ownerState, 'state unchanged')
        $original = Get-MsiInputEvidence $probe
        $script:repairDispatches = 0
        $observed = $null
        $problem = $null
        try { $observed = Invoke-MsiMissingCliRepair $fixtureCandidate $candidate $probe }
        catch { $problem = $_.Exception.Message }
        if ($script:repairDispatches -ne $case.Calls -or
            ($case.ExpectedError -and ($problem -notlike $case.ExpectedError -or $null -ne $observed)) -or
            (-not $case.ExpectedError -and ($problem -or $observed.Before.sha256 -cne $original.sha256 -or $observed.Before.sizeBytes -ne $original.sizeBytes -or
                $observed.Restored.sha256 -cne $original.sha256 -or $observed.Restored.sizeBytes -ne $original.sizeBytes)) -or
            ($case.Mode -eq 'CandidateBefore' -and -not (Test-Path -LiteralPath $probe -PathType Leaf))) {
            throw "Repair evidence fixture failed ($($case.Mode)): $problem"
        }
    }

    $summaryFile = Join-Path $fixtureRoot 'synthetic-summary.json'
    Set-Content -LiteralPath $summaryFile -Value '{"synthetic":true}' -Encoding UTF8
    $life = @{ status = 'PASS'; runId = 'synthetic-run'; currentInput = $candidate; repairBeforeFile = $candidate }
    $writtenSummary = Get-MsiInputEvidence $summaryFile
    $sidecar = New-MsiRepairObservation $summaryFile $life $candidate
    if ($sidecar.observationVersion -ne 2 -or $sidecar.status -cne 'PASS' -or
        $sidecar.runId -cne $life.runId -or $sidecar.probe -cne 'missing-installed-cli' -or
        $sidecar.lifecycleReport.sha256 -cne $writtenSummary.sha256 -or
        $sidecar.lifecycleReport.sizeBytes -ne $writtenSummary.sizeBytes -or
        $sidecar.candidateInput.sha256 -cne $candidate.sha256 -or
        $sidecar.restoredFile.sha256 -cne $candidate.sha256) {
        throw 'Repair observation did not bind the exact summary bytes.'
    }
    if ((New-MsiRepairObservation $summaryFile $life $null).status -cne 'FAIL') {
        throw 'Missing restored bytes reported a repair pass.'
    }
    $life.repairBeforeFile = @{ sha256 = ('d' * 64); sizeBytes = $candidate.sizeBytes }
    if ((New-MsiRepairObservation $summaryFile $life $candidate).status -cne 'FAIL') {
        throw 'Mismatched pre-repair bytes reported a repair pass.'
    }
    $life.Remove('repairBeforeFile')
    if ((New-MsiRepairObservation $summaryFile $life $candidate).status -cne 'FAIL') {
        throw 'Missing pre-repair identity reported a repair pass.'
    }
    $life.repairBeforeFile = $candidate
    $life.status = 'FAIL'
    if ((New-MsiRepairObservation $summaryFile $life $candidate).status -cne 'FAIL') {
        throw 'A failed lifecycle run reported a repair pass.'
    }
    Write-Host 'MSI repair sidecar: exact summary binding and four refusal checks passed.'

    # Actual opt-in surrounds the only repair call and existing clean/elevated guards remain earlier.
    $call = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -eq 'Invoke-MsiMissingCliRepair'
    }, $true)
    $all = $ast.Extent.Text
    $existingGuard = $all.IndexOf('Existing PaRuX install markers detected', [StringComparison]::Ordinal)
    $repairOptIn = $all.IndexOf('if ($VerifyRepair) {', [StringComparison]::Ordinal)
    $uninstall = $all.IndexOf('$msiResult.uninstall =', [StringComparison]::Ordinal)
    if (-not $call -or $existingGuard -lt 0 -or $repairOptIn -lt $existingGuard -or
        $call.Extent.StartOffset -lt $repairOptIn -or $uninstall -lt $call.Extent.EndOffset) {
        throw 'Repair probe is not isolated inside the guarded optional lifecycle step.'
    }
    Write-Host "MSI repair evidence: $($repairCases.Count) inert cases and guarded dispatch check passed; no native repair was executed."
} finally {
    Remove-Item -LiteralPath $fixtureRoot -Recurse -Force
}

# Read-only inspection runs in the actual CLI with inert .msi-named bytes.
# Native property lookup is covered only by an injected read in this fixture.
. (Join-Path $PSScriptRoot 'corporate-local-package-path.ps1')
$inspectionRoot = [IO.Directory]::CreateTempSubdirectory('parux-msi-pair-fixture-')
$windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
$pairChecks = 0
try {
    $candidatePath = Join-Path $inspectionRoot.FullName 'private candidate.msi'
    $baselinePath = Join-Path $inspectionRoot.FullName 'private baseline.msi'
    [IO.File]::WriteAllText($candidatePath, 'inert candidate')
    [IO.File]::WriteAllText($baselinePath, 'inert baseline')
    $candidate = Get-MsiInputEvidence $candidatePath
    $baseline = Get-MsiInputEvidence $baselinePath
    $pinArguments = @('-CurrentMsi', $candidatePath, '-PreviousMsi', $baselinePath,
        '-ExpectedCurrentSha256', $candidate.sha256, '-ExpectedCurrentSizeBytes', [string]$candidate.sizeBytes,
        '-ExpectedPreviousSha256', $baseline.sha256, '-ExpectedPreviousSizeBytes', [string]$baseline.sizeBytes)
    $pwsh = (Get-Process -Id $PID).Path
    function Assert-PairCli([int]$Exit, [string]$Pins, [string]$Props, [string[]]$Arguments) {
        $raw = (& $pwsh -NoProfile -File $script -InspectUpgradePair @Arguments 2>&1) -join "`n"
        if ($LASTEXITCODE -ne $Exit) { throw 'MSI inspection returned the wrong exit status.' }
        $record = ConvertFrom-Json -InputObject $raw
        if ($record.pinValidation -cne $Pins -or $record.upgradePairValidation -cne $Props -or
            $record.install -cne 'NOT RUN' -or $record.signing -cne 'NOT RUN' -or
            $record.releaseReadiness -cne 'NOT EVALUATED' -or
            $raw -match 'private candidate|private baseline|parux-msi-pair-fixture|inert candidate|inert baseline') {
            throw 'Unexpected, unredacted or overstated MSI inspection evidence.'
        }
        $script:pairChecks++
    }
    Assert-PairCli 0 PASS 'NOT RUN' ($pinArguments + '-PinsOnly')
    # A Linux rehearsal can attest two byte matches, not Windows properties.
    if (-not $windows) { Assert-PairCli 1 PASS BLOCKED $pinArguments }
    Assert-PairCli 1 BLOCKED 'NOT RUN' ($pinArguments + @('-PinsOnly', '-VerifyRepair'))
    Assert-PairCli 1 BLOCKED 'NOT RUN' ($pinArguments + @('-PinsOnly', '-DisposableHost'))
    Assert-PairCli 1 BLOCKED 'NOT RUN' @('-PinsOnly')
    foreach ($case in @(
        @{ Key = '-ExpectedCurrentSha256'; Value = 'f' * 64; Pins = 'FAIL' },
        @{ Key = '-ExpectedPreviousSizeBytes'; Value = '999'; Pins = 'FAIL' },
        @{ Key = '-ExpectedPreviousSizeBytes'; Value = '14.4'; Pins = 'BLOCKED' },
        @{ Key = '-ExpectedPreviousSha256'; Value = $candidate.sha256; Pins = 'BLOCKED' },
        @{ Key = '-ExpectedPreviousSha256'; Value = $baseline.sha256.ToUpperInvariant(); Pins = 'BLOCKED' },
        @{ Key = '-PreviousMsi'; Value = 'private baseline.msi'; Pins = 'BLOCKED' },
        @{ Key = '-PreviousMsi'; Value = ($inspectionRoot.FullName + '/./private baseline.msi'); Pins = 'BLOCKED' }
    )) {
        $arguments = $pinArguments.Clone()
        $arguments[[Array]::IndexOf($arguments, $case.Key) + 1] = $case.Value
        Assert-PairCli 1 $case.Pins 'NOT RUN' ($arguments + '-PinsOnly')
    }
    if (-not $windows) {
        $link = Join-Path $inspectionRoot.FullName 'alias.msi'
        $null = [IO.File]::CreateSymbolicLink($link, $baselinePath)
        try {
            $arguments = $pinArguments.Clone()
            $arguments[3] = $link
            Assert-PairCli 1 BLOCKED 'NOT RUN' ($arguments + '-PinsOnly')
        } finally { [IO.File]::Delete($link) }
    }

    $paths = @($candidatePath, $baselinePath)
    $pins = @($candidate, $baseline)
    $script:metadataCalls = 0
    $reader = {
        param($observedPath)
        $script:metadataCalls++
        if ($observedPath -ceq $candidatePath) { @('5.0.1', $family) }
        elseif ($observedPath -ceq $baselinePath) { @('5.0.0', $family) }
        else { throw 'The exact held file was not used for metadata.' }
    }
    $report = [ordered]@{ pinValidation = 'BLOCKED'; upgradePairValidation = 'NOT RUN' }
    Invoke-MsiPinnedPairInspection $paths $pins $windows $report $reader
    if ($script:metadataCalls -ne 2 -or $report.pinValidation -cne 'PASS' -or $report.upgradePairValidation -cne 'PASS' -or
        $report.versions.candidate -cne '5.0.1' -or $report.versions.baseline -cne '5.0.0') {
        throw 'Correct pins did not reach the exact read-only metadata comparison.'
    }
    $pairChecks++

    $report = [ordered]@{ pinValidation = 'BLOCKED'; upgradePairValidation = 'NOT RUN' }
    $script:metadataCalls = 0
    $badPins = @($candidate, @{ sizeBytes = $baseline.sizeBytes; sha256 = 'f' * 64 })
    try { Invoke-MsiPinnedPairInspection $paths $badPins $windows $report $reader }
    catch {
        if ($report.pinValidation -cne 'FAIL' -or $script:metadataCalls -ne 0 -or $report.upgradePairValidation -cne 'NOT RUN') { throw }
    }
    if ($report.pinValidation -cne 'FAIL') { throw 'A mismatched pin did not block the metadata reader.' }
    $pairChecks++

    $report = [ordered]@{ pinValidation = 'BLOCKED'; upgradePairValidation = 'NOT RUN' }
    try { Invoke-MsiPinnedPairInspection $paths $pins $windows $report { @('5.0.0', $family) } }
    catch { if ($_.Exception.Message -notlike '*must be newer*') { throw } }
    if ($report.pinValidation -cne 'PASS' -or $report.upgradePairValidation -cne 'FAIL') {
        throw 'Matching byte pins must not make an equal-version pair compatible.'
    }
    $pairChecks++

    if (-not $windows) {
        # The portable fixture may change its own metadata while the held
        # files are read. A changed observation must not leave a pair PASS.
        $report = [ordered]@{ pinValidation = 'BLOCKED'; upgradePairValidation = 'NOT RUN' }
        $priorStamp = [IO.File]::GetLastWriteTimeUtc($candidatePath)
        try {
            Invoke-MsiPinnedPairInspection $paths $pins $windows $report {
                param($observedPath)
                if ($observedPath -ceq $candidatePath) {
                    [IO.File]::SetLastWriteTimeUtc($candidatePath, $priorStamp.AddHours(-1))
                    @('5.0.1', $family)
                } else { @('5.0.0', $family) }
            }
        } catch { if ($_.Exception.Message -notlike '*input changed*') { throw } }
        if ($report.pinValidation -cne 'FAIL' -or $report.upgradePairValidation -cne 'FAIL') {
            throw 'An observed replacement during metadata read cannot certify either result.'
        }
        $pairChecks++
    }
    if (@(Get-ChildItem -LiteralPath $inspectionRoot.FullName -Force).Count -ne 2) {
        throw 'Read-only MSI inspection created an unexpected file or directory.'
    }
    $pairChecks++
} finally { $inspectionRoot.Delete($true) }
Write-Host "MSI pinned pair inspection: $pairChecks portable checks passed. Native database and install NOT RUN."
