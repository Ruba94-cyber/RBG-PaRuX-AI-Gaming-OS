[CmdletBinding()]
param([switch]$AllowAudibleFixture)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Complete-WithoutDevice([string]$Status, [string]$Reason, [int]$Code) {
    $checks = @('normal-drain', 'stop-during-stall', 'fresh-turn-drain') | ForEach-Object {
        [ordered]@{ name = $_; status = 'NOT RUN' }
    }
    [ordered]@{
        schemaVersion = 1; scope = 'WinRT PCM fixture lifecycle only'; status = $Status; reason = $Reason
        measuredAudibleLatency = $false; checks = @($checks)
    } | ConvertTo-Json -Depth 4
    exit $Code
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    Complete-WithoutDevice 'BLOCKED' 'requires Windows' 2
}
if (-not $AllowAudibleFixture) { Complete-WithoutDevice 'BLOCKED' 'explicit audible fixture consent required' 2 }

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$git = Get-Command git -ErrorAction SilentlyContinue
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $git -or -not $dotnet) { Complete-WithoutDevice 'BLOCKED' 'requires Git and the repository .NET SDK' 2 }

function Get-ExactCleanSource {
    $revision = & $git.Source -C $root rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0 -or $revision -cnotmatch '^[a-f0-9]{40}([a-f0-9]{24})?$') { return $null }
    $changes = @(& $git.Source -C $root status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0 -or $changes.Count -ne 0) { return $null }
    return $revision
}

$expected = Get-ExactCleanSource
if (-not $expected) { Complete-WithoutDevice 'BLOCKED' 'requires a clean exact source checkout' 2 }
$project = Join-Path $PSScriptRoot 'PaRuX.WinRtSpeechAcceptance.csproj'
Push-Location $root
try {
    & $dotnet.Source build $project -c Release --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { Complete-WithoutDevice 'FAIL' 'speaker fixture build failed' 1 }
    if ((Get-ExactCleanSource) -cne $expected) { Complete-WithoutDevice 'BLOCKED' 'source checkout changed during build' 2 }
    $assembly = Join-Path $PSScriptRoot 'bin/Release/net10.0-windows10.0.19041.0/PaRuX.WinRtSpeechAcceptance.dll'
    & $dotnet.Source $assembly --allow-audible-fixture --expected-source $expected
    exit $LASTEXITCODE
}
finally { Pop-Location }
