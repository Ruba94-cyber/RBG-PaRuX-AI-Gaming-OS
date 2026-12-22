# Explicit owner-run capture for one already configured Windows DPI scale.
# Requires a clean checkout and its existing unpackaged Release x64 Desktop/Core/UI outputs.
# No builds, downloads, display changes, installer, games, or release decision.
# Example: pwsh -File tools/validation-runs/run-native-dpi-scale.ps1 -Run -Scale 125 -ExactSourceCommit <full-sha>
[CmdletBinding()]
param(
    [switch]$Run,
    [Parameter(Mandatory)][ValidateSet('100', '125', '150')][string]$Scale,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$ExactSourceCommit,
    [string]$ResultsRoot = [IO.Path]::GetTempPath()
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$Run) { throw 'No tests were started. Set the scale manually on an interactive Windows desktop, then explicitly invoke with -Run.' }

. (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
Assert-PaRuXNativeWindowsAmd64
. (Join-Path $PSScriptRoot 'require-ui-smoke-session.ps1')
Assert-PaRuXUiSmokeSession
. (Join-Path $PSScriptRoot 'throttled-test-scope.ps1')

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $repo 'scripts/pre-signing-receipt.ps1')
$gate = Enter-PaRuXThrottledRun -Name 'Global\PaRuX.ServerThrottled.Validation.v1'

function Get-PlainDpiRunDirectory([string]$Path, [switch]$AllowMissing) {
    if ($Path -cnotmatch '^[A-Za-z]:[\\/]' -or $Path.Substring(2).Contains(':') -or $Path -match '[\x00-\x1f]') {
        throw 'DPI capture requires an ordinary absolute local directory.'
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($full)).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'DPI capture requires a fixed local volume.'
    }
    $chain = [Collections.Generic.Stack[string]]::new()
    for ($dir = [IO.DirectoryInfo]::new($full); $null -ne $dir; $dir = $dir.Parent) { $chain.Push($dir.FullName) }
    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor [IO.FileAttributes]::Device -bor 0x00440000
    while ($chain.Count -gt 0) {
        $at = $chain.Pop()
        try { $item = Get-Item -LiteralPath $at -Force -ErrorAction Stop }
        catch [Management.Automation.ItemNotFoundException] {
            if ($AllowMissing) { return $full }
            throw 'DPI capture requires the selected directory to exist.'
        }
        if ($item -isnot [IO.DirectoryInfo] -or ($item.Attributes -band $unavailable)) {
            throw 'DPI capture refuses unavailable, redirected or non-directory paths.'
        }
    }
    return $full
}

function Get-DpiRunBinaryDigest([string]$Path, [string]$Extension, [long]$MaximumBytes = 256MB) {
    $null = Get-PlainDpiRunDirectory ([IO.Path]::GetDirectoryName($Path))
    $picked = Get-PaRuXResidentCandidateFile -ArtifactPath $Path -Extension $Extension
    $stream = [IO.File]::Open($picked.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $length = $stream.Length
        if ($length -lt 1 -or $length -gt $MaximumBytes) { throw 'Unexpected prebuilt DPI input size.' }
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
        if ($stream.Position -ne $length -or $stream.Length -ne $length) { throw 'Prebuilt DPI input changed during observation.' }
        return $digest
    } finally { $stream.Dispose() }
}

# The input is the already selected unpackaged Core apphost. Do not
# scan adjacent dependencies or try another build when its inputs are missing.
function Get-DpiCoreCompanionDigests([string]$Core) {
    $directory = [IO.Path]::GetDirectoryName($Core)
    try {
        return [ordered]@{
            assembly = Get-DpiRunBinaryDigest (Join-Path $directory 'PaRuX.Server.dll') '.dll'
            deps = Get-DpiRunBinaryDigest (Join-Path $directory 'PaRuX.Server.deps.json') '.json' 8MB
            runtimeConfig = Get-DpiRunBinaryDigest (Join-Path $directory 'PaRuX.Server.runtimeconfig.json') '.json' 64KB
        }
    } catch {
        throw 'DPI capture BLOCKED: the reviewed unpackaged Core requires its adjacent ordinary nonempty DLL, deps.json and runtimeconfig.json.'
    }
}

function Assert-DpiCoreCompanionsUnchanged([string]$Core, $Before) {
    $after = Get-DpiCoreCompanionDigests $Core
    if ($after.assembly -cne $Before.assembly -or $after.deps -cne $Before.deps -or
        $after.runtimeConfig -cne $Before.runtimeConfig) {
        throw 'DPI capture BLOCKED: Core companion files changed during the scale run; keep the TRX as diagnostic only.'
    }
}

