$ErrorActionPreference = 'Stop'
$runner = Join-Path $PSScriptRoot 'start-clean.ps1'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($runner, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "start-clean does not parse: $errors" }
foreach ($name in @('New-CleanStartEvidence', 'Assert-CleanLocalPath', 'Assert-CorporatePackageLayout', 'Assert-CleanStartInputs', 'Read-CleanBootstrap', 'Wait-CleanBootstrap')) {
    $def = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if (-not $def) { throw "Missing helper: $name" }
    . ([scriptblock]::Create($def.Extent.Text))
}
$count = 0
function Check($Actual, $Expected) {
    if ($Actual -cne $Expected) { throw "Expected $Expected; got $Actual." }
    $script:count++
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('parux-start-clean-fixture-' + [Guid]::NewGuid().ToString('N'))
$profile = Join-Path $root 'profile'
$bootstrap = Join-Path $root 'bootstrap.json'
$attempt = [DateTimeOffset]::Parse('2026-01-02T03:04:05.100Z')
$now = { $attempt.AddSeconds(3) }
$script:clock = 0
try {
    $null = [IO.Directory]::CreateDirectory($root)
    $package = Join-Path $root 'inert-package'
    $payload = Join-Path $package 'app'
    $null = [IO.Directory]::CreateDirectory($payload)
    $inertLauncher = Join-Path $package 'PaRuX.exe'
    [IO.File]::WriteAllText($inertLauncher, 'inert fixture, do not run')
    [IO.File]::WriteAllText((Join-Path $payload 'PaRuX.exe'), 'inert fixture, do not run')
    $layoutFailure = $null
    try { $null = Assert-CorporatePackageLayout $package } catch { $layoutFailure = $_.Exception.Message }
    Check $layoutFailure 'corporate-layout-unavailable'
    [IO.File]::WriteAllText((Join-Path $payload 'parux.corporate'), 'fixture marker')
    Check (Assert-CorporatePackageLayout $package) $inertLauncher
    Assert-CleanStartInputs $profile $bootstrap
    Check ([IO.Directory]::Exists($profile)) $false
    $null = [IO.Directory]::CreateDirectory($profile)
    [IO.File]::WriteAllText((Join-Path $profile 'keep.txt'), 'untouched')
    $failure = $null
    try { Assert-CleanStartInputs $profile $bootstrap } catch { $failure = $_.Exception.Message }
    Check $failure 'profile-not-empty'
    Check ([IO.File]::ReadAllText((Join-Path $profile 'keep.txt'))) 'untouched'

    Check (Read-CleanBootstrap $bootstrap $attempt $now) 'missing'
    $fresh = [ordered]@{
        endpoint = 'http://127.0.0.1:51123'
        processId = 1234
        startedUtc = $attempt.AddMilliseconds(10).ToString('o')
        token = 'never-copy-this-fixture-value-to-evidence'
    }
    function Write-Fixture($metadata) { [IO.File]::WriteAllText($bootstrap, ($metadata | ConvertTo-Json)) }
    Write-Fixture $fresh
    $failure = $null
    try { Assert-CleanStartInputs $profile $bootstrap } catch { $failure = $_.Exception.Message }
    Check $failure 'preexisting-bootstrap'
    Check (Read-CleanBootstrap $bootstrap $attempt $now) 'fresh-bootstrap'
    $fresh.startedUtc = $attempt.AddSeconds(-1).ToString('o')
    Write-Fixture $fresh
    Check (Read-CleanBootstrap $bootstrap $attempt $now) 'stale-bootstrap'
    $fresh.startedUtc = $attempt.AddSeconds(4).ToString('o')
    Write-Fixture $fresh
    Check (Read-CleanBootstrap $bootstrap $attempt $now) 'stale-bootstrap'
    $fresh.startedUtc = $attempt.AddMilliseconds(10).ToString('o')
    $fresh.processId = '1234'
    Write-Fixture $fresh
    Check (Read-CleanBootstrap $bootstrap $attempt $now) 'invalid-bootstrap'
    $fresh.processId = 1234
    $fresh.endpoint = 'http://192.0.2.1:51123'
    Write-Fixture $fresh # Metadata only; no connection is made.
    Check (Read-CleanBootstrap $bootstrap $attempt $now) 'invalid-bootstrap'
    [IO.File]::WriteAllText($bootstrap, 'not JSON')
    Check (Read-CleanBootstrap $bootstrap $attempt $now) 'invalid-bootstrap'
    [IO.File]::WriteAllText($bootstrap, (' ' * 16385))
    Check (Read-CleanBootstrap $bootstrap $attempt $now) 'invalid-bootstrap'

    Check (Wait-CleanBootstrap 1 { 0 } { $true } { throw 'must not read after launcher exit' } {}).Reason 'launcher-exited'
    Check (Wait-CleanBootstrap 1 { 0 } { $false } { 'fresh-bootstrap' } {}).Reason 'fresh-bootstrap'
    Check (Wait-CleanBootstrap 1 { 0 } { $false } { 'invalid-bootstrap' } {}).Reason 'invalid-bootstrap'
    Check (Wait-CleanBootstrap 2 { $script:clock } { $false } { 'missing' } { $script:clock++ }).Reason 'bootstrap-timeout'
    $script:exitChecks = 0
    Check (Wait-CleanBootstrap 1 { 0 } { $script:exitChecks++; $script:exitChecks -gt 1 } { 'fresh-bootstrap' } {}).Reason 'launcher-exited'
    $script:elapsed = 0.9
    $lateRead = Wait-CleanBootstrap 1 { $script:elapsed } { $false } { $script:elapsed = 1.2; 'fresh-bootstrap' } {}
    Check $lateRead.Reason 'bootstrap-timeout'
    Check $lateRead.ElapsedSeconds 1.2

    $script:elapsed = 0.9
    $exactDeadline = Wait-CleanBootstrap 1 { $script:elapsed } { $false } { $script:elapsed = 1; 'fresh-bootstrap' } {}
    Check $exactDeadline.Reason 'bootstrap-timeout'
    Check $exactDeadline.ElapsedSeconds 1

    $script:elapsed = 0.8
    $script:exitChecks = 0
    $lateExitCheck = Wait-CleanBootstrap 1 { $script:elapsed } {
        $script:exitChecks++
        if ($script:exitChecks -eq 2) { $script:elapsed = 1.3 }
        $false
    } { 'fresh-bootstrap' } {}
    Check $lateExitCheck.Reason 'bootstrap-timeout'
    Check $lateExitCheck.ElapsedSeconds 1.3

    $script:elapsed = 0.8
    $script:reads = 0
    $pastBeforeRead = Wait-CleanBootstrap 1 { $script:elapsed } { $script:elapsed = 1.1; $false } {
        $script:reads++; 'fresh-bootstrap'
    } {}
    Check $pastBeforeRead.Reason 'bootstrap-timeout'
    Check $script:reads 0

    $script:elapsed = 0.8
    $script:pauses = 0
    $lateMissing = Wait-CleanBootstrap 1 { $script:elapsed } { $false } { $script:elapsed = 1.1; 'missing' } {
        $script:pauses++
    }
    Check $lateMissing.Reason 'bootstrap-timeout'
    Check $script:pauses 0

    $script:elapsed = 0.8
    $valid = Wait-CleanBootstrap 1 { $script:elapsed } { $false } { $script:elapsed = 0.95; 'fresh-bootstrap' } {}
    $script:elapsed = 1.4
    Check $valid.Reason 'fresh-bootstrap'
    Check $valid.ElapsedSeconds 0.95
    Check (New-CleanStartEvidence 'PASS' $valid.Reason $valid.ElapsedSeconds).elapsedSeconds 0.95

    $report = New-CleanStartEvidence 'PASS' 'fresh-bootstrap' 1.25
    Check $report.status 'PASS'
    Check $report.cleanWindowsHost 'NOT VERIFIED'
    Check $report.coreHealth 'NOT VERIFIED'
    Check $report.packageIdentity 'NOT VERIFIED'
    Check (($report | ConvertTo-Json) -match 'never-copy|server\\bootstrap|1234') $false
    $code = $ast.Extent.Text
    Check ($code.IndexOf('Assert-CleanStartInputs $ProfileDir $boot') -lt
        $code.IndexOf('$process = [Diagnostics.Process]::Start($psi)')) $true
    Check ($code.IndexOf("New-CleanStartEvidence 'NOT RUN' 'requires-windows'") -lt
        $code.IndexOf('Assert-CleanStartInputs $ProfileDir $boot')) $true
    Check ($code.Contains('New-CleanStartEvidence ''PASS'' $reason $observation.ElapsedSeconds')) $true
} finally {
    # Never touches the supplied sample paths or any real profiles.
    if ([IO.Directory]::Exists($root)) { [IO.Directory]::Delete($root, $true) }
}
Write-Host "Corporate scrubbed startup evidence: $count portable assertions PASS. Native startup NOT RUN."
