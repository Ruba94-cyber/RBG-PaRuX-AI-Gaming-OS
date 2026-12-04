# Local-only integrated PaRuX verification. No GitHub Actions, release, signing, or user-data cleanup.
# Example: powershell -File tools/validation-runs/verify-main-local.ps1 -FullSuite -SandboxSmoke -ExactSourceCommit <full-sha>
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
if ([System.Environment]::OSVersion.Platform -ne [System.PlatformID]::Win32NT) {
    throw 'PaRuX native acceptance requires Windows x64. This script does not simulate a Windows run.'
}
function Test-PaRuXNativeAmd64([UInt16]$ProcessMachine, [UInt16]$NativeMachine) {
    # IsWow64Process2 returns UNKNOWN for a native process. AMD64 is the
    # native machine, not the architecture an ARM64 emulator presents.
    return $NativeMachine -eq 0x8664 -and $ProcessMachine -eq 0
}

# Use the same Windows API from Desktop PowerShell 5.1 and PowerShell 7.
# Framework RuntimeInformation and environment variables are not trusted
# for native OS vs WOW/emulated process identity.
$architectureProbe = @'
using System;
using System.Runtime.InteropServices;

namespace PaRuX.LocalValidation
{
    public static class WindowsArchitecture
    {
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        public static bool TryRead(out ushort processMachine, out ushort nativeMachine)
        {
            return IsWow64Process2(GetCurrentProcess(), out processMachine, out nativeMachine);
        }
    }
}
'@
[UInt16]$processMachine = 0
[UInt16]$nativeMachine = 0
try {
    if (-not ('PaRuX.LocalValidation.WindowsArchitecture' -as [type])) {
        Add-Type -TypeDefinition $architectureProbe -Language CSharp -ErrorAction Stop
    }
    $observed = [PaRuX.LocalValidation.WindowsArchitecture]::TryRead([ref]$processMachine, [ref]$nativeMachine)
} catch {
    throw 'PaRuX could not observe native Windows and runner architecture. Use a supported native Windows x64 host and x64 PowerShell.'
}
if (-not $observed) {
    throw 'PaRuX could not observe native Windows and runner architecture. Use a supported native Windows x64 host and x64 PowerShell.'
}
if (-not (Test-PaRuXNativeAmd64 -ProcessMachine $processMachine -NativeMachine $nativeMachine) -or
    -not [Environment]::Is64BitProcess) {
    throw 'PaRuX acceptance requires native AMD64 Windows and a native x64 PowerShell process. ARM64 and WOW/emulation are not accepted.'
}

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
    & $dotnet @Arguments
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
    $testLines = @(& $dotnet test $serverTests -c Release -p:Platform=x64 --no-build --no-restore --list-tests --nologo 2>&1)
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
        Invoke-VerifiedSuite 'Full server xUnit suite' 'serverFull' 'server-full.trx' @(
            'test', $serverTests, '-c', 'Release', '-p:Platform=x64', '--no-build', '--no-restore',
            '--blame-hang', '--blame-hang-timeout', '4m'
        )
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
    $results.status = 'PASS'
    Write-Host "[PaRuX local validation] Requested builds/tests completed successfully. Results: $ResultsDirectory" -ForegroundColor Green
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
