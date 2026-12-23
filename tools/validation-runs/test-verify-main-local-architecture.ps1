# Tests architecture and smoke admission without running any native acceptance.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$helper = Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1'
. $helper
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$invocations = @(
    @{ Path = (Join-Path $PSScriptRoot 'verify-main-local.ps1'); Args = @{ ResultsDirectory = 'unused' }; Before = '$root' },
    @{ Path = (Join-Path $PSScriptRoot 'run-server-tests-throttled.ps1'); Args = @{ Configuration = 'Release' }; Before = '$repo' },
    @{ Path = (Join-Path $PSScriptRoot 'verify-corporate-package-local.ps1'); Args = @{}; Before = '$identity' },
    @{ Path = (Join-Path $repo 'scripts/verify-release-assets.ps1'); Args = @{ Version = '0.0.0' }; Before = '$installerDirectoryOverridden' },
    @{ Path = (Join-Path $repo 'scripts/test-msi.ps1'); Args = @{ CurrentMsi = 'unused.msi' }; Before = '$identity' }
)
foreach ($runner in $invocations) {
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($runner.Path, [ref]$null, [ref]$errors)
    if ($errors.Count) { throw "Runner parse errors: $errors" }
    # Only code that always runs counts: a guard or boundary inside a function or an optional branch proves nothing here.
    $always = {
        param($node)
        for ($up = $node.Parent; $up; $up = $up.Parent) {
            if ($up -is [System.Management.Automation.Language.FunctionDefinitionAst] -or
                $up -is [System.Management.Automation.Language.IfStatementAst]) { return $false }
        }
        return $true
    }
    $commands = @($ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -ceq 'Assert-PaRuXNativeWindowsAmd64'
    }, $true) | Where-Object { & $always $_ })
    $boundary = $ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
            $node.Left.Extent.Text -ceq $runner.Before
    }, $true) | Where-Object { & $always $_ } | Select-Object -First 1
    if ($commands.Count -ne 1 -or -not $boundary -or $commands[0].Extent.StartOffset -ge $boundary.Extent.StartOffset) {
        throw 'A native runner does not check the shared architecture guard before its native work.'
    }
}

# The read-only MSI pair inspection returns before the lifecycle guard, so its native reader needs its own.
if ([IO.File]::ReadAllText($invocations[4].Path) -cnotmatch
    'Assert-PaRuXNativeWindowsAmd64\s+\$reader = \{ Read-MsiMetadataOnly') {
    throw 'The MSI pair inspection does not check the shared architecture guard before its native reader.'
}

$throttled = [IO.File]::ReadAllText($invocations[1].Path)
$gateCall = $throttled.IndexOf("Enter-PaRuXThrottledRun -Name 'Global\PaRuX.ServerThrottled.Validation.v1'", [StringComparison]::Ordinal)
if ($gateCall -lt 0 -or $gateCall -gt $throttled.IndexOf('New-Item', [StringComparison]::Ordinal) -or
    -not $throttled.Contains('try { $runGate.ReleaseMutex() }')) {
    throw 'The full diagnostic must take its cross-checkout lease before evidence or native work.'
}

$wrapper = [IO.File]::ReadAllText($invocations[0].Path)
if (-not $wrapper.Contains("'run-server-tests-throttled.ps1') -Configuration Release") -or
    -not $wrapper.Contains('Read-PaRuXCompletedThrottleSummary') -or $wrapper.Contains('server-full.trx')) {
    throw 'The combined runner no longer delegates full server work to the checked Release/x64 throttle.'
}

