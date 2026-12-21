# Metadata-only fixture, plus exact script admission with inert native/lease hooks.
# No parser, benchmark, SDK, model, UI, download, or external server is started.
#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$sourceRepo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $sourceRepo 'scripts/pre-signing-receipt.ps1')
. (Join-Path $PSScriptRoot 'semantic-index-benchmark-proof.ps1')
. (Join-Path $PSScriptRoot 'semantic-index-parser-prerequisites.ps1')
$base = Join-Path ([IO.Path]::GetTempPath()) ('parux-parser-preflight-' + [Guid]::NewGuid().ToString('N'))
$git = (Get-Command git -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$names = @('PARUX_TYPESCRIPT_TEST_NODE', 'PARUX_TYPESCRIPT_TEST_WORKER', 'PARUX_PYTHON_AST_TEST_EXE', 'PARUX_PYTHON_AST_TEST_WORKER')
$previous = @{}
foreach ($name in $names) { $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
$script:passed = 0

function Refused([scriptblock]$Action, [string]$Expected) {
    try { & $Action *> $null; throw 'Expected an inert parser prerequisite refusal.' }
    catch {
        if (!$_.Exception.Message.Contains($Expected, [StringComparison]::Ordinal)) { throw }
    }
    $script:passed++
}

function Checked([bool]$condition, [string]$reason) {
    if (!$condition) { throw $reason }
    $script:passed++
}

function FixtureGit([string]$Root, [string[]]$Arguments) {
    $out = @(& $git -C $Root -c core.hooksPath=fixture-disabled-hooks @Arguments 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic Git fixture command did not succeed.' }
    return $out
}

try {
    $specTs = Get-PaRuXSemanticBenchmarkSpec -Cohort TypeScript
    $specMixed = Get-PaRuXSemanticBenchmarkSpec -Cohort MixedAst
    $specJs = Get-PaRuXSemanticBenchmarkSpec -Cohort JavaScript
    $tsRoot = Join-Path $base 'typescript'
    $pyRoot = Join-Path $base 'python'
    $compilerDir = Join-Path $tsRoot 'node_modules/typescript/lib'
    $null = [IO.Directory]::CreateDirectory($compilerDir)
    $null = [IO.Directory]::CreateDirectory($pyRoot)
    $files = @((Join-Path $tsRoot 'node.exe'), (Join-Path $tsRoot 'worker.mjs'), (Join-Path $pyRoot 'python.exe'), (Join-Path $pyRoot 'worker.py'))
    $compiler = Join-Path $compilerDir 'typescript.js'
    foreach ($file in $files) { [IO.File]::WriteAllText($file, 'inert parser fixture bytes') }
    [IO.File]::WriteAllText($compiler, 'inert compiler fixture bytes')
    for ($i = 0; $i -lt $names.Count; $i++) { [Environment]::SetEnvironmentVariable($names[$i], $files[$i], 'Process') }

    $reviewed = @(Get-PaRuXSemanticParserPrerequisites $specMixed)
    Checked ($reviewed.Count -eq 5) 'Mixed position must enumerate the two reviewed parsers and one exact compiler companion.'
    Checked (@(Get-PaRuXSemanticParserPrerequisites $specTs).Count -eq 3) 'TypeScript position must not collect Python files.'
    Checked (@(Get-PaRuXSemanticParserPrerequisites $specJs).Count -eq 0) 'JavaScript must not collect parser fixture paths.'
    Checked ($reviewed[2].Path -ceq $compiler) 'The exact compiler relative to the selected worker was not observed.'
    Assert-PaRuXSemanticParserPrerequisitesUnchanged $specMixed $reviewed
    $passed++

    [Environment]::SetEnvironmentVariable($names[3], $null, 'Process')
    Refused { Get-PaRuXSemanticParserPrerequisites $specMixed } $names[3]
    Checked (@(Get-PaRuXSemanticParserPrerequisites $specTs).Count -eq 3) 'TypeScript unexpectedly required Python.'
    [Environment]::SetEnvironmentVariable($names[3], $files[3], 'Process')
    [Environment]::SetEnvironmentVariable($names[0], 'relative-node.exe', 'Process')
    Refused { Get-PaRuXSemanticParserPrerequisites $specMixed } $names[0]
    [Environment]::SetEnvironmentVariable($names[0], '\\fixture\not-opened\node.exe', 'Process')
    Refused { Get-PaRuXSemanticParserPrerequisites $specMixed } $names[0]
    if ($IsWindows) {
        [Environment]::SetEnvironmentVariable($names[0], "$($files[0]):not-opened", 'Process')
        Refused { Get-PaRuXSemanticParserPrerequisites $specMixed } $names[0]
    }
    [Environment]::SetEnvironmentVariable($names[0], $files[0], 'Process')
    [IO.File]::Delete($compiler)
    Refused { Get-PaRuXSemanticParserPrerequisites $specTs } 'companion typescript.js'
    [IO.File]::WriteAllText($compiler, '')
    Refused { Get-PaRuXSemanticParserPrerequisites $specTs } 'companion typescript.js'
    [IO.File]::WriteAllText($compiler, 'a different synthetic companion')
    Refused { Assert-PaRuXSemanticParserPrerequisitesUnchanged $specMixed $reviewed } 'selections changed'

    $linkedDir = Join-Path $base 'linked-parser'
    $kind = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    $null = New-Item -ItemType $kind -Path $linkedDir -Target $tsRoot
    [Environment]::SetEnvironmentVariable($names[1], (Join-Path $linkedDir 'worker.mjs'), 'Process')
    Refused { Get-PaRuXSemanticParserPrerequisites $specTs } $names[1]
    [Environment]::SetEnvironmentVariable($names[1], $files[1], 'Process')
    $other = Join-Path $tsRoot 'other.exe'
    [IO.File]::Copy($files[0], $other)
    $reviewedTs = @(Get-PaRuXSemanticParserPrerequisites $specTs)
    [Environment]::SetEnvironmentVariable($names[0], $other, 'Process')
    Refused { Assert-PaRuXSemanticParserPrerequisitesUnchanged $specTs $reviewedTs } 'selections changed'
    [Environment]::SetEnvironmentVariable($names[0], $files[0], 'Process')
    Remove-Item -LiteralPath $linkedDir -Force

    $repo = Join-Path $base 'repo'
    $validation = Join-Path $repo 'tools/validation-runs'
    $scripts = Join-Path $repo 'scripts'
    $null = [IO.Directory]::CreateDirectory($validation)
    $null = [IO.Directory]::CreateDirectory($scripts)
    foreach ($helper in @('run-server-tests-throttled.ps1', 'throttled-test-scope.ps1', 'throttled-batch-proof.ps1',
            'read-trx-evidence.ps1', 'semantic-index-benchmark-proof.ps1', 'semantic-index-parser-prerequisites.ps1',
            'corporate-named-synthetic-proof.ps1', 'dedicated-gpu-memory-proof.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $helper) -Destination $validation
    }
    Copy-Item -LiteralPath (Join-Path $sourceRepo 'scripts/pre-signing-receipt.ps1') -Destination $scripts
    'function Assert-PaRuXNativeWindowsAmd64 {}' | Set-Content -LiteralPath (Join-Path $validation 'require-native-windows-amd64.ps1')
    @'
function Enter-PaRuXThrottledRun {
    param([string]$Name)
    $leaseSwap = Join-Path (Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))) 'change-at-lease'
    if (Test-Path -LiteralPath $leaseSwap) {
        $worker = [Environment]::GetEnvironmentVariable('PARUX_TYPESCRIPT_TEST_WORKER', 'Process')
        [IO.File]::AppendAllText($worker, 'fixture change at lease')
        $lease = [pscustomobject]@{ Inert = $true }
        Add-Member -InputObject $lease -MemberType ScriptMethod -Name ReleaseMutex -Value {}
        Add-Member -InputObject $lease -MemberType ScriptMethod -Name Dispose -Value {}
        return $lease
    }
    throw 'Fixture stopped at the lease.'
}
function Exit-PaRuXThrottledRun { param([ref]$Lease) }
function New-Item { throw 'Fixture reached a disallowed evidence write.' }
function dotnet { throw 'Fixture reached SDK dispatch.' }
'@ | Add-Content -LiteralPath (Join-Path $validation 'throttled-test-scope.ps1')
    $null = FixtureGit $repo @('init', '-q')
    $null = FixtureGit $repo @('add', '--all')
    $null = FixtureGit $repo @('-c', 'user.name=local fixture', '-c', ('user.email=fixture' + [char]64 + 'example.invalid'),
        '-c', 'commit.gpgsign=false', 'commit', '-qm', 'synthetic input')
    $runner = Join-Path $validation 'run-server-tests-throttled.ps1'
    $marker = Join-Path $base 'change-at-lease'
    [Environment]::SetEnvironmentVariable($names[1], $null, 'Process')
    Refused { & $runner -Configuration Release -SemanticIndex50k TypeScript } $names[1]
    [Environment]::SetEnvironmentVariable($names[1], $files[1], 'Process')
    $selected = (& $runner -Configuration Release -SemanticIndex50k MixedAst -SemanticIndexPreflightOnly | Out-String)
    $preflight = $selected | ConvertFrom-Json
    Checked ($preflight.status -ceq 'LOCAL_PARSER_FILES_OBSERVED' -and $preflight.requiredFilesObserved -eq 5 -and
        $preflight.benchmark -ceq 'NOT RUN' -and !$selected.Contains($base)) 'Preview failed or disclosed a fixture path.'
    $lowercase = (& $runner -Configuration Release -SemanticIndex50k typescript -SemanticIndexPreflightOnly | Out-String) | ConvertFrom-Json
    Checked ($lowercase.requiredFilesObserved -eq 3) 'Case-insensitive accepted lane spelling bypassed the same prerequisite.'
    Refused { & $runner -Configuration Debug -SemanticIndex50k MixedAst } 'requires Release'
    Refused { & $runner -Configuration Release -SemanticIndex50k JavaScript -SemanticIndexPreflightOnly } 'Select only'
    [Environment]::SetEnvironmentVariable($names[1], $null, 'Process')
    Refused { & $runner -Configuration Release -SemanticIndex50k JavaScript } 'Fixture stopped at the lease.'
    [Environment]::SetEnvironmentVariable($names[1], $files[1], 'Process')
    Refused { & $runner -Configuration Release -SemanticIndex50k TypeScript } 'Fixture stopped at the lease.'
    [IO.File]::WriteAllText($marker, 'synthetic selector')
    Refused { & $runner -Configuration Release -SemanticIndex50k TypeScript } 'reviewed parser fixture selections changed'
    Checked (!(Test-Path -LiteralPath (Join-Path $repo '.ai'))) 'The preflight touched benchmark reports or temporary publication.'

    $source = [IO.File]::ReadAllText($runner)
    $early = $source.IndexOf('$parserPrerequisites = @(Get-PaRuXSemanticParserPrerequisites $benchmark)', [StringComparison]::Ordinal)
    $lease = $source.IndexOf('$runGate = Enter-PaRuXThrottledRun', [StringComparison]::Ordinal)
    $lastCheck = $source.LastIndexOf('Assert-PaRuXSemanticParserPrerequisitesUnchanged $benchmark $parserPrerequisites', [StringComparison]::Ordinal)
    $dispatch = $source.IndexOf('dotnet test $project', [StringComparison]::Ordinal)
    Checked ($early -ge 0 -and $early -lt $lease -and $lastCheck -gt $lease -and $lastCheck -lt $dispatch) 'The wrapper moved the existing dispatch ahead of prerequisite custody checks.'
    Write-Host "$passed passed; no parser, SDK or benchmark was started."
} finally {
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') }
    if (Test-Path -LiteralPath $base) { Remove-Item -LiteralPath $base -Recurse -Force }
}
