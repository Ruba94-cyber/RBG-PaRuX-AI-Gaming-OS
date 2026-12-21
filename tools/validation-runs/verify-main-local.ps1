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
. (Join-Path $PSScriptRoot 'assert-unified-local-pilot-inputs.ps1')
Assert-PaRuXUnifiedLocalPilotInputs
. (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
Assert-PaRuXNativeWindowsAmd64
if ($UiSmoke) {
    . (Join-Path $PSScriptRoot 'require-ui-smoke-session.ps1')
    Assert-PaRuXUiSmokeSession
}

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$workflowRoot = Join-Path $root '.github\workflows'
if (Test-Path $workflowRoot) {
    $workflows = @(Get-ChildItem $workflowRoot -File -Recurse -ErrorAction SilentlyContinue)
    if ($workflows.Count -gt 0) { throw 'GitHub Actions workflow files are prohibited by PaRuX policy.' }
}

. (Join-Path $PSScriptRoot 'throttled-test-scope.ps1')
. (Join-Path $root 'scripts\pre-signing-receipt.ps1')
# Admit source before acquiring the validation lease, creating evidence or
# restoring/building. Plain diagnostic runs retain their existing dirty mode.
$fullSuiteSource = $null
if ($ExactSourceCommit) {
    Assert-PaRuXCandidateSource -RepoRoot $root -ExpectedCommit $ExactSourceCommit
}
if ($FullSuite) {
    $fullSuiteSource = Get-PaRuXThrottledSource -Repo $root
    if (-not $fullSuiteSource.Clean -or ($ExactSourceCommit -and $fullSuiteSource.Commit -cne $ExactSourceCommit)) {
        throw 'The throttled full suite requires an unchanged clean checkout before any build or report.'
    }
}

. (Join-Path $PSScriptRoot 'local-validation-output.ps1')
if ([string]::IsNullOrWhiteSpace($ResultsDirectory)) {
    $ResultsDirectory = Join-Path $root 'artifacts\local-validation'
}
$reviewedResultsRoot = Resolve-PaRuXLocalValidationOutput $ResultsDirectory -AllowMissing

$validationSlot = 'Global\PaRuX.ServerThrottled.Validation.v1'
$runGate = Enter-PaRuXThrottledRun -Name $validationSlot
try {
if ($ExactSourceCommit) {
    Assert-PaRuXCandidateSource -RepoRoot $root -ExpectedCommit $ExactSourceCommit
}
if ($null -ne $fullSuiteSource) {
    Assert-PaRuXThrottledSourceUnchanged -Repo $root -Expected $fullSuiteSource
}
$null = Resolve-PaRuXLocalValidationOutput $reviewedResultsRoot -AllowMissing
$ResultsDirectory = Join-Path $reviewedResultsRoot (
    [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ') + '-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $ResultsDirectory | Out-Null
$null = Resolve-PaRuXLocalValidationOutput $ResultsDirectory
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
. (Join-Path $PSScriptRoot 'foreground-validation-dotnet.ps1')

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
    nativeDpiMatrix = 'NOT RUN' # Separate verifier: verify-native-dpi-evidence.ps1.
    # Smoke checks workspace execution and synthetic environment scrubbing, not sockets or resident media.
    appContainerEgressNative = 'NOT RUN'
    privateResidentMediaIsolationNative = 'NOT RUN'
    pairedIncognitoIsolationNative = 'NOT RUN' # Requires both physical clients; never credited by a local suite.
    notCovered = @('physical controller', 'real Playnite/game', 'HDR/eGPU', 'Gaming Return to AI native acceptance', 'native installer lifecycle',
        'Corporate clean PC', 'Android physical device', 'paired Windows/Android Incognito isolation', 'native DPI matrix', 'AppContainer egress', 'private resident media isolation', 'signing')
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
    $null = Resolve-PaRuXLocalValidationOutput $ResultsDirectory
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
    $results.suites[$Key].status = if ($proof.notExecuted -gt 0) { 'PASS_WITH_SKIPS' } else { 'PASS' }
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
    if ($null -ne $fullSuiteSource) {
        Assert-PaRuXThrottledSourceUnchanged -Repo $root -Expected $fullSuiteSource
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
        # Synthetic temporary ZIP and native-file ACL on Windows, not Corporate clean-PC acceptance.
        'CorporateBackupExportCopyTests',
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
        Invoke-VerifiedSuite 'Real Windows AppContainer smoke (workspace and environment only)' 'sandbox' 'appcontainer-smoke.trx' @(
            'test', $serverTests, '-c', 'Release', '-p:Platform=x64', '--no-build', '--no-restore',
            '--filter', $sandboxFilter, '--blame-hang', '--blame-hang-timeout', '4m'
        ) -RequireAllExecuted -RequiredTests $sandboxFacts
    }

    if ($FullSuite) {
        $results.lastStage = 'Throttled full server diagnostic'
        $proofName = 'server-throttled-summary.json'
        $results.suites['serverFull'] = [ordered]@{ status = 'FAIL'; report = $proofName; counters = $null }
        . (Join-Path $PSScriptRoot 'throttled-batch-proof.ps1')
        $throttledSource = $fullSuiteSource
        Assert-PaRuXThrottledSourceUnchanged -Repo $root -Expected $throttledSource
        if ($throttledSource.Commit -cne $results.sourceCommit) {
            throw 'The throttled full suite source differs from the original validation source.'
        }
        $pwsh = Get-Command pwsh -CommandType Application -ErrorAction Stop | Select-Object -First 1
        $notBefore = [DateTimeOffset]::UtcNow
        $invocationId = [Guid]::NewGuid().ToString('N')
        # Hand off to the independently guarded child. Do no validation work while
        # unowned; a competing runner at either boundary blocks this invocation.
        # Affinity and priority remain isolated in the child PowerShell.
        Exit-PaRuXThrottledRun -Lease ([ref]$runGate)
        & $pwsh.Source -NoLogo -NoProfile -File (Join-Path $PSScriptRoot 'run-server-tests-throttled.ps1') -Configuration Release -InvocationId $invocationId
        if ($LASTEXITCODE -ne 0) { throw "Throttled full server diagnostic failed or was blocked (exit $LASTEXITCODE)." }
        $runGate = Enter-PaRuXThrottledRun -Name $validationSlot
        Assert-PaRuXThrottledSourceUnchanged -Repo $root -Expected $throttledSource
        $throttledRoot = Join-Path $root (Get-PaRuXThrottleOutputPath -Source $throttledSource -Configuration Release)
        $reportFile = Get-Item -LiteralPath (Join-Path $throttledRoot 'throttled-summary.json') -ErrorAction Stop
        if ($reportFile.PSIsContainer -or ($reportFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $reportFile.Length -lt 1 -or $reportFile.Length -gt 262144) { throw 'Invalid throttled summary file.' }
        $summaryText = [IO.File]::ReadAllText($reportFile.FullName)
        $proof = Read-PaRuXCompletedThrottleSummary -Text $summaryText -ExpectedCommit $throttledSource.Commit -NotBefore $notBefore -ExpectedInvocationId $invocationId
        if ($null -eq $proof) { throw 'The child did not produce fresh, complete throttled diagnostic evidence for this commit.' }
        $null = Resolve-PaRuXLocalValidationOutput $ResultsDirectory
        [IO.File]::WriteAllText((Join-Path $ResultsDirectory $proofName), $summaryText)
        $results.suites['serverFull'].status = $proof.status
        $results.suites['serverFull'].counters = $proof
    }

    if ($UiSmoke) {
        if (-not (Test-Path $uiTests)) { throw 'WinUI UI test project is missing.' }
        Write-Host '[PaRuX local validation] FlaUI tests require an interactive Windows desktop and may launch the application.'
        Invoke-Checked 'Restore WinUI UI tests' @('restore', $uiTests, '-p:Platform=x64', '--nologo')
        # This closed list admits only reviewed smoke Facts and the inert
        # sign-in fixture. Whole classes may also contain unrelated regression
        # tests; traits and inherited real-test opt-ins do not widen this lane.
        $uiSmokeFacts = @(
            'PaRuX.UITests.Tests.SmokeTests.Starts_with_the_real_main_window',
            'PaRuX.UITests.Tests.SmokeTests.Chat_composer_accepts_a_prompt',
            'PaRuX.UITests.Tests.SmokeTests.Chat_model_routing_explanation_is_reachable_and_has_an_accessible_empty_state',
            'PaRuX.UITests.Tests.SmokeTests.Quick_model_compare_is_advanced_only_and_accessible',
            'PaRuX.UITests.Tests.SmokeTests.Simple_chat_code_folder_picker_opens',
            'PaRuX.UITests.Tests.SmokeTests.New_chat_resets_the_composer',
            'PaRuX.UITests.Tests.SmokeTests.Settings_is_reachable',
            'PaRuX.UITests.Tests.SmokeTests.Projects_is_reachable',
            'PaRuX.UITests.Tests.SmokeTests.Model_hub_is_reachable',
            'PaRuX.UITests.Tests.SmokeTests.Advanced_tools_navigation_routes_to_the_tools_page_when_invoked',
            'PaRuX.UITests.Tests.SmokeTests.Settings_controls_have_stable_automation_ids',
            'PaRuX.UITests.Tests.SmokeTests.Integrations_page_shows_gateway_state_and_every_supported_client',
            'PaRuX.UITests.Tests.SmokeTests.Chat_header_offers_Return_to_AI_while_paused_by_Gaming_and_clicking_it_lifts_the_pause',
            'PaRuX.UITests.Tests.SmokeTests.Gaming_settings_status_control_is_reachable',
            'PaRuX.UITests.Tests.KeyboardTraversalCoverageTests.Arrow_keys_navigate_between_workspace_navigation_items_with_focus_and_on_screen_bounds',
            'PaRuX.UITests.Tests.KeyboardTraversalCoverageTests.Space_key_activates_focused_navigation_item_and_focused_settings_category_button',
            'PaRuX.UITests.Tests.KeyboardTraversalCoverageTests.Enter_key_activates_focused_settings_category_button_restoring_general_category',
            'PaRuX.UITests.Tests.KeyboardTraversalCoverageTests.Tab_from_navigation_into_chat_reaches_first_interactive_control_and_shift_tab_returns',
            'PaRuX.UITests.Tests.KeyboardTraversalCoverageTests.Tab_from_navigation_into_settings_reaches_first_interactive_control_and_shift_tab_returns',
            'PaRuX.UITests.Tests.KeyboardTraversalCoverageTests.Tab_from_navigation_into_model_hub_reaches_first_interactive_control_and_shift_tab_returns',
            'PaRuX.UITests.Tests.KeyboardTraversalCoverageTests.Escape_key_closes_open_in_app_help_dialog_and_restores_focus_to_invoking_control',
            'PaRuX.UITests.Tests.LocalOnlyAndGamingHonestyCoverageTests.Gaming_status_in_privacy_settings_is_reachable_and_shows_ready_state_word',
            'PaRuX.UITests.Tests.LocalOnlyAndGamingHonestyCoverageTests.Gaming_orchestrator_status_control_in_settings_is_reachable_and_shows_state_word',
            'PaRuX.UITests.Tests.LocalOnlyAndGamingHonestyCoverageTests.Provider_credential_check_is_optional_off_by_default_and_does_not_enable_cloud_chat',
            'PaRuX.UITests.Tests.LocalOnlyAndGamingHonestyCoverageTests.Provider_check_requires_explicit_save_and_can_be_turned_off_without_contacting_a_provider',
            'PaRuX.UITests.Tests.LocalOnlyAndGamingHonestyCoverageTests.Chat_header_paused_state_wording_is_consistent_with_settings_gaming_active_state',
            'PaRuX.UITests.Tests.LocalOnlyAndGamingHonestyCoverageTests.Chat_header_and_settings_revert_to_ready_when_gaming_mode_cleared',
            'PaRuX.UITests.Tests.LocalOnlyAndGamingHonestyCoverageTests.No_visible_text_in_chat_or_model_hub_claims_ai_runs_in_cloud_by_default',
            'PaRuX.UITests.Tests.LocalOnlyAndGamingHonestyCoverageTests.Settings_privacy_and_agent_sections_reinforce_local_only_honesty',
            'PaRuX.UITests.Tests.WorkspaceNavigationCoverageTests.Simple_mode_navigation_opens_every_workspace_with_landmark_and_selection',
            'PaRuX.UITests.Tests.WorkspaceNavigationCoverageTests.Advanced_mode_navigation_opens_every_advanced_workspace_with_landmark_and_selection',
            'PaRuX.UITests.Tests.SettingsCategoriesCoverageTests.Default_category_is_General_with_its_sections_visible_and_other_categories_hidden',
            'PaRuX.UITests.Tests.SettingsCategoriesCoverageTests.Category_rail_contains_every_category_button_defined_in_SettingsCategories',
            'PaRuX.UITests.Tests.SettingsCategoriesCoverageTests.Switching_to_each_category_shows_its_section_and_hides_other_categories',
            'PaRuX.UITests.Tests.SettingsCategoriesCoverageTests.Switching_categories_back_and_forth_keeps_selected_category_consistent',
            'PaRuX.UITests.Tests.SignInAppListUiTests.Disabled_sign_in_list_adds_edits_and_removes_an_inert_fixture'
        )
        $uiSmokeFilter = ($uiSmokeFacts | ForEach-Object { "FullyQualifiedName=$_" }) -join '|'
        Invoke-VerifiedSuite 'WinUI UI smoke tests (interactive desktop only)' 'ui' 'ui-smoke.trx' @(
            'test', $uiTests, '-c', 'Release', '-p:Platform=x64', '--no-restore', '--filter', $uiSmokeFilter
        ) -RequireAllExecuted -RequiredTests $uiSmokeFacts
    }

    if ($results.sourceCommit) {
        $results.lastStage = 'Validate source identity'
        $endHead = & git rev-parse --verify HEAD
        if ($LASTEXITCODE -ne 0 -or $endHead -ne $results.sourceCommit) { throw 'Source commit changed during validation.' }
        $endTracked = @(& git status --porcelain --untracked-files=no)
        if ($LASTEXITCODE -ne 0) { throw 'Final tracked tree status could not be resolved.' }
        $results.trackedTreeClean = $results.trackedTreeClean -and ($endTracked.Count -eq 0)
    }
    if ($null -ne $fullSuiteSource) {
        $results.lastStage = 'Validate unchanged clean throttled source'
        Assert-PaRuXThrottledSourceUnchanged -Repo $root -Expected $fullSuiteSource
    }
    if ($ExactSourceCommit) {
        $results.lastStage = 'Verify exact clean source after validation'
        Assert-PaRuXCandidateSource -RepoRoot $root -ExpectedCommit $ExactSourceCommit
        $results.exactSourceVerified = $true
    }
    $results.status = if ($results.suites['focused'].status -eq 'PASS_WITH_SKIPS' -or
        ($FullSuite -and $results.suites['serverFull'].status -eq 'PASS_WITH_SKIPS')) { 'PASS_WITH_SKIPS' } else { 'PASS' }
    Write-Host "[PaRuX local validation] Requested builds/tests completed: $($results.status). Results: $ResultsDirectory" -ForegroundColor Green
    Write-Host '[PaRuX local validation] NOT COVERED: physical gamepad, actual Playnite/game processes, HDR/eGPU and package signing.'
    Write-Host '[PaRuX local validation] Gaming Return to AI native acceptance: NOT RUN. See GAMING-RETURN-TO-AI-ACCEPTANCE.md.'
    Write-Host '[PaRuX local validation] Native DPI matrix: NOT RUN. See verify-native-dpi-evidence.ps1.'
    Write-Host '[PaRuX local validation] AppContainer egress and private resident media isolation: NOT RUN. Workspace smoke does not prove either boundary.'
    Write-Host '[PaRuX local validation] Paired Windows/Android Incognito isolation: NOT RUN. Local suites do not test both physical clients.'
} catch {
    $results.status = 'FAIL'
    throw
} finally {
    try {
        $results.completedUtc = [DateTime]::UtcNow.ToString('o')
        $null = Resolve-PaRuXLocalValidationOutput $ResultsDirectory
        $results | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $ResultsDirectory 'run-summary.json') -Encoding UTF8
    } finally { Pop-Location }
}
} finally {
    Exit-PaRuXThrottledRun -Lease ([ref]$runGate)
}
