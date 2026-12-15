<#
.SYNOPSIS
    Report the locally observed PaRuX acceptance prerequisites without changing host state.
.DESCRIPTION
    This is planning evidence, not a test pass. An undetected Playnite installation may use
    a custom path; use -PlayniteFolder for an explicit local folder. GPU adapters and memory do not establish physical, clean-machine,
    graphics-performance, eGPU, controller, or HDR acceptance.
#>
[CmdletBinding()]
param([AllowEmptyString()][string]$PlayniteFolder)

$ErrorActionPreference = 'Stop'
$isWindowsHost = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
$playniteFolderSpecified = $PSBoundParameters.ContainsKey('PlayniteFolder')
$record = [ordered]@{
    schemaVersion = 2
    observedUtc = [DateTime]::UtcNow.ToString('o')
    scope = 'prerequisite inventory only'
    platform = [Environment]::OSVersion.Platform.ToString()
    windows = $null
    dotnet = $null
    playnite = $null
    playniteComponents = $null
    gpuClasses = $null
    nativeTests = 'BLOCKED'
}
if (-not $isWindowsHost) {
    $record | ConvertTo-Json -Depth 5
    return
}

# Match the acceptance runners: Windows and an AMD64 environment value alone
# do not distinguish a native x64 process from WOW or ARM64 emulation.
$nativeAmd64Runner = $false
try {
    . (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
    Assert-PaRuXNativeWindowsAmd64
    $nativeAmd64Runner = $true
    $record.nativeTests = 'NOT RUN'
} catch {
    # Diagnostic only. Do not copy exception messages or claim native readiness.
}

. (Join-Path $PSScriptRoot 'require-ui-smoke-session.ps1')
$uiSmokeSession = Get-PaRuXUiSmokeSessionSignal

# Do not fingerprint the host: omit machine/user name, versions of installed apps, serials,
# network addresses, project paths, registry inventory, and attached-device identifiers.
$computer = Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue
$os = Get-CimInstance Win32_OperatingSystem -ErrorAction SilentlyContinue
$arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
$reportedArchitecture = switch ($arch) {
    'AMD64' { 'AMD64' }
    'ARM64' { 'ARM64' }
    'x86' { 'x86' }
    default { $null }
}
$record.windows = [ordered]@{
    version = $os.Version
    architecture = if ($nativeAmd64Runner) { 'AMD64' } else { $null }
    reportedArchitecture = $reportedArchitecture
    nativeAmd64Runner = if ($nativeAmd64Runner) { 'OBSERVED NATIVE AMD64' } else { 'NOT VERIFIED OR UNSUPPORTED' }
    logicalCores = [Environment]::ProcessorCount
    ramGiB = $(if ($computer.TotalPhysicalMemory -gt 0) { [Math]::Round($computer.TotalPhysicalMemory / 1GB, 1) })
    isolatedCleanTestHost = 'NOT VERIFIED'
    interactiveDesktop = 'NOT VERIFIED'
    uiSmokeSession = $uiSmokeSession
}

$dotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$record.dotnet = if ($dotnet) { 'DETECTED ON PATH' } else { 'NOT DETECTED ON PATH' }
function Test-LocallyAvailablePlayniteMetadata([int]$Attributes) {
    # Reparse, Offline, RecallOnOpen and RecallOnDataAccess. Never follow
    # links or ask a storage provider to make deferred content available.
    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor 0x00440000
    return ($Attributes -band $unavailable) -eq 0
}

function Get-PlainLocalPlayniteFolder([string]$Folder) {
    if ([string]::IsNullOrWhiteSpace($Folder) -or $Folder -match '[\x00-\x1f]' -or
        $Folder.StartsWith('\\') -or $Folder.StartsWith('//')) { return $null }

    # PowerShell 5.1's .NET Framework does not expose Path.IsPathFullyQualified.
    if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
        if ($Folder -notmatch '^[A-Za-z]:[\\/]' -or $Folder.Substring(2).Contains(':')) { return $null }
    } elseif (-not $Folder.StartsWith('/')) { return $null }

    try {
        $full = [IO.Path]::GetFullPath($Folder)
        $root = [IO.Path]::GetPathRoot($full)
        $volume = [IO.DriveInfo]::new($root)
        if ($volume.DriveType -in @([IO.DriveType]::Network, [IO.DriveType]::NoRootDirectory)) { return $null }

        # Inspect existing ancestors from the volume down; never follow a linked directory.
        $ancestors = [System.Collections.Generic.Stack[string]]::new()
        for ($path = [IO.DirectoryInfo]::new($full); $null -ne $path; $path = $path.Parent) {
            $ancestors.Push($path.FullName)
        }
        while ($ancestors.Count -gt 0) {
            $item = Get-Item -LiteralPath ($ancestors.Pop()) -Force -ErrorAction Stop
            if (-not $item.PSIsContainer -or -not (Test-LocallyAvailablePlayniteMetadata $item.Attributes)) {
                return $null
            }
        }
        return $full
    } catch { return $null }
}

