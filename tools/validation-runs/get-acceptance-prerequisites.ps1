<#
.SYNOPSIS
    Report the locally observed PaRuX acceptance prerequisites without changing host state.
.DESCRIPTION
    This is planning evidence, not a test pass. An undetected Playnite installation may use
    a custom path; use -PlayniteFolder when multiple Fullscreen folders are found or the standard
    inventory reaches its limit. Counts and selection hints do not include paths or verify launch.
    GPU adapters and memory do not establish physical, clean-machine,
    graphics-performance, eGPU, controller, or HDR acceptance. The SDK inventory checks
    local file metadata only; the acceptance runner still validates actual SDK resolution.
    Use -NativeDpiPreflight to check the current BIC-06 scale input and adjacent desktop
    artifact metadata without launching PaRuX or reading/changing Windows display scaling.
    Use -HardwareProfilePreflight to record installed and Windows-visible RAM separately.
    -ReportedEgpuLink is an operator report, never a topology detection or test result.
#>
[CmdletBinding()]
param([AllowEmptyString()][string]$PlayniteFolder, [switch]$NativeDpiPreflight,
    [switch]$HardwareProfilePreflight,
    [ValidateSet('Unknown', 'USB4', 'OCuLink', 'Thunderbolt', 'None')][string]$ReportedEgpuLink = 'Unknown')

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
    dotnetSdk = $null
    playnite = $null
    playniteComponents = $null
    gpuClasses = $null
    nativeTests = 'BLOCKED'
}
if ($NativeDpiPreflight) {
    $record.nativeDpi = [ordered]@{
        scaleInput = 'NOT CHECKED'
        expectedWindowDpi = $null
        artifactSelection = 'NOT CHECKED'
        artifactMetadata = 'NOT CHECKED'
        ownedWindowMonitorAndDpi = 'NOT RUN'
        nativeDpiCases = if ($isWindowsHost) { 'NOT RUN' } else { 'BLOCKED' }
    }
}
if ($HardwareProfilePreflight -or $PSBoundParameters.ContainsKey('ReportedEgpuLink')) {
    $hardwareProfile = [ordered]@{
        reportedEgpuLink = $ReportedEgpuLink
        egpuLinkEvidence = if ($ReportedEgpuLink -eq 'Unknown') { 'NOT REPORTED' } else { 'OPERATOR REPORTED ONLY' }
        installedMemoryBytes = $null
        windowsVisibleMemoryBytes = $null
        testedBuild = 'NOT OBSERVED'
        inferenceRuntime = 'NOT OBSERVED'
        adapterDriver = 'NOT OBSERVED'
        dedicatedVram = 'NOT OBSERVED'
    }
    # The OS-visible counter is not the sum of DIMM capacities. Do not copy
    # either counter into the other when one CIM class is unavailable.
    if ($isWindowsHost) {
        try {
            $modules = @(Get-CimInstance -ClassName Win32_PhysicalMemory -Property Capacity -ErrorAction Stop)
            if ($modules.Count -ge 1 -and $modules.Count -le 128) {
                [decimal]$bytes = 0
                foreach ($module in $modules) {
                    if ($module.Capacity -isnot [uint64] -or $module.Capacity -eq 0) { $bytes = 0; break }
                    $bytes += $module.Capacity
                }
                if ($bytes -gt 0 -and $bytes -le [long]::MaxValue) { $hardwareProfile.installedMemoryBytes = [long]$bytes }
            }
        } catch { }
        try {
            $systems = @(Get-CimInstance -ClassName Win32_OperatingSystem -Property TotalVisibleMemorySize -ErrorAction Stop)
            if ($systems.Count -eq 1 -and $systems[0].TotalVisibleMemorySize -is [uint64] -and
                $systems[0].TotalVisibleMemorySize -gt 0) {
                [decimal]$bytes = [decimal]$systems[0].TotalVisibleMemorySize * 1024
                if ($bytes -le [long]::MaxValue) { $hardwareProfile.windowsVisibleMemoryBytes = [long]$bytes }
            }
        } catch { }
    }
    $record.hardwareProfile = $hardwareProfile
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
function Test-AvailableLocalMetadata([int]$Attributes) {
    # Reparse, Offline, RecallOnOpen and RecallOnDataAccess. Never follow
    # links or ask a storage provider to make deferred content available.
    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor 0x00440000
    return ($Attributes -band $unavailable) -eq 0
}

function Get-PlainLocalFolder([string]$Folder) {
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
            if (-not $item.PSIsContainer -or -not (Test-AvailableLocalMetadata $item.Attributes)) {
                return $null
            }
        }
        return $full
    } catch { return $null }
}

