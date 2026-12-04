$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tools = Split-Path -Parent $PSScriptRoot
$target = Join-Path $tools 'competitor-bench/Run-Engine.ps1'
$matrix = Join-Path $tools 'competitor-bench/Run-Matrix.ps1'
function Read-BenchAst([string]$Path) {
    $tokens = $null
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw "Benchmark script has syntax errors." }
    return $ast
}
foreach ($path in @($matrix, $target)) {
    $ast = Read-BenchAst $path
    if ($ast.Find({
        param($node)
        $node -is [Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -in @('Stop-Process','taskkill','Get-Process')
    }, $true)) {
        throw 'Engine benchmark may not scan or terminate processes by name or PID.'
    }
}
$engine = Read-BenchAst $target
foreach ($name in @('Get-EngineListenerState', 'Stop-OwnedBenchmarkEngine', 'New-BenchmarkCapture', 'Complete-BenchmarkCapture')) {
    $definition = $engine.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if (-not $definition) { throw "Missing production function: $name" }
    . ([scriptblock]::Create($definition.Extent.Text))
}

$rows = @()
function Get-NetTCPConnection {
    [CmdletBinding()] param($State)
    return $script:rows
}
function Assert-State([string]$Expected, $Process) {
    if ((Get-EngineListenerState -Port 18002 -Process $Process) -cne $Expected) {
        throw "Unexpected listener disposition; expected $Expected."
    }
}
# Two actual, inert, test-owned processes. No engines, listeners or hardware are launched.
$psi = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME (Get-Process -Id $PID).MainModule.ModuleName),
    '-NoProfile -NonInteractive -Command "Start-Sleep -Seconds 30"')
$psi.UseShellExecute = $false
$own = [Diagnostics.Process]::Start($psi)
$other = [Diagnostics.Process]::Start($psi)
try {
    Assert-State 'Free' $null
    $rows = @([pscustomobject]@{LocalPort=18002; LocalAddress='127.0.0.1'; OwningProcess=$other.Id})
    Assert-State 'Foreign' $own
    Assert-State 'Foreign' $null
    $rows = @([pscustomobject]@{LocalPort=18002; LocalAddress='0.0.0.0'; OwningProcess=$own.Id})
    Assert-State 'Foreign' $own
    $rows = @([pscustomobject]@{LocalPort=18002; LocalAddress='127.0.0.1'; OwningProcess=$own.Id})
    Assert-State 'Owned' $own
    $rows += [pscustomobject]@{LocalPort=18002; LocalAddress='::1'; OwningProcess=$other.Id}
    Assert-State 'Foreign' $own
    Stop-OwnedBenchmarkEngine $own
    if ($other.HasExited) { throw 'Cleanup acted on the non-target process.' }
} finally {
    $own.Dispose()
    if (-not $other.HasExited) { $other.Kill(); [void]$other.WaitForExit(10000) }
    $other.Dispose()
}
$temp = Join-Path ([IO.Path]::GetTempPath()) ('parux-bench-capture-test-' + [Guid]::NewGuid().ToString('N'))
try {
    $capture = New-BenchmarkCapture $temp 'ordinary-run'
    [IO.File]::WriteAllText((Join-Path $capture.Staged 'timings.json'), '{}')
    if (Test-Path -LiteralPath $capture.Complete) { throw 'A partial capture appeared complete.' }
    Complete-BenchmarkCapture $capture
    if (-not (Test-Path -LiteralPath (Join-Path $capture.Complete 'timings.json'))) {
        throw 'A successful capture was not published under its exact label.'
    }
    $duplicate = $false
    try { $null = New-BenchmarkCapture $temp 'ordinary-run' }
    catch { $duplicate = $true }
    if (-not $duplicate) { throw 'An existing completed capture was admitted again.' }
    $pending = New-BenchmarkCapture $temp 'second-run'
    [void][IO.Directory]::CreateDirectory($pending.Complete)
    [IO.File]::WriteAllText((Join-Path $pending.Complete 'keep.txt'), 'prior result')
    $conflict = $false
    try { Complete-BenchmarkCapture $pending }
    catch { $conflict = $true }
    if (-not $conflict -or -not (Test-Path -LiteralPath $pending.Staged) -or
        [IO.File]::ReadAllText((Join-Path $pending.Complete 'keep.txt')) -cne 'prior result') {
        throw 'Publishing the staged capture overwrote a concurrently created result.'
    }
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -Recurse }
}
'Competitor engine benchmark ownership checks passed (inert local processes and listener-table fixture only).'