# Verify the cross-process handoff without running either native phase.
function Assert-ValidationPhaseLease([string]$Source) {
    $parseErrors = $null
    $tree = [System.Management.Automation.Language.Parser]::ParseInput($Source, [ref]$null, [ref]$parseErrors)
    if (@($parseErrors).Count -ne 0) { throw 'Invalid validation leader syntax.' }
    $commands = @($tree.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true))
    $enter = @($commands | Where-Object { $_.GetCommandName() -ceq 'Enter-PaRuXThrottledRun' })
    $leave = @($commands | Where-Object { $_.GetCommandName() -ceq 'Exit-PaRuXThrottledRun' })
    $child = @($commands | Where-Object { $_.Extent.Text.Contains("'run-server-tests-throttled.ps1') -Configuration Release -InvocationId") })
    $build = @($commands | Where-Object { $_.Extent.Text.StartsWith("Invoke-Checked 'Restore server tests'") })
    $ui = @($commands | Where-Object { $_.Extent.Text.StartsWith("Invoke-Checked 'Restore WinUI UI tests'") })
    $receipt = @($commands | Where-Object { $_.GetCommandName() -ceq 'Read-PaRuXCompletedThrottleSummary' })
    if ($enter.Count -ne 2 -or $leave.Count -ne 2 -or $child.Count -ne 1 -or $build.Count -ne 1 -or
        $ui.Count -ne 1 -or $receipt.Count -ne 1 -or
        $enter[0].Extent.StartOffset -ge $build[0].Extent.StartOffset -or
        $build[0].Extent.StartOffset -ge $leave[0].Extent.StartOffset -or
        $leave[0].Extent.StartOffset -ge $child[0].Extent.StartOffset -or
        $child[0].Extent.StartOffset -ge $enter[1].Extent.StartOffset -or
        $enter[1].Extent.StartOffset -ge $receipt[0].Extent.StartOffset -or
        $receipt[0].Extent.StartOffset -ge $ui[0].Extent.StartOffset -or
        $ui[0].Extent.StartOffset -ge $leave[1].Extent.StartOffset -or
        -not $receipt[0].Extent.Text.Contains('-ExpectedInvocationId $invocationId') -or
        -not $Source.Contains("`$validationSlot = 'Global\PaRuX.ServerThrottled.Validation.v1'")) {
        throw 'Prepare, child and continuation must share a guarded phase with an exact child receipt.'
    }
}
Assert-ValidationPhaseLease $wrapper
foreach ($mutant in @(
    $wrapper.Replace('Enter-PaRuXThrottledRun -Name $validationSlot', 'Get-Date'),
    $wrapper.Replace('-ExpectedInvocationId $invocationId', '')
)) {
    $accepted = $true
    try { Assert-ValidationPhaseLease $mutant } catch { $accepted = $false }
    if ($accepted) { throw 'Missing phase or receipt ownership was not detected.' }
}
Write-Host 'Shared validation phases and exact child invocation requirement verified without native execution.'

# The local focused runner must exercise publication of an inert ZIP on Windows,
# but that evidence must not remove the independent Corporate machine requirement.
if ([regex]::Matches($wrapper, "'CorporateBackupExportCopyTests'").Count -ne 1 -or
    -not $wrapper.Contains('-RequiredClasses $focusedClasses') -or
    -not $wrapper.Contains("'Corporate clean PC'")) {
    throw 'The combined runner must exercise backup copy regressions without certifying a Corporate clean PC.'
}

# The filtered UI lane is a closed set of exact, positively reviewed Facts.
# Inspect but do not execute the native runner, its restore, or its tests.
$uiAst = [System.Management.Automation.Language.Parser]::ParseFile($invocations[0].Path, [ref]$null, [ref]$null)
$uiFactList = $uiAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left.Extent.Text -ceq '$uiSmokeFacts'
}, $true)
if (-not $uiFactList) { throw 'The smoke runner is missing its closed Fact list.' }
$uiFacts = @($uiFactList.Right.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.StringConstantExpressionAst]
}, $true) | ForEach-Object { $_.Value })
$allowedUiClasses = @('SmokeTests', 'KeyboardTraversalCoverageTests', 'LocalOnlyAndGamingHonestyCoverageTests',
    'WorkspaceNavigationCoverageTests', 'SettingsCategoriesCoverageTests', 'SignInAppListUiTests')
