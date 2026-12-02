<#
.SYNOPSIS
    Report the locally observed PaRuX acceptance prerequisites without changing host state.
.DESCRIPTION
    This is planning evidence, not a test pass. An undetected Playnite installation may use
    a custom path. GPU adapters and memory do not establish physical, clean-machine,
    graphics-performance, eGPU, controller, or HDR acceptance.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$isWindowsHost = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
$record = [ordered]@{
    schemaVersion = 1
    observedUtc = [DateTime]::UtcNow.ToString('o')
    scope = 'prerequisite inventory only'
    platform = [Environment]::OSVersion.Platform.ToString()
    windows = $null
    dotnet = $null
    playnite = $null
    gpuClasses = $null
    nativeTests = if ($isWindowsHost) { 'NOT RUN' } else { 'BLOCKED' }
}
if (-not $isWindowsHost) {
    $record | ConvertTo-Json -Depth 5
    return
}

# Do not fingerprint the host: omit machine/user name, versions of installed apps, serials,
# network addresses, project paths, registry inventory, and attached-device identifiers.
$computer = Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue
$os = Get-CimInstance Win32_OperatingSystem -ErrorAction SilentlyContinue
$arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
$record.windows = [ordered]@{
    version = $os.Version
    architecture = $arch
    logicalCores = [Environment]::ProcessorCount
    ramGiB = $(if ($computer.TotalPhysicalMemory -gt 0) { [Math]::Round($computer.TotalPhysicalMemory / 1GB, 1) })
    isolatedCleanTestHost = 'NOT VERIFIED'
    interactiveDesktop = 'NOT VERIFIED'
}

$dotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$record.dotnet = if ($dotnet) { 'DETECTED ON PATH' } else { 'NOT DETECTED ON PATH' }
$roots = @($env:LOCALAPPDATA, $env:ProgramFiles, ${env:ProgramFiles(x86)}) | Where-Object { $_ }
$knownPlaynite = foreach ($root in $roots) {
    Test-Path -LiteralPath (Join-Path $root 'Playnite\Playnite.FullscreenApp.exe') -PathType Leaf
}
$record.playnite = if (($knownPlaynite -contains $true) -or
    (Get-Command Playnite.FullscreenApp.exe -CommandType Application -ErrorAction SilentlyContinue)) {
    'DETECTED'
} else { 'NOT DETECTED IN STANDARD LOCATIONS' }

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
