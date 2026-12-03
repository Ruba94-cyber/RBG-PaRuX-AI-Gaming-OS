# Tests the architecture classification only, not a native Windows result.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$runner = Join-Path $PSScriptRoot 'verify-main-local.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($runner, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw "Runner parse errors: $errors" }
$helpers = @($ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -ceq 'Test-PaRuXNativeAmd64'
}, $false))
if ($helpers.Count -ne 1) { throw 'Expected exactly one pure architecture predicate.' }
. ([scriptblock]::Create($helpers[0].Extent.Text))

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
    $oldArchitecture = $env:PROCESSOR_ARCHITECTURE
    $oldWowArchitecture = $env:PROCESSOR_ARCHITEW6432
    $refused = $false
    try {
        $env:PROCESSOR_ARCHITECTURE = 'AMD64'
        $env:PROCESSOR_ARCHITEW6432 = 'AMD64'
        try { & $runner -ResultsDirectory $output }
        catch {
            if ($_.Exception.Message -notlike '*requires Windows x64*') { throw }
            $refused = $true
        }
        if (-not $refused -or (Test-Path -LiteralPath $output)) {
            throw 'Non-Windows execution did not refuse before evidence writes.'
        }
    } finally {
        $env:PROCESSOR_ARCHITECTURE = $oldArchitecture
        $env:PROCESSOR_ARCHITEW6432 = $oldWowArchitecture
    }
    Write-Host 'Non-Windows runner refused before evidence writes, even with misleading architecture environment.'
}
Write-Host 'Architecture predicate verified; Windows architecture probe and native acceptance NOT RUN.'