function Test-PlainLocalLeaf([string]$Folder, [string]$Leaf, [switch]$AllowEmpty, [long]$MaximumLength = [long]::MaxValue) {
    try {
        $item = Get-Item -LiteralPath ([IO.Path]::Combine($Folder, $Leaf)) -Force -ErrorAction Stop
        if ($item.PSIsContainer -or -not (Test-AvailableLocalMetadata $item.Attributes)) { return $false }
        # A portable marker can be empty. A zero-byte executable cannot
        # establish even local executable presence. No content is opened.
        return $item.Length -le $MaximumLength -and ($AllowEmpty -or $item.Length -gt 0)
    } catch { return $false }
}

# This mirrors the source harness inputs, not its runtime ownership proof.
if ($NativeDpiPreflight) {
    $dpi = $record.nativeDpi
    $scale = [Environment]::GetEnvironmentVariable('PARUX_BIC06_EXPECTED_DPI_SCALE', 'Process')
    $dpi.expectedWindowDpi = switch -CaseSensitive ($scale) {
        '100' { 96 }
        '125' { 120 }
        '150' { 144 }
    }
    $dpi.scaleInput = if ($null -ne $dpi.expectedWindowDpi) { 'VALID EXACT OPT-IN' }
        elseif ($null -eq $scale) { 'NOT SET: DIAGNOSTIC ONLY' }
        else { 'INVALID: USE EXACTLY 100, 125 OR 150' }

    $selectedApplication = [Environment]::GetEnvironmentVariable('PARUX_UI_APP_PATH', 'Process')
    $dpi.artifactSelection = if ($null -eq $selectedApplication) { 'HARNESS DEFAULT' } else { 'EXPLICIT HARNESS PATH' }
    if ($null -eq $selectedApplication) {
        $selectedApplication = Join-Path (Join-Path $PSScriptRoot '../..') 'src/PaRuX.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/PaRuX.exe'
    }
    $dpi.artifactMetadata = 'EXACT LOCAL PARUX EXE AND ADJACENT DLL NOT OBSERVED'
    try {
        $leaf = [IO.Path]::GetFileName($selectedApplication)
        $folder = Get-PlainLocalFolder ([IO.Path]::GetDirectoryName($selectedApplication))
        if ($leaf -ieq 'PaRuX.exe' -and $folder -and
            (Test-PlainLocalLeaf $folder $leaf -MaximumLength 128MB) -and
            (Test-PlainLocalLeaf $folder ([IO.Path]::ChangeExtension($leaf, '.dll')) -MaximumLength 128MB)) {
            $dpi.artifactMetadata = 'BOUNDED LOCAL EXE AND DLL METADATA OBSERVED'
        }
    } catch {
        # Invalid paths and unreadable metadata cannot satisfy the artifact gate.
    }
    if (-not $nativeAmd64Runner -or $uiSmokeSession -cne 'OBSERVED INTERACTIVE SESSION SIGNALS' -or
        $null -eq $dpi.expectedWindowDpi -or
        $dpi.artifactMetadata -cne 'BOUNDED LOCAL EXE AND DLL METADATA OBSERVED') {
        $dpi.nativeDpiCases = 'BLOCKED'
    }
}