# A Portable marker can outrank the harness data-root override. Refuse its
# entire lookup lane even if the neighboring PaRuXData is currently absent.
function Assert-DpiNotPortable([string]$Binary) {
    for ($dir = [IO.FileInfo]::new($Binary).Directory; $null -ne $dir; $dir = $dir.Parent) {
        foreach ($marker in @('parux.portable', 'parux.corporate')) {
            try { $null = Get-Item -LiteralPath (Join-Path $dir.FullName $marker) -Force -ErrorAction Stop }
            catch [Management.Automation.ItemNotFoundException] { continue }
            throw 'DPI capture refuses portable package paths; use the isolated unpackaged source build.'
        }
    }
}

function Invoke-IsolatedDpiTestHost([string]$Dotnet, [string]$App, [string]$Core, [string]$ExpectedScale, [string[]]$Arguments) {
    $target = [EnvironmentVariableTarget]::Process
    $saved = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    $set = @{
        PARUX_UI_APP_PATH = $App
        PARUX_SERVER_PATH = $Core
        PARUX_BIC06_EXPECTED_DPI_SCALE = $ExpectedScale
        DOTNET_PROCESSOR_COUNT = if ([Environment]::ProcessorCount -eq 1 -or $env:DOTNET_PROCESSOR_COUNT -ceq '1') { '1' } else { '2' }
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        VSTEST_DISABLE_TELEMETRY = '1'
    }
    foreach ($name in [Environment]::GetEnvironmentVariables($target).Keys) {
        if ($name.StartsWith('PARUX_', [StringComparison]::OrdinalIgnoreCase) -or $set.ContainsKey($name)) {
            $saved[$name] = [Environment]::GetEnvironmentVariable($name, $target)
        }
    }
    try {
        foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $null, $target) }
        foreach ($name in $set.Keys) { [Environment]::SetEnvironmentVariable($name, $set[$name], $target) }
        & $Dotnet @Arguments
        if ($LASTEXITCODE -ne 0) { throw 'The requested FlaUI scale run did not complete successfully. Keep its private TRX, if present.' }
    } finally {
        foreach ($name in $set.Keys) { [Environment]::SetEnvironmentVariable($name, $null, $target) }
        foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name], $target) }
    }
}

function Assert-DpiScaleMatchesCapture($Review, [int]$RequestedScale, [string]$ExpectedExe, [string]$ExpectedDll,
    [DateTimeOffset]$Started, [DateTimeOffset]$Finished) {
    if ($Review.status -cne 'SINGLE_SCALE_EVIDENCE_REVIEWED' -or $Review.matrix -cne 'NOT RUN' -or
        $Review.scale.scalePercent -ne $RequestedScale -or $Review.scale.cases -ne 8 -or
        $Review.scale.observedDesktopFiles.executableSha256 -cne $ExpectedExe -or
        $Review.scale.observedDesktopFiles.assemblySha256 -cne $ExpectedDll -or
        [DateTimeOffset]$Review.scale.runStartedUtc -lt $Started -or [DateTimeOffset]$Review.scale.runFinishedUtc -gt $Finished) {
        throw 'The owned-window scale, artifact or timing evidence did not match the current capture.'
    }
}

