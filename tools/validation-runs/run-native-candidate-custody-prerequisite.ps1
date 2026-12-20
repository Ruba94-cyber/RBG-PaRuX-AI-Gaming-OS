#Requires -Version 7.0
# Explicit owner-run prerequisite, not Candidate "Use in Chat" acceptance.
# Uses only prebuilt Release/x64 test and Core assemblies, temporary synthetic files
# and an isolated routing sidecar. No client, Core, inference, download or real profile.
# pwsh -NoProfile -File tools/validation-runs/run-native-candidate-custody-prerequisite.ps1 -Run -ExactSourceCommit <full-sha>
[CmdletBinding()]
param(
    [switch]$Run,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$ExactSourceCommit
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$Run) { throw 'No tests started. Explicit -Run is required for the Windows synthetic custody prerequisite.' }
. (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
Assert-PaRuXNativeWindowsAmd64
. (Join-Path $PSScriptRoot 'throttled-test-scope.ps1')
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $repo 'scripts/pre-signing-receipt.ps1')
$gate = Enter-PaRuXThrottledRun -Name 'Global\PaRuX.ServerThrottled.Validation.v1'
$leases = [Collections.Generic.List[IO.FileStream]]::new()

function Get-OrdinaryCandidateFixtureDirectory([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if ($full -cnotmatch '^[A-Za-z]:[\\/]' -or $full.Substring(2).Contains(':') -or $full -match '[\x00-\x1f]') {
        throw 'Candidate custody preflight requires an ordinary absolute local directory.'
    }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -cne 'NTFS') {
        throw 'Candidate custody preflight requires a fixed local NTFS volume.'
    }
    $unsupported = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor [IO.FileAttributes]::Device -bor 0x00440000
    $chain = [Collections.Generic.Stack[string]]::new()
    for ($dir = [IO.DirectoryInfo]::new($full); $null -ne $dir; $dir = $dir.Parent) { $chain.Push($dir.FullName) }
    while ($chain.Count -ne 0) {
        $at = $chain.Pop()
        $item = Get-Item -LiteralPath $at -Force
        if ($item -isnot [IO.DirectoryInfo] -or ($item.Attributes -band $unsupported)) {
            throw 'Candidate custody preflight refuses unavailable or redirected directories.'
        }
        foreach ($marker in @('parux.portable', 'parux.corporate')) {
            if (Test-Path -LiteralPath (Join-Path $at $marker)) {
                throw 'Candidate custody preflight refuses portable or Corporate package directories.'
            }
        }
    }
    return $full
}

