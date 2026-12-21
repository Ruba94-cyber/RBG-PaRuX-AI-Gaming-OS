# Runs the actual admission prefix in an isolated Git tree with inert native/lease hooks.
# No SDK, UI, native suite, build, install or report is run in this fixture.
#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$sourceRepo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$base = Join-Path ([IO.Path]::GetTempPath()) ('parux-main-source-preflight-' + [Guid]::NewGuid().ToString('N'))
$git = (Get-Command git -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$repo = Join-Path $base 'repo'
$unavailable = Join-Path $base 'unavailable'
$evidence = Join-Path $base 'must-not-exist'
$editAtLease = Join-Path $base 'edit-at-lease'
$hold = 'Fixture stopped at the validation lease; no native work was started.'
$passed = 0

function Invoke-FixtureGit([string]$Root, [string[]]$Arguments) {
    $output = @(& $git -C $Root -c core.hooksPath=fixture-disabled-hooks @Arguments 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic Git fixture command did not succeed.' }
    return $output
}

function Install-RunnerFixture([string]$Root) {
    $validation = Join-Path $Root 'tools/validation-runs'
    $scripts = Join-Path $Root 'scripts'
    $null = [IO.Directory]::CreateDirectory($validation)
    $null = [IO.Directory]::CreateDirectory($scripts)
    foreach ($name in 'verify-main-local.ps1', 'throttled-test-scope.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination (Join-Path $validation $name)
    }
    Copy-Item -LiteralPath (Join-Path $sourceRepo 'scripts/pre-signing-receipt.ps1') -Destination $scripts
    @'
function Assert-PaRuXNativeWindowsAmd64 {}
'@ | Set-Content -LiteralPath (Join-Path $validation 'require-native-windows-amd64.ps1')
    @'
function Assert-PaRuXUnifiedLocalPilotInputs {}
'@ | Set-Content -LiteralPath (Join-Path $validation 'assert-unified-local-pilot-inputs.ps1')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'local-validation-output.ps1') -Destination $validation
    @'
# Keep the real read-only tree walk; this fixture does not classify the host volume.
function Resolve-PaRuXLocalValidationOutput([string]$Path, [switch]$AllowMissing) {
    Assert-PaRuXOrdinaryValidationOutputTree $Path -AllowMissing:$AllowMissing
    return $Path
}
'@ | Add-Content -LiteralPath (Join-Path $validation 'local-validation-output.ps1')
    @'
function Enter-PaRuXThrottledRun {
    param([string]$Name)
    $switchFile = Join-Path (Split-Path -Parent $root) 'edit-at-lease'
    if (Test-Path -LiteralPath $switchFile -PathType Leaf) {
        [IO.File]::AppendAllText((Join-Path $root 'tracked-fixture.txt'), 'synthetic change after admission')
        return [pscustomobject]@{ Inert = $true }
    }
    $replaceOutput = Join-Path (Split-Path -Parent $root) 'replace-output-at-lease'
    if (Test-Path -LiteralPath $replaceOutput -PathType Leaf) {
        [IO.File]::WriteAllText($ResultsDirectory, 'inert obstruction')
        return [pscustomobject]@{ Inert = $true }
    }
    if (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $root) 'replace-output-after-create') -PathType Leaf) {
        return [pscustomobject]@{ Inert = $true }
    }
    throw 'Fixture stopped at the validation lease; no native work was started.'
}
function Exit-PaRuXThrottledRun { param([ref]$Lease) }
function New-Item {
    param([string]$ItemType, [string]$Path)
    if (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $root) 'replace-output-after-create') -PathType Leaf) {
        [IO.File]::WriteAllText($Path, 'inert child obstruction')
        return
    }
    throw 'Fixture stopped before a validation report could be written.'
}
'@ | Add-Content -LiteralPath (Join-Path $validation 'throttled-test-scope.ps1')
    [IO.File]::WriteAllText((Join-Path $Root 'tracked-fixture.txt'), 'synthetic source')
    $null = Invoke-FixtureGit $Root @('init', '-q')
}

function Assert-Admission([string]$Root, [hashtable]$Options, [string]$Message, [string]$Name) {
    $runner = Join-Path $Root 'tools/validation-runs/verify-main-local.ps1'
    try {
        & $runner -ResultsDirectory $evidence @Options *> $null
        throw 'Expected a controlled fixture stop.'
    } catch {
        if (-not $_.Exception.Message.Contains($Message, [StringComparison]::Ordinal)) {
            throw "$Name failed before the expected boundary: $($_.Exception.Message)"
        }
    }
    if (Test-Path -LiteralPath $evidence) { throw "$Name created validation evidence in the inert fixture." }
    $script:passed++
    Write-Host "PASS: $Name"
}