$signInFact = 'PaRuX.UITests.Tests.SignInAppListUiTests.Disabled_sign_in_list_adds_edits_and_removes_an_inert_fixture'
if ($uiFacts.Count -lt $allowedUiClasses.Count -or $uiFacts -cnotcontains $signInFact) {
    throw 'The smoke lane must retain smoke classes and the inert sign-in Fact.'
}
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$seenClasses = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($fact in $uiFacts) {
    if ($fact -cnotmatch '^PaRuX\.UITests\.Tests\.(\w+)\.(\w+)$' -or
        $allowedUiClasses -cnotcontains $Matches[1] -or -not $seen.Add($fact)) {
        throw "Unreviewed, non-exact or duplicate UI smoke selection: $fact"
    }
    $className = $Matches[1]
    $method = [regex]::Escape($Matches[2])
    [void]$seenClasses.Add($className)
    $source = [IO.File]::ReadAllText((Join-Path $repo "tests/PaRuX.UITests/Tests/$className.cs"))
    $marker = if ($fact -ceq $signInFact) { '' } else { '[^\r\n]*Trait\("Category", "Smoke"\)' }
    if ($source -cnotmatch "(?m)^\s*\[Fact${marker}[^\r\n]*\]\s*public (?:async )?(?:void|Task) $method\(") {
        throw "The reviewed UI smoke selection must still be an eligible Fact: $fact"
    }
}
if (-not $seenClasses.SetEquals([string[]]$allowedUiClasses)) { throw 'A required UI smoke class lost coverage.' }
$uiRun = @($uiAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -ceq 'Invoke-VerifiedSuite' -and
        $node.Extent.Text.Contains("'ui-smoke.trx'")
}, $true))
if ($uiRun.Count -ne 1 -or -not $uiRun[0].Extent.Text.Contains("'--filter', " + '$uiSmokeFilter') -or
    -not $uiRun[0].Extent.Text.Contains('-RequireAllExecuted -RequiredTests $uiSmokeFacts') -or
    -not $wrapper.Contains('$uiSmokeFilter = ($uiSmokeFacts | ForEach-Object { "FullyQualifiedName=$_" }) -join ''|''')) {
    throw 'UI smoke execution and exact TRX evidence must use the same closed Fact list.'
}
$dpiEntries = @($uiAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.HashtableAst]
}, $true) | ForEach-Object { $_.KeyValuePairs } | Where-Object { $_.Item1.Extent.Text -ceq 'nativeDpiMatrix' })
if ($dpiEntries.Count -ne 1 -or $dpiEntries[0].Item2.Extent.Text -cne "'NOT RUN'" -or
    [regex]::Matches($wrapper, '\bnativeDpiMatrix\b').Count -ne 1) {
    throw 'A smoke run cannot certify the separate native DPI matrix.'
}
Write-Host "Verified $($uiFacts.Count) exact UI smoke Facts and separate DPI NOT RUN evidence."

# A Windows AppContainer smoke receipt is not an egress or resident-worker proof.
foreach ($key in @('appContainerEgressNative', 'privateResidentMediaIsolationNative')) {
    $entries = @($uiAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.HashtableAst]
    }, $true) | ForEach-Object { $_.KeyValuePairs } | Where-Object { $_.Item1.Extent.Text -ceq $key })
    if ($entries.Count -ne 1 -or $entries[0].Item2.Extent.Text -cne "'NOT RUN'" -or
        [regex]::Matches($wrapper, ('\b' + [regex]::Escape($key) + '\b')).Count -ne 1) {
        throw "$key must remain separately NOT RUN in the combined smoke report."
    }
}
if (-not $wrapper.Contains('AppContainer egress and private resident media isolation: NOT RUN. Workspace smoke does not prove either boundary.')) {
    throw 'The combined runner must communicate the missing native isolation observations.'
}
Write-Host 'AppContainer egress and resident media isolation are not certified by the workspace smoke.'


