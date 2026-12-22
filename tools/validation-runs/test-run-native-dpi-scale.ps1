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
# Replay the exact pre-host admission, including the existing resident leaf
# checker, on an owned directory. Do not initialize the Windows runner.
. (Join-Path $PSScriptRoot '../../scripts/pre-signing-receipt.ps1')
$functions = @('Get-DpiRunBinaryDigest', 'Get-DpiCoreCompanionDigests', 'Assert-DpiCoreCompanionsUnchanged', 'Assert-DpiNotPortable')
foreach ($definition in $ast.FindAll({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -cin $functions
}, $false)) { . ([scriptblock]::Create($definition.Extent.Text)) }

$startAdmission = $code.IndexOf("    " + '$coreBefore = Get-DpiRunBinaryDigest', [StringComparison]::Ordinal)
$endAdmission = $code.IndexOf("    " + '$dotnet = (Get-Command', $startAdmission, [StringComparison]::Ordinal)
$checkedHost = $code.IndexOf('try { Invoke-IsolatedDpiTestHost', $endAdmission, [StringComparison]::Ordinal)
$afterCheck = $code.IndexOf('    Assert-DpiCoreCompanionsUnchanged $core $coreCompanions', $checkedHost, [StringComparison]::Ordinal)
$verifyScale = $code.IndexOf("    " + '$reviewed = &', $afterCheck, [StringComparison]::Ordinal)
if (!($startAdmission -ge 0 -and $endAdmission -gt $startAdmission -and $checkedHost -gt $endAdmission -and
      $afterCheck -gt $checkedHost -and $verifyScale -gt $afterCheck)) {
    throw 'Core companion custody must cross the actual existing test-host boundary before qualifying scale evidence.'
}
$admission = [scriptblock]::Create($code.Substring($startAdmission, $endAdmission - $startAdmission))
$readback = [scriptblock]::Create($code.Substring($afterCheck, $code.IndexOf("`n", $afterCheck) - $afterCheck))
$fixture = [IO.Directory]::CreateTempSubdirectory('parux-private-fixture-dpi-companions-').FullName
# The supplied fixture lives in our known portable test temp. The production
# fixed-Windows-root policy is not exercised or relaxed by this function.
function Get-PlainDpiRunDirectory([string]$Path) {
    if ($Path -cne $fixture) { throw 'Unexpected non-fixture directory was inspected.' }
    return $Path
}
try {
    $core = Join-Path $fixture 'PaRuX.Server.exe'
    $ui = Join-Path $fixture 'PaRuX.UITests.dll'
    $app = Join-Path $fixture 'PaRuX.exe'
    $names = @('PaRuX.Server.dll','PaRuX.Server.deps.json','PaRuX.Server.runtimeconfig.json')
    foreach ($path in @($core, $ui, $app) + @($names | ForEach-Object { Join-Path $fixture $_ })) {
        [IO.File]::WriteAllText($path, 'inert fixture file')
    }
    . $admission
    . $readback
    $checks++
    $schema = $code.IndexOf('        schemaVersion = 2', [StringComparison]::Ordinal)
    if ($schema -lt 0) { throw 'The exact capture receipt version is absent.' }
    $emit = $code.Substring($code.LastIndexOf('    [ordered]@{', $schema, [StringComparison]::Ordinal))
    $emit = $emit.Substring(0, $emit.IndexOf('} finally {', [StringComparison]::Ordinal))
    $ExactSourceCommit = 'a' * 40
    $review = @{ scale = @{ scalePercent = 125 } }
    $capture = (& ([scriptblock]::Create($emit))) | ConvertFrom-Json
    if ($capture.schemaVersion -ne 2 -or $capture.cleanSourceCommitObservedBeforeAndAfter -cne $ExactSourceCommit -or
        $capture.matrix -cne 'NOT RUN' -or $capture.artifactSourceIndependentlyAttested -or
        $capture.prebuiltCoreFiles.executableSha256 -cne $coreBefore -or
        $capture.prebuiltCoreFiles.assemblySha256 -cne $coreCompanions.assembly -or
        $capture.prebuiltCoreFiles.depsSha256 -cne $coreCompanions.deps -or
        $capture.prebuiltCoreFiles.runtimeConfigSha256 -cne $coreCompanions.runtimeConfig -or
        $capture.prebuiltUiAssemblySha256 -cne $uiBefore -or $capture.scaleReceipt.scalePercent -ne 125) {
        throw 'The single-scale capture did not preserve the already observed identities.'
    }
    $checks++
    foreach ($name in $names) {
        $path = Join-Path $fixture $name
        [IO.File]::Delete($path)
        $blocked = $false
        try { . $admission } catch { $blocked = $_.Exception.Message -like 'DPI capture BLOCKED:*' }
        if (!$blocked) { throw 'Missing companion reached the next capture stage.' }
        $checks++
        [IO.File]::WriteAllText($path, '')
        $blocked = $false
        try { . $admission } catch { $blocked = $_.Exception.Message -like 'DPI capture BLOCKED:*' }
        if (!$blocked) { throw 'Empty companion reached the next capture stage.' }
        $checks++
        [IO.File]::WriteAllText($path, 'inert fixture file')
        . $admission
        [IO.File]::WriteAllText($path, 'different payload!')
        $blocked = $false
        try { . $readback } catch { $blocked = $_.Exception.Message -like 'DPI capture BLOCKED:*changed*' }
        if (!$blocked) { throw 'Changed companion reached evidence qualification.' }
        $checks++
        [IO.File]::WriteAllText($path, 'inert fixture file')
    }

    $runtimePath = Join-Path $fixture 'PaRuX.Server.runtimeconfig.json'
    [IO.File]::WriteAllBytes($runtimePath, [byte[]]::new(65537))
    $blocked = $false
    try { . $admission } catch { $blocked = $_.Exception.Message -like 'DPI capture BLOCKED:*' }
    if (!$blocked) { throw 'Oversized runtime configuration reached the next capture stage.' }
    $checks++
    if (!$IsWindows) {
        [IO.File]::Delete($runtimePath)
        [void][IO.File]::CreateSymbolicLink($runtimePath, (Join-Path $fixture 'PaRuX.Server.deps.json'))
        $blocked = $false
        try { . $admission } catch { $blocked = $_.Exception.Message -like 'DPI capture BLOCKED:*' }
        if (!$blocked) { throw 'A linked companion reached the next capture stage.' }
        $checks++
    }
} finally { [IO.Directory]::Delete($fixture, $true) }

Write-Host "$checks synthetic capture-runner checks passed; native FlaUI and DPI NOT RUN."
