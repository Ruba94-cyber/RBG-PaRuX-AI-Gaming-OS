# Local-only integrated PaRuX verification. No GitHub Actions, release, signing, or user-data cleanup.
# Example: pwsh -File tools/validation-runs/verify-main-local.ps1 -FullSuite -SandboxSmoke -ExactSourceCommit <full-sha>
[CmdletBinding()]
param(
    [switch]$FullSuite,
    [switch]$SandboxSmoke,
    [switch]$UiSmoke,
    [ValidatePattern('^[0-9a-f]{40}$')] [string]$ExactSourceCommit,
    [string]$ResultsDirectory = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
Assert-PaRuXNativeWindowsAmd64

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$workflowRoot = Join-Path $root '.github\workflows'
if (Test-Path $workflowRoot) {
    $workflows = @(Get-ChildItem $workflowRoot -File -Recurse -ErrorAction SilentlyContinue)
    if ($workflows.Count -gt 0) { throw 'GitHub Actions workflow files are prohibited by PaRuX policy.' }
}

if ([string]::IsNullOrWhiteSpace($ResultsDirectory)) {
    $ResultsDirectory = Join-Path $root 'artifacts\local-validation'
}
$ResultsDirectory = Join-Path ([System.IO.Path]::GetFullPath($ResultsDirectory)) (
    [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ') + '-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $ResultsDirectory | Out-Null
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
. (Join-Path $PSScriptRoot 'foreground-validation-dotnet.ps1')
. (Join-Path $root 'scripts\pre-signing-receipt.ps1')

# This run marker is diagnostic evidence, not a Release Readiness verdict.
$results = [ordered]@{
    schemaVersion = 1
    startedUtc = [DateTime]::UtcNow.ToString('o')
    completedUtc = $null
    sourceCommit = $null
    trackedTreeClean = $null
    exactSourceVerified = $false
    osVersion = [Environment]::OSVersion.Version.ToString()
    architecture = 'AMD64' # Positively observed nativeMachine = 0x8664 above.
    processArchitecture = 'AMD64' # Native process (processMachine = 0) on that host.
    architectureSource = 'IsWow64Process2'
    status = 'IN_PROGRESS'
    lastStage = 'prerequisites'
    suites = [ordered]@{ focused = 'NOT RUN'; sandbox = 'NOT RUN'; serverFull = 'NOT RUN'; ui = 'NOT RUN' }
    # A mandatory physical acceptance result, not one of this runner's requested build/test suites.
    gamingReturnToAiNative = 'NOT RUN'
    notCovered = @('physical controller', 'real Playnite/game', 'HDR/eGPU', 'Gaming Return to AI native acceptance', 'native installer lifecycle',
        'Corporate clean PC', 'Android physical device', 'signing')
}

$serverTests = Join-Path $root 'tests\PaRuX.Server.Tests\PaRuX.Server.Tests.csproj'
$appProject = Join-Path $root 'src\PaRuX.App\PaRuX.App.csproj'
$uiTests = Join-Path $root 'tests\PaRuX.UITests\PaRuX.UITests.csproj'

function Invoke-Checked([string]$Name, [string[]]$Arguments) {
    $results.lastStage = $Name
    Write-Host "[PaRuX local validation] $Name" -ForegroundColor Cyan
    Invoke-PaRuXForegroundDotnet -Dotnet $dotnet -Arguments $Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed (exit code $LASTEXITCODE). Keep logs in $ResultsDirectory for diagnosis."
    }
}

function Invoke-VerifiedSuite([string]$Name, [string]$Key, [string]$FileName, [string[]]$Arguments, [switch]$RequireAllExecuted, [string[]]$RequiredClasses = @(), [string[]]$RequiredTests = @()) {
    $results.suites[$Key] = [ordered]@{ status = 'FAIL'; report = $FileName; counters = $null }
    $report = Join-Path $ResultsDirectory $FileName
    try {
        Invoke-Checked $Name ($Arguments + @('--logger', "trx;LogFileName=$FileName", '--results-directory', $ResultsDirectory))
    } catch {
        if (Test-Path -LiteralPath $report -PathType Leaf) {
            try { $results.suites[$Key].counters = Read-PaRuXTrxEvidence -Path $report } catch { }
        }
        throw
    }
    $proof = Read-PaRuXTrxEvidence -Path $report -RequiredClasses $RequiredClasses -RequiredTests $RequiredTests
    $results.suites[$Key].counters = $proof
    if ($proof.status -ne 'PASS' -or ($RequireAllExecuted -and $proof.notExecuted -ne 0)) {
        throw "$Name did not produce passing TRX evidence for the requested runs."
    }
    $results.suites[$Key].status = 'PASS'
}

function Assert-DiscoveredTests([string]$Stage, [string[]]$Required, [string]$Listing) {
    foreach ($test in $Required) {
        if ($Listing.IndexOf($test, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
            throw "$Stage cannot be certified: required test '$test' was not discovered in the compiled assembly. Do not treat a zero-tests-matched exit as success."
        }
    }
    Write-Host "[PaRuX local validation] ${Stage}: required test methods discovered." -ForegroundColor DarkGreen
}

Push-Location $root
try {
    if ($ExactSourceCommit) {
        $results.lastStage = 'Verify exact clean source before validation'
        Assert-PaRuXCandidateSource -RepoRoot $root -ExpectedCommit $ExactSourceCommit
    }
    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
    Invoke-Checked 'Check pinned .NET SDK' @('--version')
    if (Get-Command git -ErrorAction SilentlyContinue) {
        $head = & git rev-parse --verify HEAD
        if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-f]{40,64}$') { throw 'Required source commit could not be resolved.' }
        $tracked = @(& git status --porcelain --untracked-files=no)
        if ($LASTEXITCODE -ne 0) { throw 'Tracked tree status could not be resolved.' }
        $results.sourceCommit = $head
        $results.trackedTreeClean = $tracked.Count -eq 0
        Write-Host "[PaRuX local validation] Source commit: $head"
    }
    Invoke-Checked 'Restore server tests' @('restore', $serverTests, '-p:Platform=x64', '--nologo')
    Invoke-Checked 'Build server test graph (Release x64)' @('build', $serverTests, '-c', 'Release', '-p:Platform=x64', '--no-restore', '--nologo')
    Invoke-Checked 'Build WinUI desktop (Release x64)' @('build', $appProject, '-c', 'Release', '-p:Platform=x64', '--nologo')

    # dotnet test may exit 0 even if a --filter matches zero methods. Verify the
    # actual compiled xUnit discovery list BEFORE claiming a successful local gate.
    $results.lastStage = 'Discover compiled server tests'
    Write-Host '[PaRuX local validation] Discover compiled server tests' -ForegroundColor Cyan
    $testLines = @(Invoke-PaRuXForegroundDotnet -Dotnet $dotnet -Arguments @(
        'test', $serverTests, '-c', 'Release', '-p:Platform=x64', '--no-build', '--no-restore', '--list-tests', '--nologo'
    ) 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "Server test discovery failed (exit code $LASTEXITCODE)." }
    $discovered = [string]::Join("`n", [string[]]$testLines)
    # Single source for discovery, execution selection and per-class TRX evidence.
    $focusedClasses = @(
        'CanTraceExtractorTests', 'MediaCapabilityRoutingTests', 'ModelDownloadServiceTests',
        'GameModDropInServiceTests', 'WebSessionRouteDecisionTests',
        # Managed simulated stop failure / confirmed retry; not physical acceptance.
        'GamingRestoreConfirmationTests',
        'PlayniteForegroundAdmissionTests', 'PlayniteLocatorTests', 'PlayniteLauncherTests',
        'PlayniteSettingsStoreTests', 'PlayniteInstallerTests', 'PlayniteConsoleReturnTests',
        'ConsoleModeReadinessTests', 'PlayniteThemeFileTests', 'PlayniteThemeServiceTests',
        'PlayniteReturnWatchPolicyTests', 'McpToolCallAdmissionTests', 'StreamingMcpToolLoopTests',
        'ChatTokenUsageTests', 'ChatTokenUsageSourceContractTests',
        'TemporaryGameModServiceTests', 'MultilingualEmbeddingTests', 'CorporateCpuMemoryPlannerTests',
        'ConsoleSupportAppLifecycleTests', 'SupportAppTests', 'GameDownloadManagerTests',
        'PortableGameInstallServiceTests', 'KnowledgeIndexTests', 'KnowledgeLargePdfTests',
        'GenericExtractorTests', 'ModelHubRefreshRequestTests', 'ModelHubSearchRequestTests',
        'ScopedEmulatorRestoreJournalTests', 'PortableGameInstallCleanupTests',
        'ManagedSourceArchiveCorrectnessTests', 'KnowledgeReembedStopBoundaryTests',
        'KnowledgeAutoRecoveryTests', 'CandidateEvaluationCancellationStorageTests',
        'CompatErrorMatrixTests', 'ChatProxyBoundedStreamTests', 'KnowledgeIndexGamingPauseTests',
        'KnowledgeReembedGamingBoundaryTests', 'KnowledgeFolderJobOwnershipTests', 'KnowledgeSpreadsheetHeaderTests',
        'NativeTorrentQueueRecoveryTests', 'ManualGamePadSessionBridgeTests', 'ManualGamePadSessionPolicyTests',
        'GameModDropInRestoreInventoryTests', 'GameModDropInExecutableInventoryTests', 'StreamingModeIntegrationTests'
    )
    Assert-DiscoveredTests 'Focused integration regressions' @(
        $focusedClasses | ForEach-Object { ".$_." }
    ) $discovered

    $filter = ($focusedClasses | ForEach-Object { "FullyQualifiedName~.$_." }) -join '|'
    Invoke-VerifiedSuite 'Focused integration regressions' 'focused' 'integration-focused.trx' @(
        'test', $serverTests, '-c', 'Release', '-p:Platform=x64', '--no-build', '--no-restore',
        '--filter', $filter, '--blame-hang', '--blame-hang-timeout', '4m'
    ) -RequiredClasses $focusedClasses

    if ($SandboxSmoke) {
        $sandboxFacts = @(
            'PaRuX.Server.Tests.WindowsCodingSandboxAclTests.RunAsync_InDirectory_CanRunEchoInsideAppContainer',
            'PaRuX.Server.Tests.WindowsCodingSandboxIntegrationTests.Real_no_network_appcontainer_executes_in_workspace_and_scrubs_parent_secret',
            'PaRuX.Server.Tests.WindowsCodingSandboxIntegrationTests.Npm_test_runs_the_package_script_inside_the_offline_sandbox'
        )
        Assert-DiscoveredTests 'Real Windows AppContainer smoke' $sandboxFacts $discovered
        $sandboxFilter = ($sandboxFacts | ForEach-Object { "FullyQualifiedName=$_" }) -join '|'
        Invoke-VerifiedSuite 'Real Windows AppContainer smoke (security tests are not skipped)' 'sandbox' 'appcontainer-smoke.trx' @(
            'test', $serverTests, '-c', 'Release', '-p:Platform=x64', '--no-build', '--no-restore',
            '--filter', $sandboxFilter, '--blame-hang', '--blame-hang-timeout', '4m'
        ) -RequireAllExecuted -RequiredTests $sandboxFacts
    }

    if ($FullSuite) {
        $results.lastStage = 'Throttled full server diagnostic'
        $proofName = 'server-throttled-summary.json'
        $results.suites['serverFull'] = [ordered]@{ status = 'FAIL'; report = $proofName; counters = $null }
        . (Join-Path $PSScriptRoot 'throttled-test-scope.ps1')
        . (Join-Path $PSScriptRoot 'throttled-batch-proof.ps1')
        $throttledSource = Get-PaRuXThrottledSource -Repo $root
        if (-not $throttledSource.Clean -or $throttledSource.Commit -cne $results.sourceCommit) {
            throw 'The throttled full suite requires an unchanged clean checkout.'
        }
        $pwsh = Get-Command pwsh -CommandType Application -ErrorAction Stop | Select-Object -First 1
        $notBefore = [DateTimeOffset]::UtcNow
        # Run in a child PowerShell so affinity and low priority never persist in the caller.
        & $pwsh.Source -NoLogo -NoProfile -File (Join-Path $PSScriptRoot 'run-server-tests-throttled.ps1') -Configuration Release
        if ($LASTEXITCODE -ne 0) { throw "Throttled full server diagnostic failed or was blocked (exit $LASTEXITCODE)." }
        Assert-PaRuXThrottledSourceUnchanged -Repo $root -Expected $throttledSource
        $throttledRoot = Join-Path $root (Get-PaRuXThrottleOutputPath -Source $throttledSource -Configuration Release)
        $reportFile = Get-Item -LiteralPath (Join-Path $throttledRoot 'throttled-summary.json') -ErrorAction Stop
        if ($reportFile.PSIsContainer -or ($reportFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $reportFile.Length -lt 1 -or $reportFile.Length -gt 262144) { throw 'Invalid throttled summary file.' }
        $summaryText = [IO.File]::ReadAllText($reportFile.FullName)
        $proof = Read-PaRuXCompletedThrottleSummary -Text $summaryText -ExpectedCommit $throttledSource.Commit -NotBefore $notBefore
        if ($null -eq $proof) { throw 'The child did not produce fresh, complete throttled diagnostic evidence for this commit.' }
        [IO.File]::WriteAllText((Join-Path $ResultsDirectory $proofName), $summaryText)
        $results.suites['serverFull'].status = $proof.status
        $results.suites['serverFull'].counters = $proof
    }

    if ($UiSmoke) {
        if (-not (Test-Path $uiTests)) { throw 'WinUI UI test project is missing.' }
        Write-Host '[PaRuX local validation] FlaUI tests require an interactive Windows desktop and may launch the application.'
        Invoke-Checked 'Restore WinUI UI tests' @('restore', $uiTests, '-p:Platform=x64', '--nologo')
        Invoke-VerifiedSuite 'WinUI UI smoke tests (interactive desktop only)' 'ui' 'ui-smoke.trx' @(
            'test', $uiTests, '-c', 'Release', '-p:Platform=x64', '--no-restore'
        ) -RequiredClasses @('SignInAppListUiTests')
    }

    if ($results.sourceCommit) {
        $results.lastStage = 'Validate source identity'
        $endHead = & git rev-parse --verify HEAD
        if ($LASTEXITCODE -ne 0 -or $endHead -ne $results.sourceCommit) { throw 'Source commit changed during validation.' }
        $endTracked = @(& git status --porcelain --untracked-files=no)
        if ($LASTEXITCODE -ne 0) { throw 'Final tracked tree status could not be resolved.' }
        $results.trackedTreeClean = $results.trackedTreeClean -and ($endTracked.Count -eq 0)
    }
    if ($ExactSourceCommit) {
        $results.lastStage = 'Verify exact clean source after validation'
        Assert-PaRuXCandidateSource -RepoRoot $root -ExpectedCommit $ExactSourceCommit
        $results.exactSourceVerified = $true
    }
    $results.status = if ($FullSuite -and $results.suites['serverFull'].status -eq 'PASS_WITH_SKIPS') { 'PASS_WITH_SKIPS' } else { 'PASS' }
    Write-Host "[PaRuX local validation] Requested builds/tests completed: $($results.status). Results: $ResultsDirectory" -ForegroundColor Green
    Write-Host '[PaRuX local validation] NOT COVERED: physical gamepad, actual Playnite/game processes, HDR/eGPU and package signing.'
    Write-Host '[PaRuX local validation] Gaming Return to AI native acceptance: NOT RUN. See GAMING-RETURN-TO-AI-ACCEPTANCE.md.'
} catch {
    $results.status = 'FAIL'
    throw
} finally {
    try {
        $results.completedUtc = [DateTime]::UtcNow.ToString('o')
        $results | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $ResultsDirectory 'run-summary.json') -Encoding UTF8
    } finally { Pop-Location }
}