function Assert-UnrunPairedIncognitoLane([System.Management.Automation.Language.Ast]$Ast, [string]$Source) {
    $entries = @($Ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.HashtableAst]
    }, $true) | ForEach-Object { $_.KeyValuePairs } |
        Where-Object { $_.Item1.Extent.Text -ceq 'pairedIncognitoIsolationNative' })
    if ($entries.Count -ne 1 -or $entries[0].Item2.Extent.Text -cne "'NOT RUN'" -or
        [regex]::Matches($Source, '\bpairedIncognitoIsolationNative\b', 'IgnoreCase').Count -ne 1 -or
        -not $Source.Contains("'paired Windows/Android Incognito isolation'") -or
        -not $Source.Contains('Paired Windows/Android Incognito isolation: NOT RUN. Local suites do not test both physical clients.')) {
        throw 'Combined validation must never certify paired Windows/Android Incognito isolation.'
    }
}
Assert-UnrunPairedIncognitoLane $uiAst $wrapper
foreach ($mutant in @(
    $wrapper.Replace("pairedIncognitoIsolationNative = 'NOT RUN'", "pairedIncognitoIsolationNative = 'PASS'"),
    ($wrapper + "`n" + '$results.pairedIncognitoIsolationNative = $results.status'),
    $wrapper.Replace("'paired Windows/Android Incognito isolation'", "'Android device'")
)) {
    $mutantAst = [System.Management.Automation.Language.Parser]::ParseInput($mutant, [ref]$null, [ref]$null)
    $accepted = $true
    try { Assert-UnrunPairedIncognitoLane $mutantAst $mutant }
    catch { $accepted = $false }
    if ($accepted) { throw 'A report could silently overstate or omit paired Incognito acceptance.' }
}
Write-Host 'Paired Windows/Android Incognito is NOT RUN; false success, reassignment and missing coverage rejected.'

$amd64 = 0x8664
$arm64 = 0xaa64
$x86 = 0x014c
if (-not (Test-PaRuXNativeAmd64 -ProcessMachine 0 -NativeMachine $amd64)) {
    throw 'A native AMD64 process was rejected by the pure predicate.'
}
foreach ($sample in @(
    @{ Process = $x86; Os = $amd64 },    # WOW PowerShell on x64
    @{ Process = 0; Os = $arm64 },       # native ARM64 (or emulation reported as not WOW)
    @{ Process = $amd64; Os = $arm64 },  # emulated x64 explicitly reported
    @{ Process = $x86; Os = $arm64 },
    @{ Process = 0; Os = $x86 },
    @{ Process = 0; Os = 0 },
    @{ Process = 0xabcd; Os = $amd64 }
)) {
    if (Test-PaRuXNativeAmd64 -ProcessMachine $sample.Process -NativeMachine $sample.Os) {
        throw "Unsupported or ambiguous machine pair was accepted: process=$($sample.Process), OS=$($sample.Os)"
    }
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    $output = Join-Path ([System.IO.Path]::GetTempPath()) ('parux-native-refusal-' + [Guid]::NewGuid().ToString('N'))
    $invocations[0].Args.ResultsDirectory = $output
    $oldArchitecture = $env:PROCESSOR_ARCHITECTURE
    $oldWowArchitecture = $env:PROCESSOR_ARCHITEW6432
    try {
        $env:PROCESSOR_ARCHITECTURE = 'AMD64'
        $env:PROCESSOR_ARCHITEW6432 = 'AMD64'
        foreach ($runner in $invocations) {
            $runnerArgs = $runner.Args
            $refused = $false
            try { & $runner.Path @runnerArgs }
            catch {
                if ($_.Exception.Message -notlike '*requires Windows x64*') { throw }
                $refused = $true
            }
            if (-not $refused -or (Test-Path -LiteralPath $output)) {
                throw 'Non-Windows execution did not refuse before evidence writes.'
            }
        }
    } finally {
        $env:PROCESSOR_ARCHITECTURE = $oldArchitecture
        $env:PROCESSOR_ARCHITEW6432 = $oldWowArchitecture
    }
    Write-Host 'Non-Windows runner refused before evidence writes, even with misleading architecture environment.'
}
Write-Host 'Architecture predicate verified; Windows architecture probe and native acceptance NOT RUN.'