try {
    $null = Get-PlainDpiRunDirectory $repo
    Assert-PaRuXCandidateSource -RepoRoot $repo -ExpectedCommit $ExactSourceCommit
    foreach ($state in @('.ai/artifacts/ui-data', 'TestResults/UIArtifacts')) {
        $null = Get-PlainDpiRunDirectory (Join-Path $repo $state) -AllowMissing
    }
    $alreadyRunning = @(Get-Process -Name 'PaRuX','PaRuX.Server' -ErrorAction SilentlyContinue)
    try {
        if ($alreadyRunning.Count -ne 0) { throw 'Close existing PaRuX Desktop and Core instances before this isolated capture. Nothing was stopped.' }
    } finally { foreach ($process in $alreadyRunning) { $process.Dispose() } }

    $app = Join-Path $repo 'src/PaRuX.App/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64/PaRuX.exe'
    $ui = Join-Path $repo 'tests/PaRuX.UITests/bin/x64/Release/net10.0-windows10.0.19041.0/PaRuX.UITests.dll'
    $desktopBefore = Get-DpiRunBinaryDigest $app '.exe'
    $desktopLibrary = [IO.Path]::ChangeExtension($app, '.dll')
    $desktopLibraryBefore = Get-DpiRunBinaryDigest $desktopLibrary '.dll'
    $core = $null
    foreach ($candidate in @(
        (Join-Path ([IO.Path]::GetDirectoryName($app)) 'PaRuX.Server/PaRuX.Server.exe'),
        (Join-Path $repo 'src/PaRuX.Server/bin/Release/net10.0/PaRuX.Server.exe'),
        (Join-Path $repo 'src/PaRuX.Server/bin/x64/Release/net10.0/PaRuX.Server.exe')
    )) {
        $null = Get-PlainDpiRunDirectory ([IO.Path]::GetDirectoryName($candidate)) -AllowMissing
        if (Test-Path -LiteralPath $candidate) { $core = $candidate; break }
    }
    if ($null -eq $core) { throw 'Prebuilt local Release Core output is missing.' }

    $coreBefore = Get-DpiRunBinaryDigest $core '.exe'
    $coreCompanions = Get-DpiCoreCompanionDigests $core
    $uiBefore = Get-DpiRunBinaryDigest $ui '.dll'
    Assert-DpiNotPortable $app
    Assert-DpiNotPortable $core

    $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $runRoot = Get-PlainDpiRunDirectory $ResultsRoot
    $target = Join-Path $runRoot ("parux-dpi-$Scale-" + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $target -ErrorAction Stop
    $null = Get-PlainDpiRunDirectory $target
    $trxName = "dpi-$Scale.trx"
    Write-Host "Private DPI receipt (keep it local): $(Join-Path $target $trxName)"
    $prefix = 'FullyQualifiedName=PaRuX.UITests.Tests.NavigationLayoutReachabilityTests.'
    $methods = @(
        'Every_workspace_is_reachable_by_mouse_and_keyboard_at_each_window_size',
        'Collapsed_navigation_pane_keeps_every_workspace_reachable_and_can_be_reopened',
        'Corporate_workspaces_are_reachable_in_the_same_window_matrix'
    )
    $filter = ($methods | ForEach-Object { $prefix + $_ }) -join '|'
    # VSTest is called on the fixed prebuilt assembly, never a project or a
    # shell command. No restore/build targets or broader discovery filter.
    $arguments = @('vstest', $ui, "/TestAdapterPath:$([IO.Path]::GetDirectoryName($ui))", '/Platform:x64',
        "/TestCaseFilter:$filter", "/Logger:trx;LogFileName=$trxName", "/ResultsDirectory:$target")
    $started = [DateTimeOffset]::UtcNow
    Push-Location $repo
    try { Invoke-IsolatedDpiTestHost $dotnet $app $core $Scale $arguments } finally { Pop-Location }
    $finished = [DateTimeOffset]::UtcNow

    Assert-PaRuXCandidateSource -RepoRoot $repo -ExpectedCommit $ExactSourceCommit
    if ((Get-DpiRunBinaryDigest $app '.exe') -cne $desktopBefore -or
        (Get-DpiRunBinaryDigest $desktopLibrary '.dll') -cne $desktopLibraryBefore -or
        (Get-DpiRunBinaryDigest $core '.exe') -cne $coreBefore -or
        (Get-DpiRunBinaryDigest $ui '.dll') -cne $uiBefore) { throw 'Prebuilt files changed during the scale run; keep the TRX as diagnostic only.' }
    Assert-DpiCoreCompanionsUnchanged $core $coreCompanions
    Assert-DpiNotPortable $app
    Assert-DpiNotPortable $core

    $reviewed = & (Join-Path $PSScriptRoot 'verify-native-dpi-evidence.ps1') -SingleScale $Scale -ScaleTrx (Join-Path $target $trxName)
    if ($LASTEXITCODE -ne 0) { throw 'The single-scale TRX is incomplete; no qualifying scale receipt.' }
    $review = $reviewed | ConvertFrom-Json
    Assert-DpiScaleMatchesCapture $review ([int]$Scale) $desktopBefore $desktopLibraryBefore $started $finished
    [ordered]@{
        schemaVersion = 2
        status = 'SINGLE_SCALE_EVIDENCE_REVIEWED'
        matrix = 'NOT RUN'
        cleanSourceCommitObservedBeforeAndAfter = $ExactSourceCommit
        artifactSourceIndependentlyAttested = $false
        scaleReceipt = $review.scale
        prebuiltUiAssemblySha256 = $uiBefore
        prebuiltCoreFiles = [ordered]@{
            executableSha256 = $coreBefore
            assemblySha256 = $coreCompanions.assembly
            depsSha256 = $coreCompanions.deps
            runtimeConfigSha256 = $coreCompanions.runtimeConfig
        }
    } | ConvertTo-Json -Depth 5
} finally {
    Exit-PaRuXThrottledRun -Lease ([ref]$gate)
}