function Hold-ReviewedAssembly([string]$Path) {
    $pick = Get-PaRuXResidentCandidateFile -ArtifactPath $Path -Extension '.dll'
    $stream = [IO.File]::Open($pick.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $leases.Add($stream)
    if ($stream.Length -lt 1 -or $stream.Length -gt 256MB) { throw 'Unexpected prebuilt test or Core assembly size.' }
    return $stream
}

try {
    $null = Get-OrdinaryCandidateFixtureDirectory $repo
    Assert-PaRuXCandidateSource -RepoRoot $repo -ExpectedCommit $ExactSourceCommit
    $bin = Get-OrdinaryCandidateFixtureDirectory (Join-Path $repo 'tests/PaRuX.Server.Tests/bin/x64/Release/net10.0')
    $test = Hold-ReviewedAssembly (Join-Path $bin 'PaRuX.Server.Tests.dll')
    $core = Hold-ReviewedAssembly (Join-Path $bin 'PaRuX.Server.dll')
    $testSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($test)).ToLowerInvariant()
    $coreSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($core)).ToLowerInvariant()

    $temp = Get-OrdinaryCandidateFixtureDirectory ([IO.Path]::GetTempPath())
    $folder = Join-Path $temp ("parux-candidate-custody-prerequisite-" + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $folder
    $null = Get-OrdinaryCandidateFixtureDirectory $folder
    $data = Join-Path $folder 'isolated-data'
    $fixtures = Join-Path $folder 'isolated-temp'
    $null = New-Item -ItemType Directory -Path $data,$fixtures
    $trx = 'candidate-custody-prerequisite.trx'
    Write-Host "Private prerequisite evidence: $folder"

    $prefix = 'PaRuX.Server.Tests.NativeCandidateCustodyPrerequisiteTests.'
    $methods = @( @(
        'Held_candidate_keeps_the_same_native_object_and_refuses_write_or_rename',
        'Same_metadata_with_different_bytes_does_not_confirm_the_candidate',
        'A_conflicting_writer_prevents_capture_without_replacing_the_file',
        'Held_bytes_do_not_renew_a_retired_or_cancelled_owner_intent'
    ) | ForEach-Object { $prefix + $_ })
    $filter = ($methods | ForEach-Object { 'FullyQualifiedName=' + $_ }) -join '|'
    $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $arguments = @('vstest', $test.Name, "/TestAdapterPath:$bin", '/Platform:x64',
        "/TestCaseFilter:$filter", "/Logger:trx;LogFileName=$trx", "/ResultsDirectory:$folder")
    $target = [EnvironmentVariableTarget]::Process
    $set = @{
        PARUX_NATIVE_CANDIDATE_CUSTODY_PREREQUISITE = '1'
        PARUX_DATA_ROOT = $data
        TEMP = $fixtures
        TMP = $fixtures
        DOTNET_PROCESSOR_COUNT = '1'
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        VSTEST_DISABLE_TELEMETRY = '1'
    }
    $saved = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($name in [Environment]::GetEnvironmentVariables($target).Keys) {
        if ($name.StartsWith('PARUX_', [StringComparison]::OrdinalIgnoreCase) -or $set.ContainsKey($name)) {
            $saved[$name] = [Environment]::GetEnvironmentVariable($name, $target)
        }
    }
    try {
        foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $null, $target) }
        foreach ($name in $set.Keys) { [Environment]::SetEnvironmentVariable($name, $set[$name], $target) }
        & $dotnet @arguments *> (Join-Path $folder 'private-run.log')
        if ($LASTEXITCODE -ne 0) { throw 'The Windows prerequisite did not pass. Keep the private run log and any TRX local.' }
    } finally {
        foreach ($name in $set.Keys) { [Environment]::SetEnvironmentVariable($name, $null, $target) }
        foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name], $target) }
    }

    Assert-PaRuXCandidateSource -RepoRoot $repo -ExpectedCommit $ExactSourceCommit
    $null = Get-OrdinaryCandidateFixtureDirectory $bin
    $test.Position = 0
    $core.Position = 0
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($test)).ToLowerInvariant() -cne $testSha -or
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($core)).ToLowerInvariant() -cne $coreSha) {
        throw 'The held test or Core assembly changed during the prerequisite.'
    }

    $observed = Read-PaRuXTrxEvidence -Path (Join-Path $folder $trx) -RequiredMethods $methods
    if ($observed.status -cne 'PASS' -or $observed.passed -ne $methods.Count -or
        $observed.executed -ne $methods.Count -or $observed.total -ne $methods.Count) {
        throw 'The prerequisite needs exactly the four named passing Windows results.'
    }
    [ordered]@{
        schemaVersion = 1
        status = 'SYNTHETIC_WINDOWS_CUSTODY_PREREQUISITES_PASSED'
        sourceCommitObservedBeforeAndAfter = $ExactSourceCommit
        prebuiltAssemblySourceIndependentlyAttested = $false
        prebuiltTestAssemblySha256 = $testSha
        prebuiltCoreAssemblySha256 = $coreSha
        passed = $observed.passed
        candidateUseInChat = 'NOT RUN'
        inferenceAndChildOpenIdentity = 'NOT RUN'
    } | ConvertTo-Json -Depth 3
} finally {
    foreach ($lease in $leases) { $lease.Dispose() }
    Exit-PaRuXThrottledRun -Lease ([ref]$gate)
}
