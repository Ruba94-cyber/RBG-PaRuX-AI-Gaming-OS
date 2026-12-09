# Tests the architecture classification only, not a native Windows result.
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
    $commands = @($ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -ceq 'Assert-PaRuXNativeWindowsAmd64'
    }, $true))
    $boundary = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
            $node.Left.Extent.Text -ceq $runner.Before
    }, $true)
    if ($commands.Count -ne 1 -or -not $boundary -or $commands[0].Extent.StartOffset -ge $boundary.Extent.StartOffset) {
        throw 'A native runner does not check the shared architecture guard before its native work.'
    }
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
