# Inert script-boundary fixtures. Never invoke a native test executable.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script = Join-Path $PSScriptRoot 'run-native-dpi-scale.ps1'
$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw ('Runner parse failed: ' + $errors[0].Message) }
$code = $ast.Extent.Text
$checks = 0

$refused = $false
try { $null = & $script -Scale 100 -ExactSourceCommit ('a' * 40) }
catch { $refused = $_.Exception.Message -like '*No tests were started*' }
if (!$refused) { throw 'The runner proceeded without the explicit execution opt-in.' }
$checks++

$helper = $ast.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Invoke-IsolatedDpiTestHost'
}, $false)
if ($null -eq $helper) { throw 'The bounded test-host invocation is absent.' }
. ([scriptblock]::Create($helper.Extent.Text))

$target = [EnvironmentVariableTarget]::Process
$scoped = @('PARUX_DPI_INERT_AMBIENT_FIXTURE', 'PARUX_UI_APP_PATH', 'PARUX_SERVER_PATH',
    'PARUX_BIC06_EXPECTED_DPI_SCALE', 'DOTNET_PROCESSOR_COUNT', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'VSTEST_DISABLE_TELEMETRY')
$initial = @{}
foreach ($name in $scoped) { $initial[$name] = [Environment]::GetEnvironmentVariable($name, $target) }
try {
    [Environment]::SetEnvironmentVariable($scoped[0], 'do-not-inherit', $target)
    [Environment]::SetEnvironmentVariable('PARUX_UI_APP_PATH', 'previous-app', $target)
    [Environment]::SetEnvironmentVariable('PARUX_BIC06_EXPECTED_DPI_SCALE', '150', $target)
    [Environment]::SetEnvironmentVariable('PARUX_SERVER_PATH', $null, $target)
    [Environment]::SetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', '1', $target)

    function Invoke-InertDpiTestHost {
        if ([Environment]::GetEnvironmentVariable($scoped[0], $target) -or
            $env:PARUX_UI_APP_PATH -cne 'fixed-app' -or $env:PARUX_SERVER_PATH -cne 'fixed-core' -or
            $env:PARUX_BIC06_EXPECTED_DPI_SCALE -cne '125' -or $env:DOTNET_PROCESSOR_COUNT -cne '1' -or
            $env:DOTNET_CLI_TELEMETRY_OPTOUT -cne '1' -or $env:VSTEST_DISABLE_TELEMETRY -cne '1' -or
            ($args -join '|') -cne 'vstest|fixed-assembly|/TestCaseFilter:fixture') {
            throw 'Unexpected environment or arguments reached the inert test host.'
        }
        $script:calls++
        $global:LASTEXITCODE = $script:mockExit
    }

    $script:calls = 0
    foreach ($script:mockExit in @(0, 7)) {
        $failed = $false
        try {
            Invoke-IsolatedDpiTestHost 'Invoke-InertDpiTestHost' 'fixed-app' 'fixed-core' '125' @('vstest', 'fixed-assembly', '/TestCaseFilter:fixture')
        } catch {
            if ($_.Exception.Message -cnotlike '*did not complete successfully*') { throw }
            $failed = $true
        }
        if ($failed -ne ($mockExit -ne 0) -or [Environment]::GetEnvironmentVariable($scoped[0], $target) -cne 'do-not-inherit' -or
            $env:PARUX_UI_APP_PATH -cne 'previous-app' -or $env:PARUX_BIC06_EXPECTED_DPI_SCALE -cne '150' -or
            [Environment]::GetEnvironmentVariable('PARUX_SERVER_PATH', $target) -or $env:DOTNET_PROCESSOR_COUNT -cne '1') {
            throw 'The runner leaked its environment on success or failure.'
        }
        $checks++
    }
    if ($calls -ne 2) { throw 'Unexpected inert launch count.' }
} finally {
    foreach ($name in $scoped) { [Environment]::SetEnvironmentVariable($name, $initial[$name], $target) }
}

$binding = $ast.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Assert-DpiScaleMatchesCapture'
}, $false)
if ($null -eq $binding) { throw 'The fresh receipt binding is absent.' }
. ([scriptblock]::Create($binding.Extent.Text))
$start = [DateTimeOffset]'2026-02-01T10:12:00Z'
$end = $start.AddMinutes(2)
foreach ($case in @('matched', 'foreign-scale', 'wrong-assembly', 'wrong-exe', 'expired', 'future', 'missing-cell', 'matrix')) {
    $receipt = [pscustomobject]@{
        status = 'SINGLE_SCALE_EVIDENCE_REVIEWED'; matrix = 'NOT RUN'
        scale = [pscustomobject]@{
            scalePercent = 125; cases = 8; runStartedUtc = $start.AddSeconds(1).ToString('o')
            runFinishedUtc = $end.AddSeconds(-1).ToString('o')
            observedDesktopFiles = [pscustomobject]@{ executableSha256 = 'a' * 64; assemblySha256 = 'b' * 64 }
        }
    }
    switch ($case) {
        'foreign-scale' { $receipt.scale.scalePercent = 100 }
        'wrong-assembly' { $receipt.scale.observedDesktopFiles.assemblySha256 = 'c' * 64 }
        'wrong-exe' { $receipt.scale.observedDesktopFiles.executableSha256 = 'c' * 64 }
        'expired' { $receipt.scale.runStartedUtc = $start.AddSeconds(-1).ToString('o') }
        'future' { $receipt.scale.runFinishedUtc = $end.AddSeconds(1).ToString('o') }
        'missing-cell' { $receipt.scale.cases = 7 }
        'matrix' { $receipt.matrix = 'EVIDENCE_COMPLETE' }
    }
    $failed = $false
    try { Assert-DpiScaleMatchesCapture $receipt 125 ('a' * 64) ('b' * 64) $start $end }
    catch {
        if ($_.Exception.Message -cnotlike '*did not match the current capture*') { throw }
        $failed = $true
    }
    if ($failed -ne ($case -cne 'matched')) { throw "Incorrect acceptance for synthetic case: $case" }
    $checks++
}

$launch = $code.Substring($code.IndexOf('    $prefix = ''FullyQualifiedName=', [StringComparison]::Ordinal))
$required = @(
    'Every_workspace_is_reachable_by_mouse_and_keyboard_at_each_window_size',
    'Collapsed_navigation_pane_keeps_every_workspace_reachable_and_can_be_reopened',
    'Corporate_workspaces_are_reachable_in_the_same_window_matrix'
)
foreach ($method in $required) { if (!$launch.Contains("'$method'")) { throw 'A required exact test method is missing.' } }
if ($launch -cnotmatch '\$arguments = @\(''vstest'', \$ui' -or
    $launch -cnotmatch '/TestCaseFilter:\$filter' -or
    $code -cnotmatch 'Global\\PaRuX\.ServerThrottled\.Validation\.v1' -or
    $launch -notlike '*verify-native-dpi-evidence.ps1* -SingleScale $Scale*' -or
    $launch -notlike "*matrix = 'NOT RUN'*" -or $launch -like '*dotnet build*' -or $launch -like '*dotnet restore*') {
    throw 'The fixed owner-run VSTest or verification boundary changed.'
}
$checks++
Write-Host "$checks synthetic capture-runner checks passed; native FlaUI and DPI NOT RUN."