# The presence of dotnet on PATH does not distinguish SDKs from runtimes.
# Compare with the repo-pinned stable latestPatch policy without starting the
# selected executable, reading binaries, or scanning any other installation.
function Get-SdkRequirement([string]$ManifestFolder) {
    try {
        $folder = Get-PlainLocalFolder $ManifestFolder
        if (-not $folder) { return $null }
        $manifest = [IO.Path]::Combine($folder, 'global.json')
        $item = Get-Item -LiteralPath $manifest -Force -ErrorAction Stop
        if ($item.PSIsContainer -or -not (Test-AvailableLocalMetadata $item.Attributes) -or
            $item.Length -le 0 -or $item.Length -gt 4096) { return $null }
        $json = Get-Content -LiteralPath $manifest -Raw -ErrorAction Stop
        # PowerShell can unwrap a root array and coerce numeric/string values
        # when comparing them to a Boolean. This is only metadata for the exact
        # supported pin shape, not an emulation of hostfxr's resolver.
        if (-not $json.TrimStart().StartsWith('{', [StringComparison]::Ordinal)) { return $null }
        $pin = ConvertFrom-Json -InputObject $json -ErrorAction Stop
        if ($pin -isnot [pscustomobject] -or $pin.PSObject.Properties.Name -cnotcontains 'sdk') { return $null }
        $sdk = $pin.sdk
        if ($sdk -isnot [pscustomobject]) { return $null }
        $fields = @($sdk.PSObject.Properties.Name)
        if ($fields -cnotcontains 'rollForward' -or $fields -cnotcontains 'version' -or
            $sdk.rollForward -isnot [string] -or $sdk.rollForward -cne 'latestPatch' -or
            $sdk.version -isnot [string] -or $sdk.version -cnotmatch '\A[0-9]{1,2}\.[0-9]{1,2}\.[1-9][0-9]{2}\z' -or
            $fields -contains 'paths' -or $fields -contains 'errorMessage') { return $null }
        if ($fields -contains 'allowPrerelease' -and ($fields -cnotcontains 'allowPrerelease' -or
            $sdk.allowPrerelease -isnot [bool] -or $sdk.allowPrerelease)) { return $null }
        return [Version]::new($sdk.version)
    } catch { return $null }
}

function Observe-LocalSdk([string]$Executable, [Version]$Required) {
    if (-not $Required) { return 'PIN UNAVAILABLE OR UNSUPPORTED' }
    if ([string]::IsNullOrEmpty($Executable)) { return 'HOST NOT DETECTED ON PATH' }
    try {
        $hostFolder = Get-PlainLocalFolder ([IO.Path]::GetDirectoryName($Executable))
        if (-not $hostFolder) { return 'HOST NOT OBSERVED LOCALLY' }
        $hostLeaf = [IO.Path]::GetFileName($Executable)
        if ($hostLeaf -notin @('dotnet.exe', 'dotnet') -or
            -not (Test-PlainLocalLeaf $hostFolder $hostLeaf)) { return 'HOST NOT OBSERVED LOCALLY' }
        $sdkFolder = Get-PlainLocalFolder ([IO.Path]::Combine($hostFolder, 'sdk'))
        if (-not $sdkFolder) { return 'SDK FOLDER NOT OBSERVED LOCALLY' }
        $directories = @(Get-ChildItem -LiteralPath $sdkFolder -Directory -Force -ErrorAction Stop | Select-Object -First 257)
        if ($directories.Count -gt 256) { return 'SDK INVENTORY LIMIT REACHED' }
        foreach ($candidate in $directories) {
            if (-not (Test-AvailableLocalMetadata $candidate.Attributes) -or
                $candidate.Name -cnotmatch '^[0-9]{1,2}\.[0-9]{1,2}\.[1-9][0-9]{2}$') { continue }
            $version = [Version]::new($candidate.Name)
            if ($version.Major -ne $Required.Major -or $version.Minor -ne $Required.Minor -or
                [Math]::Floor($version.Build / 100) -ne [Math]::Floor($Required.Build / 100) -or
                $version.Build -lt $Required.Build) { continue }
            $versionFolder = Get-PlainLocalFolder $candidate.FullName
            if ($versionFolder -and (Test-PlainLocalLeaf $versionFolder 'dotnet.dll') -and
                (Test-PlainLocalLeaf $versionFolder 'dotnet.runtimeconfig.json')) { return 'COMPATIBLE SDK FILES OBSERVED' }
        }
        return 'COMPATIBLE SDK FILES NOT OBSERVED'
    } catch { return 'SDK INVENTORY UNAVAILABLE' }
}

