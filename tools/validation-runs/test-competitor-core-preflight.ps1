$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$target = Join-Path (Split-Path -Parent $PSScriptRoot) 'competitor-bench/Run-ParuxCore.ps1'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($target, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Core preflight script has syntax errors.' }

if ($ast.Find({
    param($node)
    ($node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -notin @(
        'Get-Item', 'Test-Path', 'Join-Path', 'ForEach-Object', 'Get-ChildItem', 'Select-Object',
        'Get-OrdinaryBenchmarkDirectory', 'Test-BenchmarkPathOverlaps', 'Assert-OrdinaryBenchmarkFile',
        'Assert-CoreBenchmarkLayout', 'ConvertTo-Json')) -or
    ($node -is [Management.Automation.Language.VariableExpressionAst] -and
        $node.VariablePath.UserPath -like 'env:*') -or
    ($node -is [Management.Automation.Language.InvokeMemberExpressionAst] -and $node.Member.Extent.Text -in @(
        'Start', 'Kill', 'WriteAllText', 'SetEnvironmentVariable', 'CreateDirectory', 'Delete'))
}, $true)) { throw 'Core preflight must not launch, control, configure, or write to outside processes or files.' }

$exit = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.ExitStatementAst] }, $true))
if ($exit.Count -ne 1 -or $exit[0].Pipeline.Extent.Text.Trim() -cne '2') {
    throw 'The disabled live runner must always exit with status 2.'
}

# Load only pure/read-only production check definitions, not the runner entrypoint.
foreach ($name in @('Get-OrdinaryBenchmarkDirectory', 'Assert-OrdinaryBenchmarkFile',
    'Test-BenchmarkPathOverlaps', 'Assert-CoreBenchmarkLayout')) {
    $def = $ast.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if (-not $def) { throw "Expected production preflight helper missing: $name" }
    . ([scriptblock]::Create($def.Extent.Text))
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('parux-core-preflight-inert-' + [Guid]::NewGuid().ToString('N'))
$core = Join-Path $root 'core'
$data = Join-Path $root 'data'
$out = Join-Path $root 'output'
$corpus = Join-Path $root 'synthetic'
function Assert-Refused([scriptblock]$Run, [string]$Desc) {
    $failed = $false
    try { & $Run } catch { $failed = $true }
    if (-not $failed) { throw "Preflight accepted: $Desc" }
}
try {
    foreach ($dir in @($core, $data, $out, $corpus)) {
        [void][IO.Directory]::CreateDirectory($dir)
    }
    # Ordinary inert metadata fixtures; the fake executable is never started.
    [IO.File]::WriteAllText((Join-Path $core 'PaRuX.Server.exe'), 'Not an executable.')
    [IO.File]::WriteAllText((Join-Path $corpus 'questions.json'), '[]')
    Assert-CoreBenchmarkLayout $core $data $out $corpus $true
    Assert-Refused { Assert-CoreBenchmarkLayout $core $data $out $corpus $false } 'layout without explicit disposable attestation'
    Assert-Refused { Assert-CoreBenchmarkLayout $core $data $data $corpus $true } 'coincident roles'
    $nested = Join-Path $data 'results'
    [void][IO.Directory]::CreateDirectory($nested)
    Assert-Refused { Assert-CoreBenchmarkLayout $core $data $nested $corpus $true } 'nested output'
    if (Test-BenchmarkPathOverlaps $data (Join-Path $root 'database')) { throw 'Unrelated directory prefixes overlapped.' }

    $server = Join-Path $data 'server'
    [void][IO.Directory]::CreateDirectory($server)
    [IO.File]::WriteAllText((Join-Path $server 'bootstrap.json'), 'inert fixture, unchanged')
    Assert-Refused { Assert-CoreBenchmarkLayout $core $data $out $corpus $true } 'prior Core server state'
    if ([IO.File]::ReadAllText((Join-Path $server 'bootstrap.json')) -cne 'inert fixture, unchanged') {
        throw 'The layout check changed prior server state.'
    }
    Remove-Item -LiteralPath $server -Force -Recurse

    $marker = Join-Path $root 'parux.corporate'
    [IO.File]::WriteAllText($marker, 'inert marker')
    Assert-Refused { Assert-CoreBenchmarkLayout $core $data $out $corpus $true } 'portable root override'
    Remove-Item -LiteralPath $marker -Force

    $priorResult = Join-Path $out 'existing-result.txt'
    [IO.File]::WriteAllText($priorResult, 'prior result')
    Assert-Refused { Assert-CoreBenchmarkLayout $core $data $out $corpus $true } 'nonempty evidence directory'
    if ([IO.File]::ReadAllText($priorResult) -cne 'prior result') { throw 'Prior result was changed.' }
    Remove-Item -LiteralPath $priorResult -Force

    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        $link = Join-Path $root 'linked'
        [void](New-Item -ItemType SymbolicLink -Path $link -Target $root)
        Assert-Refused { Assert-CoreBenchmarkLayout $core (Join-Path $link 'data') $out $corpus $true } 'linked ancestor'
        Remove-Item -LiteralPath $link -Force
    }
    Assert-CoreBenchmarkLayout $core $data $out $corpus $true
    if (Get-ChildItem -LiteralPath $out -Force) { throw 'The preflight created evidence.' }
} finally {
    Remove-Item -LiteralPath $root -Force -Recurse
}
'Core competitor preflight checks passed (AST and inert local filesystem layout only).'
