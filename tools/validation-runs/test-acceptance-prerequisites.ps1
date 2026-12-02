$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'get-acceptance-prerequisites.ps1'
$actual = & $source | ConvertFrom-Json
if ($actual.scope -cne 'prerequisite inventory only' -or
    $actual.nativeTests -notin @('NOT RUN', 'BLOCKED')) {
    throw 'Inventory claimed a native test result.'
}
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -and
    ($actual.nativeTests -cne 'BLOCKED' -or $null -ne $actual.windows -or $null -ne $actual.gpuClasses)) {
    throw 'Non-Windows inventory fabricated Windows evidence.'
}

# Isolated fixture exercises Windows projection with fake CIM responses; not a native test.
$temp = Join-Path ([IO.Path]::GetTempPath()) ('parux-preflight-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
$fixture = Join-Path $temp 'fixture.ps1'
$playnite = Join-Path $temp 'Playnite'
New-Item -ItemType Directory -Path $playnite | Out-Null
New-Item -ItemType File -Path (Join-Path $playnite 'Playnite.FullscreenApp.exe') | Out-Null
try {
    $stub = @'
function Get-CimInstance($ClassName, $ErrorAction) {
    switch ($ClassName) {
        'Win32_ComputerSystem' { [pscustomobject]@{ TotalPhysicalMemory = 16GB; Name = 'private-test-host' } }
        'Win32_OperatingSystem' { [pscustomobject]@{ Version = '10.0.26100'; SerialNumber = 'private-test-id' } }
        'Win32_VideoController' { [pscustomobject]@{ Name = 'NVIDIA private-test-model' }; [pscustomobject]@{ Name = 'Intel GPU' } }
        default { throw 'Unexpected inventory request.' }
    }
}
$env:LOCALAPPDATA = $PSScriptRoot
$env:PROCESSOR_ARCHITEW6432 = 'AMD64'
'@
    $text = Get-Content -LiteralPath $source -Raw
    $text = $text.Replace('$isWindowsHost = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT',
        $stub + [Environment]::NewLine + '$isWindowsHost = $true')
    Set-Content -LiteralPath $fixture -Value $text -Encoding UTF8
    $savedAppData = $env:LOCALAPPDATA; $savedArchitecture = $env:PROCESSOR_ARCHITEW6432
    try { $json = & $fixture }
    finally { $env:LOCALAPPDATA = $savedAppData; $env:PROCESSOR_ARCHITEW6432 = $savedArchitecture }
    if ($json -match 'private-test-' -or $json -like "*$temp*") { throw 'Sensitive host details leaked.' }
    $fake = $json | ConvertFrom-Json
    if ($fake.nativeTests -cne 'NOT RUN' -or $fake.windows.ramGiB -ne 16 -or
        $fake.windows.architecture -cne 'AMD64' -or $fake.playnite -cne 'DETECTED' -or
        ($fake.gpuClasses -join ',') -cne 'Intel,NVIDIA' -or
        $fake.windows.isolatedCleanTestHost -cne 'NOT VERIFIED') {
        throw 'Fixture observations were missing, incorrectly classified or overstated.'
    }
} finally {
    Remove-Item -LiteralPath $temp -Force -Recurse
}
Write-Host 'Prerequisite inventory checks passed (local host + fixtures only).'