function Test-PlainPlayniteLeaf([string]$Folder, [string]$Leaf) {
    try {
        $item = Get-Item -LiteralPath ([IO.Path]::Combine($Folder, $Leaf)) -Force -ErrorAction Stop
        if ($item.PSIsContainer -or -not (Test-LocallyAvailablePlayniteMetadata $item.Attributes)) { return $false }
        # A portable marker can be empty. A zero-byte executable cannot
        # establish even local executable presence. No content is opened.
        return $Leaf -ceq 'portable.dat' -or $item.Length -gt 0
    } catch { return $false }
}

$record.playniteComponents = [ordered]@{
    scope = if ($playniteFolderSpecified) { 'EXPLICIT FOLDER' } else { 'STANDARD LOCATIONS OR LOCAL PATH' }
    folder = 'NOT SUPPLIED'
    desktop = 'NOT CHECKED'
    fullscreen = 'NOT CHECKED'
    portableMarker = 'NOT CHECKED'
    desktopAndFullscreenInSameFolder = 'NOT CHECKED'
    fullscreenAndPortableMarkerInSameFolder = 'NOT CHECKED'
}

if ($playniteFolderSpecified) {
    $explicitFolder = Get-PlainLocalPlayniteFolder $PlayniteFolder
    if ($explicitFolder) {
        $paths = @($explicitFolder)
        $record.playniteComponents.folder = 'OBSERVED LOCAL FOLDER'
    } else {
        $paths = @()
        $record.playniteComponents.folder = 'INVALID OR UNAVAILABLE'
    }
} else {
    $roots = @($env:LOCALAPPDATA, $env:APPDATA, $env:ProgramFiles, ${env:ProgramFiles(x86)}) | Where-Object { $_ }
    $candidates = @($roots | ForEach-Object { [IO.Path]::Combine($_, 'Playnite') })
    $candidates += @($env:PATH -split [IO.Path]::PathSeparator | Where-Object { $_ })
    $paths = @($candidates | ForEach-Object { Get-PlainLocalPlayniteFolder $_ } | Where-Object { $_ } | Select-Object -Unique)
}

if ($record.playniteComponents.folder -eq 'INVALID OR UNAVAILABLE') {
    $record.playnite = 'EXPLICIT FOLDER INVALID OR UNAVAILABLE'
} else {
    $desktop = $false
    $fullscreen = $false
    $portable = $false
    $dualMode = $false
    $portableFullscreen = $false
    foreach ($path in $paths) {
        $hasDesktop = Test-PlainPlayniteLeaf $path 'Playnite.DesktopApp.exe'
        $hasFullscreen = Test-PlainPlayniteLeaf $path 'Playnite.FullscreenApp.exe'
        $desktop = $desktop -or $hasDesktop
        $fullscreen = $fullscreen -or $hasFullscreen
        $hasPortableMarker = $false
        if ($hasDesktop -or $hasFullscreen -or $playniteFolderSpecified) {
            $hasPortableMarker = Test-PlainPlayniteLeaf $path 'portable.dat'
        }
        $portable = $portable -or $hasPortableMarker
        $dualMode = $dualMode -or ($hasDesktop -and $hasFullscreen)
        $portableFullscreen = $portableFullscreen -or ($hasFullscreen -and $hasPortableMarker)
    }
    $record.playniteComponents.desktop = if ($desktop) { 'OBSERVED' } else { 'NOT OBSERVED' }
    $record.playniteComponents.fullscreen = if ($fullscreen) { 'OBSERVED' } else { 'NOT OBSERVED' }
    $record.playniteComponents.portableMarker = if ($portable) { 'OBSERVED' } else { 'NOT OBSERVED' }
    $record.playniteComponents.desktopAndFullscreenInSameFolder = if ($dualMode) { 'OBSERVED' } else { 'NOT OBSERVED' }
    $record.playniteComponents.fullscreenAndPortableMarkerInSameFolder = if ($portableFullscreen) { 'OBSERVED' } else { 'NOT OBSERVED' }
    $record.playnite = if ($desktop -or $fullscreen) { 'DETECTED' }
        elseif ($playniteFolderSpecified) { 'NOT DETECTED IN EXPLICIT FOLDER' }
        else { 'NOT DETECTED IN STANDARD LOCATIONS' }
}

try {
    $gpuNames = @(Get-CimInstance Win32_VideoController -ErrorAction Stop | ForEach-Object Name)
    $families = @(foreach ($name in $gpuNames) {
        switch -Regex ($name) {
            'NVIDIA' { 'NVIDIA'; break }
            'AMD|Radeon' { 'AMD'; break }
            'Intel' { 'Intel'; break }
            default { 'Other or virtual adapter' }
        }
    })
    $record.gpuClasses = @($families | Sort-Object -Unique)
} catch {
    $record.gpuClasses = $null
}
$record | ConvertTo-Json -Depth 5