try {
    Install-RunnerFixture $repo
    Install-RunnerFixture $unavailable # Initialized, but deliberately no resolvable commit.
    $null = Invoke-FixtureGit $repo @('add', '--all')
    $null = Invoke-FixtureGit $repo @('-c', 'user.name=local fixture', '-c', ('user.email=fixture' + [char]64 + 'example.invalid'),
        '-c', 'commit.gpgsign=false', 'commit', '-qm', 'synthetic state')
    $commit = @(Invoke-FixtureGit $repo @('rev-parse', '--verify', 'HEAD'))[0]

    Assert-Admission $repo @{ ExactSourceCommit = ('0' * 40) } 'does not match the requested exact Git HEAD' 'Wrong exact source is refused before lease'
    Assert-Admission $unavailable @{ FullSuite = $true } 'Cannot identify the exact source commit' 'Unavailable full source is refused before lease'
    Assert-Admission $repo @{ ExactSourceCommit = $commit; FullSuite = $true } $hold 'Clean exact full selection advances to the same guard'
    [IO.File]::WriteAllText((Join-Path $repo 'untracked.txt'), 'synthetic untracked content')
    Assert-Admission $repo @{ FullSuite = $true } 'unchanged clean checkout before any build or report' 'Dirty full source is refused before lease'
    Assert-Admission $repo @{ ExactSourceCommit = $commit } 'requires a clean tracked and untracked source tree' 'Dirty exact source is refused before lease'
    Assert-Admission $repo @{} $hold 'Plain dirty diagnostic keeps its existing path'
    Remove-Item -LiteralPath (Join-Path $repo 'untracked.txt')
    $null = Invoke-FixtureGit $repo @('update-index', '--assume-unchanged', 'tracked-fixture.txt')
    Assert-Admission $repo @{ ExactSourceCommit = $commit } 'refuses assumed-unchanged or skipped tracked files' 'Masked exact source is refused before lease'
    $null = Invoke-FixtureGit $repo @('update-index', '--no-assume-unchanged', 'tracked-fixture.txt')

    [IO.File]::WriteAllText($editAtLease, 'inert fixture selector')
    Assert-Admission $repo @{ FullSuite = $true } 'source changed during throttled validation' 'Full source changed at lease is refused before any evidence'
    [IO.File]::WriteAllText((Join-Path $repo 'tracked-fixture.txt'), 'synthetic source')
    Assert-Admission $repo @{ ExactSourceCommit = $commit } 'requires a clean tracked and untracked source tree' 'Exact source changed at lease is refused before any evidence'
    Remove-Item -LiteralPath $editAtLease
    [IO.File]::WriteAllText((Join-Path $repo 'tracked-fixture.txt'), 'synthetic source')

    # Both admission and the post-lease recheck must stop before creating
    # a report child if an existing path component is now a file.
    $runner = Join-Path $repo 'tools/validation-runs/verify-main-local.ps1'
    $replaceOutput = Join-Path $base 'replace-output-at-lease'
    foreach ($atLease in $false, $true) {
        if ($atLease) { [IO.File]::WriteAllText($replaceOutput, 'inert fixture selector') }
        else { [IO.File]::WriteAllText($evidence, 'inert obstruction') }
        try {
            & $runner -ResultsDirectory $evidence -ExactSourceCommit $commit -FullSuite *> $null
            throw 'Expected report root refusal before evidence creation.'
        } catch {
            if (!$_.Exception.Message.Contains('non-directory path components', [StringComparison]::Ordinal)) { throw }
        }
        if ([IO.File]::ReadAllText($evidence) -cne 'inert obstruction') { throw 'The fixture obstruction changed.' }
        Remove-Item -LiteralPath $evidence
        $passed++
        Write-Host "PASS: Report destination obstruction refused before write (introduced at lease: $atLease)"
    }
    Remove-Item -LiteralPath $replaceOutput

    $replaceChild = Join-Path $base 'replace-output-after-create'
    [IO.File]::WriteAllText($replaceChild, 'inert fixture selector')
    $null = [IO.Directory]::CreateDirectory($evidence)
    try {
        & $runner -ResultsDirectory $evidence -ExactSourceCommit $commit -FullSuite *> $null
        throw 'Expected changed child refusal before report handoff.'
    } catch {
        if (!$_.Exception.Message.Contains('non-directory path components', [StringComparison]::Ordinal)) { throw }
    }
    $children = @(Get-ChildItem -LiteralPath $evidence)
    if ($children.Count -ne 1 -or $children[0] -isnot [IO.FileInfo] -or
        [IO.File]::ReadAllText($children[0].FullName) -cne 'inert child obstruction') { throw 'Unexpected evidence was created.' }
    Remove-Item -LiteralPath $evidence -Recurse
    Remove-Item -LiteralPath $replaceChild
    $passed++
    Write-Host 'PASS: An invalid newly observed report child cannot reach suite handoff'

    # Verify the exact original selection is used again in all expensive phases.
    # This source-only assertion never executes a selected native test.
    $runner = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'verify-main-local.ps1'))
    $preBuild = $runner.IndexOf("Invoke-Checked 'Restore server tests'", [StringComparison]::Ordinal)
    $identity = 'Assert-PaRuXThrottledSourceUnchanged -Repo $root -Expected $fullSuiteSource'
    $closed = $runner.LastIndexOf($identity, [StringComparison]::Ordinal)
    if ($preBuild -lt 0 -or $closed -le $preBuild -or [regex]::Matches($runner.Substring(0, $preBuild), [regex]::Escape($identity)).Count -ne 2 -or
        -not $runner.Contains('$throttledSource = $fullSuiteSource') -or
        -not $runner.Contains('Assert-PaRuXThrottledSourceUnchanged -Repo $root -Expected $throttledSource')) {
        throw 'The verified clean source is not retained through all required wrapper boundaries.'
    }
    $passed++
    Write-Host 'PASS: Early source identity, build, handoff and completion boundaries'
    Write-Host "$passed passed; no native validation was invoked."
} finally {
    if (Test-Path -LiteralPath $base) { Remove-Item -LiteralPath $base -Recurse -Force }
}