$sdkRequirement = Get-SdkRequirement (Join-Path $PSScriptRoot '../..')
$record.dotnetSdk = [ordered]@{
    requiredVersion = if ($sdkRequirement) { $sdkRequirement.ToString() } else { $null }
    observation = Observe-LocalSdk $(if ($dotnet) { $dotnet.Source }) $sdkRequirement
    resolver = 'NOT RUN'
}

$record.playniteComponents = [ordered]@{
    scope = if ($playniteFolderSpecified) { 'EXPLICIT FOLDER' } else { 'STANDARD LOCATIONS OR LOCAL PATH' }
    folder = 'NOT SUPPLIED'
    desktop = 'NOT CHECKED'
    fullscreen = 'NOT CHECKED'
    portableMarker = 'NOT CHECKED'
    desktopAndFullscreenInSameFolder = 'NOT CHECKED'
    fullscreenAndPortableMarkerInSameFolder = 'NOT CHECKED'
    fullscreenCandidateFolders = $null
    fullscreenSelection = 'NOT CHECKED'
}

if ($playniteFolderSpecified) {
    $explicitFolder = Get-PlainLocalFolder $PlayniteFolder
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
    # Do not silently truncate the source of a supposedly unique selection.
    # Bound standard input candidates before any Playnite metadata probes.
    $inventoryLimit = 256
    $rawSeen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $raw = [Collections.Generic.List[string]]::new()
    foreach ($candidate in $candidates) {
        if ($rawSeen.Add($candidate)) { $raw.Add($candidate) }
        if ($raw.Count -gt $inventoryLimit) { break }
    }
    $paths = @()
    if ($raw.Count -gt $inventoryLimit) {
        $record.playniteComponents.folder = 'STANDARD INVENTORY LIMIT REACHED'
        $record.playniteComponents.fullscreenSelection = 'USE EXPLICIT FOLDER: STANDARD INVENTORY LIMIT REACHED'
    } else {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $paths = @(foreach ($candidate in $raw) {
            $folder = Get-PlainLocalFolder $candidate
            if ($folder) {
                $identity = $folder.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
                if ($seen.Add($identity)) { $folder }
            }
        })
    }
}

if ($record.playniteComponents.folder -eq 'STANDARD INVENTORY LIMIT REACHED') {
    $record.playnite = 'STANDARD INVENTORY LIMIT REACHED'
} elseif ($record.playniteComponents.folder -eq 'INVALID OR UNAVAILABLE') {
    $record.playnite = 'EXPLICIT FOLDER INVALID OR UNAVAILABLE'
} else {
    $desktop = $false
    $fullscreen = $false
    $portable = $false
    $dualMode = $false
    $portableFullscreen = $false
    $fullscreenCandidateFolders = 0
    foreach ($path in $paths) {
        $hasDesktop = Test-PlainLocalLeaf $path 'Playnite.DesktopApp.exe'
        $hasFullscreen = Test-PlainLocalLeaf $path 'Playnite.FullscreenApp.exe'
        $desktop = $desktop -or $hasDesktop
        $fullscreen = $fullscreen -or $hasFullscreen
        if ($hasFullscreen) { $fullscreenCandidateFolders++ }
        $hasPortableMarker = $false
        if ($hasDesktop -or $hasFullscreen -or $playniteFolderSpecified) {
            $hasPortableMarker = Test-PlainLocalLeaf $path 'portable.dat' -AllowEmpty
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
    $record.playniteComponents.fullscreenCandidateFolders = $fullscreenCandidateFolders
    $record.playniteComponents.fullscreenSelection = if ($fullscreenCandidateFolders -gt 1) {
        'USE EXPLICIT FOLDER: MULTIPLE FULLSCREEN CANDIDATES'
    } elseif ($fullscreenCandidateFolders -eq 1) {
        'ONE FULLSCREEN FOLDER OBSERVED'
    } else { 'NO FULLSCREEN FOLDER OBSERVED' }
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
