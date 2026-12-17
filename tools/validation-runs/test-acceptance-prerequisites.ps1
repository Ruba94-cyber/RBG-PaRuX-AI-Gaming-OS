$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'get-acceptance-prerequisites.ps1'
$actual = & $source | ConvertFrom-Json
if ($actual.schemaVersion -ne 2 -or $actual.scope -cne 'prerequisite inventory only' -or
    $actual.nativeTests -notin @('NOT RUN', 'BLOCKED')) {
    throw 'Inventory claimed a native test result.'
}
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -and
    ($actual.nativeTests -cne 'BLOCKED' -or $null -ne $actual.windows -or $null -ne $actual.gpuClasses -or $null -ne $actual.playniteComponents)) {
    throw 'Non-Windows inventory fabricated Windows evidence.'
}

# Isolated fixture exercises Windows projection with fake CIM responses; not a native test.
$temp = Join-Path ([IO.Path]::GetTempPath()) ('parux-preflight-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
$fixture = Join-Path $temp 'fixture.ps1'
$guardFixture = Join-Path $temp 'require-native-windows-amd64.ps1'
$sessionFixture = Join-Path $temp 'require-ui-smoke-session.ps1'
@'
function Get-PaRuXUiSmokeSessionSignal { return 'OBSERVED INTERACTIVE SESSION SIGNALS' }
'@ | Set-Content -LiteralPath $sessionFixture -Encoding UTF8
@'
function Assert-PaRuXNativeWindowsAmd64 {
    if ($env:PARUX_TEST_NATIVE_AMD64 -cne 'yes') { throw 'private-test-probe failure' }
}
'@ | Set-Content -LiteralPath $guardFixture -Encoding UTF8
$playnite = Join-Path $temp 'Playnite'
New-Item -ItemType Directory -Path $playnite | Out-Null
[IO.File]::WriteAllText((Join-Path $playnite 'Playnite.FullscreenApp.exe'), 'inert')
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
function Get-Command {
    param($Name, $CommandType, $ErrorAction)
    if ($Name -cne 'dotnet' -or $CommandType -cne 'Application') { throw 'Unexpected command probe.' }
    $executable = Join-Path $PSScriptRoot 'fake-dotnet/dotnet.exe'
    if ([IO.File]::Exists($executable)) { return [pscustomobject]@{ Source = $executable } }
}
function Get-Item {
    [CmdletBinding()]
    param([string]$LiteralPath, [switch]$Force)
    $item = Microsoft.PowerShell.Management\Get-Item @PSBoundParameters
    if ($item.FullName -ceq $env:PARUX_TEST_DEFERRED_PATH) {
        return [pscustomobject]@{
            FullName = $item.FullName
            PSIsContainer = $item.PSIsContainer
            Attributes = ([int]$item.Attributes) -bor ([int]$env:PARUX_TEST_DEFERRED_ATTRIBUTE)
            Length = $item.Length
        }
    }
    return $item
}
$env:LOCALAPPDATA = $PSScriptRoot
$env:APPDATA = Join-Path $PSScriptRoot 'roaming'
$env:ProgramFiles = $PSScriptRoot
${env:ProgramFiles(x86)} = $PSScriptRoot
$env:PATH = $PSScriptRoot
if ($env:PARUX_TEST_PLAYNITE_PATH) { $env:PATH = $env:PARUX_TEST_PLAYNITE_PATH }
$env:PROCESSOR_ARCHITEW6432 = 'AMD64'
'@
    $text = Get-Content -LiteralPath $source -Raw
    $text = $text.Replace('$isWindowsHost = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT',
        $stub + [Environment]::NewLine + '$isWindowsHost = $true')
    $text = $text.Replace("(Join-Path " + '$PSScriptRoot' + " '../..')", '$PSScriptRoot')
    [IO.File]::WriteAllText((Join-Path $temp 'global.json'),
        '{"sdk":{"version":"10.0.302","rollForward":"latestPatch"}}')
    Set-Content -LiteralPath $fixture -Value $text -Encoding UTF8
    function Invoke-Projection {
        $names = 'LOCALAPPDATA', 'APPDATA', 'ProgramFiles', 'ProgramFiles(x86)', 'PATH', 'PROCESSOR_ARCHITEW6432'
        $saved = @{}
        foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
        try { & $fixture @args }
        finally {
            foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
        }
    }
    $previousProbe = [Environment]::GetEnvironmentVariable('PARUX_TEST_NATIVE_AMD64')
    try {
        $env:PARUX_TEST_NATIVE_AMD64 = 'no'
        $notVerified = Invoke-Projection
        $unverified = $notVerified | ConvertFrom-Json
        if ($unverified.nativeTests -cne 'BLOCKED' -or
            $unverified.windows.nativeAmd64Runner -cne 'NOT VERIFIED OR UNSUPPORTED' -or
            $unverified.windows.reportedArchitecture -cne 'AMD64' -or
            $null -ne $unverified.windows.architecture -or $notVerified -match 'private-test-') {
            throw 'An AMD64 environment value was treated as positive native-runner evidence, or diagnostics leaked.'
        }
        $env:PARUX_TEST_NATIVE_AMD64 = 'yes'
        $json = Invoke-Projection
        if ($json -match 'private-test-' -or $json -like "*$temp*") { throw 'Sensitive host details leaked.' }
        $fake = $json | ConvertFrom-Json
        if ($fake.playniteComponents.folder -cne 'NOT SUPPLIED' -or
            $fake.playniteComponents.desktop -cne 'NOT OBSERVED' -or
            $fake.playniteComponents.fullscreen -cne 'OBSERVED' -or
            $fake.playniteComponents.portableMarker -cne 'NOT OBSERVED') {
            throw 'Standard Playnite discovery did not distinguish components.'
        }

        if ($fake.dotnetSdk.requiredVersion -cne '10.0.302' -or
            $fake.dotnetSdk.observation -cne 'HOST NOT DETECTED ON PATH' -or $fake.dotnetSdk.resolver -cne 'NOT RUN') {
            throw 'Missing SDK host was not distinguished from test evidence.'
        }
        $sdkRoot = [IO.Directory]::CreateDirectory((Join-Path $temp 'fake-dotnet/sdk')).FullName
        [IO.File]::WriteAllText((Join-Path $temp 'fake-dotnet/dotnet.exe'), 'never execute synthetic host')
        foreach ($version in @('10.0.301', '10.0.402', '10.0.303-preview')) {
            $oldSdk = [IO.Directory]::CreateDirectory((Join-Path $sdkRoot $version)).FullName
            [IO.File]::WriteAllText((Join-Path $oldSdk 'dotnet.dll'), 'synthetic')
            [IO.File]::WriteAllText((Join-Path $oldSdk 'dotnet.runtimeconfig.json'), 'synthetic')
        }
        $partial = [IO.Directory]::CreateDirectory((Join-Path $sdkRoot '10.0.304')).FullName
        [IO.File]::WriteAllText((Join-Path $partial 'dotnet.dll'), 'synthetic')
        $wrong = Invoke-Projection | ConvertFrom-Json
        if ($wrong.dotnet -cne 'DETECTED ON PATH' -or
            $wrong.dotnetSdk.observation -cne 'COMPATIBLE SDK FILES NOT OBSERVED') {
            throw 'Runtime-only, wrong-band, preview, or incomplete metadata satisfied the required SDK.'
        }
        $sdkConfig = Join-Path $partial 'dotnet.runtimeconfig.json'
        [IO.File]::WriteAllText($sdkConfig, 'synthetic')
        $compatible = Invoke-Projection
        $observed = $compatible | ConvertFrom-Json
        if ($compatible.Contains($temp) -or $observed.dotnetSdk.observation -cne 'COMPATIBLE SDK FILES OBSERVED' -or
            $observed.dotnetSdk.resolver -cne 'NOT RUN' -or $observed.nativeTests -cne 'NOT RUN') {
            throw 'A compatible stable patch was not reported as private metadata only.'
        }
        $previousDeferredPath = [Environment]::GetEnvironmentVariable('PARUX_TEST_DEFERRED_PATH')
        $previousDeferredAttribute = [Environment]::GetEnvironmentVariable('PARUX_TEST_DEFERRED_ATTRIBUTE')
        try {
            $env:PARUX_TEST_DEFERRED_PATH = $sdkConfig
            $env:PARUX_TEST_DEFERRED_ATTRIBUTE = '4194304'
            $deferredSdk = Invoke-Projection | ConvertFrom-Json
            if ($deferredSdk.dotnetSdk.observation -cne 'COMPATIBLE SDK FILES NOT OBSERVED') {
                throw 'Deferred SDK metadata was treated as resident.'
            }
        } finally {
            [Environment]::SetEnvironmentVariable('PARUX_TEST_DEFERRED_PATH', $previousDeferredPath)
            [Environment]::SetEnvironmentVariable('PARUX_TEST_DEFERRED_ATTRIBUTE', $previousDeferredAttribute)
        }
        [IO.File]::WriteAllText((Join-Path $temp 'global.json'),
            '{"sdk":{"version":"10.0.302","rollForward":"latestMajor"}}')
        if ((Invoke-Projection | ConvertFrom-Json).dotnetSdk.observation -cne 'PIN UNAVAILABLE OR UNSUPPORTED') {
            throw 'Unsupported SDK policy was presented as positively understood.'
        }

        if ($null -ne $observed.PSObject.Properties['nativeDpi']) { throw 'Unrequested DPI prerequisites were inventoried.' }
        $savedScale = [Environment]::GetEnvironmentVariable('PARUX_BIC06_EXPECTED_DPI_SCALE')
        $savedApp = [Environment]::GetEnvironmentVariable('PARUX_UI_APP_PATH')
        $desktop = [IO.Directory]::CreateDirectory((Join-Path $temp 'desktop-private-test')).FullName
        $desktopApp = Join-Path $desktop 'PaRuX.exe'
        $desktopDll = Join-Path $desktop 'PaRuX.dll'
        try {
            Remove-Item Env:PARUX_BIC06_EXPECTED_DPI_SCALE -ErrorAction SilentlyContinue
            Remove-Item Env:PARUX_UI_APP_PATH -ErrorAction SilentlyContinue
            $missing = (Invoke-Projection -NativeDpiPreflight | ConvertFrom-Json).nativeDpi
            if ($missing.scaleInput -cne 'NOT SET: DIAGNOSTIC ONLY' -or $missing.nativeDpiCases -cne 'BLOCKED' -or
                $missing.artifactSelection -cne 'HARNESS DEFAULT') { throw 'DPI defaults were presented as native acceptance.' }

            $env:PARUX_UI_APP_PATH = $desktopApp
            $env:PARUX_BIC06_EXPECTED_DPI_SCALE = '125'
            [IO.File]::WriteAllText($desktopApp, 'inert executable fixture')
            $partial = (Invoke-Projection -NativeDpiPreflight | ConvertFrom-Json).nativeDpi
            if ($partial.expectedWindowDpi -ne 120 -or $partial.nativeDpiCases -cne 'BLOCKED' -or
                $partial.artifactSelection -cne 'EXPLICIT HARNESS PATH') { throw 'Missing adjacent DLL did not block DPI acceptance.' }
            [IO.File]::WriteAllText($desktopDll, 'inert assembly fixture')

            foreach ($case in @('100:96','125:120','150:144')) {
                $env:PARUX_BIC06_EXPECTED_DPI_SCALE, $dpi = $case -split ':'
                $artifactEvidence = Invoke-Projection -NativeDpiPreflight
                $ready = ($artifactEvidence | ConvertFrom-Json).nativeDpi
                if ($ready.expectedWindowDpi -ne [int]$dpi -or $ready.artifactMetadata -cne 'BOUNDED LOCAL EXE AND DLL METADATA OBSERVED' -or
                    $ready.nativeDpiCases -cne 'NOT RUN' -or $ready.ownedWindowMonitorAndDpi -cne 'NOT RUN' -or
                    $artifactEvidence.Contains($temp) -or $artifactEvidence.Contains('inert assembly fixture')) {
                    throw 'BIC-06 readiness leaked a path or became measured Windows evidence.'
                }
            }

            foreach ($unsupported in @('125%', ' 125', '126', 'private-test-scale')) {
                $env:PARUX_BIC06_EXPECTED_DPI_SCALE = $unsupported
                $wrongScaleJson = Invoke-Projection -NativeDpiPreflight
                $wrongScale = ($wrongScaleJson | ConvertFrom-Json).nativeDpi
                if ($wrongScale.nativeDpiCases -cne 'BLOCKED' -or $null -ne $wrongScale.expectedWindowDpi -or
                    $wrongScaleJson.Contains('private-test-scale')) { throw 'Invalid DPI scale did not fail closed.' }
            }

            $env:PARUX_BIC06_EXPECTED_DPI_SCALE = '125'
            $env:PARUX_TEST_DEFERRED_PATH = $desktopDll
            $env:PARUX_TEST_DEFERRED_ATTRIBUTE = '4194304'
            if ((Invoke-Projection -NativeDpiPreflight | ConvertFrom-Json).nativeDpi.nativeDpiCases -cne 'BLOCKED') {
                throw 'Deferred desktop assembly did not block the DPI prerequisite.'
            }
            [Environment]::SetEnvironmentVariable('PARUX_TEST_DEFERRED_PATH', $previousDeferredPath)
            [Environment]::SetEnvironmentVariable('PARUX_TEST_DEFERRED_ATTRIBUTE', $previousDeferredAttribute)
            $env:PARUX_TEST_NATIVE_AMD64 = 'no'
            if ((Invoke-Projection -NativeDpiPreflight | ConvertFrom-Json).nativeDpi.nativeDpiCases -cne 'BLOCKED') {
                throw 'DPI prerequisites ignored the native x64 host requirement.'
            }
        } finally {
            if ($null -eq $savedScale) { Remove-Item Env:PARUX_BIC06_EXPECTED_DPI_SCALE -ErrorAction SilentlyContinue }
            else { $env:PARUX_BIC06_EXPECTED_DPI_SCALE = $savedScale }
            if ($null -eq $savedApp) { Remove-Item Env:PARUX_UI_APP_PATH -ErrorAction SilentlyContinue }
            else { $env:PARUX_UI_APP_PATH = $savedApp }
            [Environment]::SetEnvironmentVariable('PARUX_TEST_DEFERRED_PATH', $previousDeferredPath)
            [Environment]::SetEnvironmentVariable('PARUX_TEST_DEFERRED_ATTRIBUTE', $previousDeferredAttribute)
            $env:PARUX_TEST_NATIVE_AMD64 = 'yes'
        }

        # These are only source-parity assertions; no native assembly is loaded.
        $harnessRoot = Join-Path $PSScriptRoot '../../tests/PaRuX.UITests/Infrastructure'
        $harness = Get-Content -LiteralPath (Join-Path $harnessRoot 'NativeDpiAcceptance.cs') -Raw
        $harnessPath = Get-Content -LiteralPath (Join-Path $harnessRoot 'Repository.cs') -Raw
        foreach ($expected in @('PARUX_BIC06_EXPECTED_DPI_SCALE', '"100" => 96', '"125" => 120',
            '"150" => 144', '128 * 1024 * 1024', 'Path.ChangeExtension(path, ".dll")')) {
            if (-not $harness.Contains($expected)) { throw 'DPI prerequisite projection drifted from the native harness.' }
        }
        if (-not $harnessPath.Contains('Environment.GetEnvironmentVariable("PARUX_UI_APP_PATH")') -or
            -not $harnessPath.Contains('"src", "PaRuX.App", "bin", "x64", "Debug", "net10.0-windows10.0.19041.0", "win-x64", "PaRuX.exe"')) {
            throw 'DPI preflight artifact selection drifted from the native harness.'
        }

        # Compatible files are present, but only the supported typed pin earns
        # the positive observation. The synthetic host must still never start.
        $manifest = Join-Path $temp 'global.json'
        $validPin = '{"sdk":{"version":"10.0.302","rollForward":"latestPatch","allowPrerelease":false}}'
        [IO.File]::WriteAllText($manifest, $validPin)
        $explicitStable = Invoke-Projection | ConvertFrom-Json
        if ($explicitStable.dotnetSdk.requiredVersion -cne '10.0.302' -or
            $explicitStable.dotnetSdk.observation -cne 'COMPATIBLE SDK FILES OBSERVED' -or
            $explicitStable.dotnetSdk.resolver -cne 'NOT RUN') { throw 'A Boolean stable pin was not observed.' }
        $invalidPins = [ordered]@{
            'wrapped-root' = "[$validPin]"
            'wrapped-sdk' = '{"sdk":[{"version":"10.0.302","rollForward":"latestPatch"}]}'
            'aliased-sdk' = '{"SDK":{"version":"10.0.302","rollForward":"latestPatch"}}'
            'aliased-version' = '{"sdk":{"Version":"10.0.302","rollForward":"latestPatch"}}'
            'newline-version' = '{"sdk":{"version":"10.0.302\n","rollForward":"latestPatch"}}'
            'numeric-prerelease' = $validPin.Replace('false', '0')
            'string-prerelease' = $validPin.Replace('false', '"false"')
            'null-prerelease' = $validPin.Replace('false', 'null')
            'true-prerelease' = $validPin.Replace('false', 'true')
            'aliased-prerelease' = $validPin.Replace('allowPrerelease', 'AllowPrerelease')
            'null-custom-paths' = $validPin.Replace('"allowPrerelease":false', '"paths":null')
        }
        $invalidAccepted = @()
        foreach ($case in $invalidPins.GetEnumerator()) {
            [IO.File]::WriteAllText($manifest, $case.Value)
            $refused = Invoke-Projection | ConvertFrom-Json
            if ($null -ne $refused.dotnetSdk.requiredVersion -or
                $refused.dotnetSdk.observation -cne 'PIN UNAVAILABLE OR UNSUPPORTED' -or
                $refused.dotnetSdk.resolver -cne 'NOT RUN' -or $refused.nativeTests -cne 'NOT RUN') {
                $invalidAccepted += $case.Key
            }
        }
        if ($invalidAccepted.Count -gt 0) {
            throw ('Incompatible SDK pin earned a positive observation: ' + ($invalidAccepted -join ', '))
        }
        [IO.File]::WriteAllText($manifest, $validPin)

        # Independent installations must never be combined into a dual-mode candidate.
        $other = [IO.Directory]::CreateDirectory((Join-Path $temp 'roaming/Playnite')).FullName
        [IO.File]::WriteAllText((Join-Path $other 'Playnite.DesktopApp.exe'), 'inert')
        [IO.File]::WriteAllText((Join-Path $other 'portable.dat'), '')
        $split = Invoke-Projection | ConvertFrom-Json
        if ($split.playniteComponents.desktop -cne 'OBSERVED' -or
            $split.playniteComponents.fullscreen -cne 'OBSERVED' -or
            $split.playniteComponents.portableMarker -cne 'OBSERVED' -or
            $split.playniteComponents.desktopAndFullscreenInSameFolder -cne 'NOT OBSERVED' -or
            $split.playniteComponents.fullscreenAndPortableMarkerInSameFolder -cne 'NOT OBSERVED') {
            throw 'Independent Playnite folders were not distinguished.'
        }
        [IO.File]::WriteAllText((Join-Path $other 'Playnite.FullscreenApp.exe'), 'inert')
        $combinedJson = Invoke-Projection -PlayniteFolder $other
        $combined = $combinedJson | ConvertFrom-Json
        if ($combinedJson.Contains($temp) -or
            $combined.playniteComponents.desktopAndFullscreenInSameFolder -cne 'OBSERVED' -or
            $combined.playniteComponents.fullscreenAndPortableMarkerInSameFolder -cne 'OBSERVED' -or
            $combined.nativeTests -cne 'NOT RUN') {
            throw 'Same-folder observations were missing, disclosed a path, or overstated prerequisites.'
        }

        $inconsistent = @()
        $placeholders = [IO.Directory]::CreateDirectory((Join-Path $temp 'private-test-placeholders')).FullName
        $emptyExe = Join-Path $placeholders 'Playnite.FullscreenApp.exe'
        [IO.File]::WriteAllText($emptyExe, '')
        [IO.File]::WriteAllText((Join-Path $placeholders 'portable.dat'), '')
        $zero = Invoke-Projection -PlayniteFolder $placeholders | ConvertFrom-Json
        if ($zero.playnite -cne 'NOT DETECTED IN EXPLICIT FOLDER' -or
            $zero.playniteComponents.fullscreen -cne 'NOT OBSERVED' -or
            $zero.playniteComponents.portableMarker -cne 'OBSERVED' -or
            $zero.playniteComponents.fullscreenAndPortableMarkerInSameFolder -cne 'NOT OBSERVED') {
            $inconsistent += 'zero-byte-executable'
        }
        [IO.File]::WriteAllText($emptyExe, 'inert')
        $savedPath = [Environment]::GetEnvironmentVariable('PARUX_TEST_DEFERRED_PATH')
        $savedAttr = [Environment]::GetEnvironmentVariable('PARUX_TEST_DEFERRED_ATTRIBUTE')
        try {
            foreach ($deferred in @(0x1000, 0x40000, 0x400000)) {
                $env:PARUX_TEST_DEFERRED_ATTRIBUTE = "$deferred"
                $env:PARUX_TEST_DEFERRED_PATH = $emptyExe
                $leaf = Invoke-Projection -PlayniteFolder $placeholders | ConvertFrom-Json
                if ($leaf.playniteComponents.folder -cne 'OBSERVED LOCAL FOLDER' -or
                    $leaf.playniteComponents.fullscreen -cne 'NOT OBSERVED' -or
                    $leaf.playniteComponents.portableMarker -cne 'OBSERVED') {
                    $inconsistent += "deferred-leaf-$deferred"
                }
                $env:PARUX_TEST_DEFERRED_PATH = $placeholders
                $directoryJson = Invoke-Projection -PlayniteFolder $placeholders
                $directory = $directoryJson | ConvertFrom-Json
                if ($directoryJson -match 'private-test-' -or
                    $directory.playniteComponents.folder -cne 'INVALID OR UNAVAILABLE' -or
                    $directory.playniteComponents.fullscreen -cne 'NOT CHECKED') {
                    $inconsistent += "deferred-directory-$deferred"
                }
            }
        } finally {
            [Environment]::SetEnvironmentVariable('PARUX_TEST_DEFERRED_PATH', $savedPath)
            [Environment]::SetEnvironmentVariable('PARUX_TEST_DEFERRED_ATTRIBUTE', $savedAttr)
        }
        if ($inconsistent.Count -ne 0) {
            throw ('Invalid Playnite readiness observations accepted: ' + ($inconsistent -join ', '))
        }

        $custom = Join-Path $temp 'private-test-[portable]'
        [IO.Directory]::CreateDirectory($custom) | Out-Null
        [IO.File]::WriteAllText((Join-Path $custom 'Playnite.DesktopApp.exe'), 'inert, must never launch')
        [IO.File]::WriteAllText((Join-Path $custom 'portable.dat'), '')
        [IO.Directory]::CreateDirectory((Join-Path $custom 'Playnite.FullscreenApp.exe')) | Out-Null
        $explicitJson = Invoke-Projection -PlayniteFolder $custom
        $explicit = $explicitJson | ConvertFrom-Json
        $missing = Invoke-Projection -PlayniteFolder (Join-Path $temp 'private-test-missing') | ConvertFrom-Json
        $wrongType = Invoke-Projection -PlayniteFolder (Join-Path $custom 'portable.dat') | ConvertFrom-Json
        $relative = Invoke-Projection -PlayniteFolder 'private-test-relative' | ConvertFrom-Json
        $unc = Invoke-Projection -PlayniteFolder '//private-test-example/share' | ConvertFrom-Json
        $empty = Invoke-Projection -PlayniteFolder '' | ConvertFrom-Json
        $existingWithoutPlaynite = Invoke-Projection -PlayniteFolder $temp | ConvertFrom-Json
        if ($explicitJson -match 'private-test-' -or $explicitJson.Contains($temp) -or
            $explicit.nativeTests -cne 'NOT RUN' -or $explicit.playnite -cne 'DETECTED' -or
            $explicit.playniteComponents.folder -cne 'OBSERVED LOCAL FOLDER' -or
            $explicit.playniteComponents.desktop -cne 'OBSERVED' -or
            $explicit.playniteComponents.fullscreen -cne 'NOT OBSERVED' -or
            $explicit.playniteComponents.portableMarker -cne 'OBSERVED' -or
            $existingWithoutPlaynite.playnite -cne 'NOT DETECTED IN EXPLICIT FOLDER') {
            throw 'Explicit folder observation leaked metadata, overstated native checks or confused Playnite components.'
        }
        foreach ($invalid in @($missing, $wrongType, $relative, $unc, $empty)) {
            if ($invalid.playnite -cne 'EXPLICIT FOLDER INVALID OR UNAVAILABLE' -or
                $invalid.playniteComponents.folder -cne 'INVALID OR UNAVAILABLE' -or
                $invalid.playniteComponents.desktop -cne 'NOT CHECKED' -or
                $invalid.playniteComponents.desktopAndFullscreenInSameFolder -cne 'NOT CHECKED' -or
                $invalid.playniteComponents.fullscreenAndPortableMarkerInSameFolder -cne 'NOT CHECKED' -or
                $invalid.nativeTests -cne 'NOT RUN') { throw 'Invalid explicit folder was treated as absence or fell back.' }
        }
        $selectionChecks = 0
        if ($fake.playniteComponents.fullscreenCandidateFolders -eq 1 -and
            $fake.playniteComponents.fullscreenSelection -ceq 'ONE FULLSCREEN FOLDER OBSERVED') {
            $selectionChecks++
        }
        $multipleJson = Invoke-Projection
        $multiple = $multipleJson | ConvertFrom-Json
        if (-not $multipleJson.Contains($temp) -and $multiple.nativeTests -ceq 'NOT RUN' -and
            $multiple.playniteComponents.fullscreenCandidateFolders -eq 2 -and
            $multiple.playniteComponents.fullscreenSelection -ceq 'USE EXPLICIT FOLDER: MULTIPLE FULLSCREEN CANDIDATES') {
            $selectionChecks++
        }
        if ($combined.playniteComponents.fullscreenCandidateFolders -eq 1 -and
            $combined.playniteComponents.fullscreenSelection -ceq 'ONE FULLSCREEN FOLDER OBSERVED' -and
            $combined.playniteComponents.scope -ceq 'EXPLICIT FOLDER') {
            $selectionChecks++
        }
        if ($zero.playniteComponents.fullscreenCandidateFolders -eq 0 -and
            $zero.playniteComponents.fullscreenSelection -ceq 'NO FULLSCREEN FOLDER OBSERVED' -and
            $null -eq $missing.playniteComponents.fullscreenCandidateFolders -and
            $missing.playniteComponents.fullscreenSelection -ceq 'NOT CHECKED') {
            $selectionChecks++
        }
        $savedSearch = [Environment]::GetEnvironmentVariable('PARUX_TEST_PLAYNITE_PATH')
        try {
            $env:PARUX_TEST_PLAYNITE_PATH = @($playnite, "$playnite/", "$playnite/../Playnite", $other, "$other/") -join [IO.Path]::PathSeparator
            $aliases = Invoke-Projection | ConvertFrom-Json
            if ($aliases.playniteComponents.fullscreenCandidateFolders -eq 2 -and
                $aliases.playniteComponents.fullscreenSelection -ceq 'USE EXPLICIT FOLDER: MULTIPLE FULLSCREEN CANDIDATES') {
                $selectionChecks++
            }
            $env:PARUX_TEST_PLAYNITE_PATH = (@($playnite) + @(1..260 | ForEach-Object {
                Join-Path $temp "private-test-extra-$_"
            })) -join [IO.Path]::PathSeparator
            $limitedJson = Invoke-Projection
            $limited = $limitedJson | ConvertFrom-Json
            if (-not $limitedJson.Contains($temp) -and $limited.nativeTests -ceq 'NOT RUN' -and
                $limited.playniteComponents.folder -ceq 'STANDARD INVENTORY LIMIT REACHED' -and
                $limited.playniteComponents.fullscreen -ceq 'NOT CHECKED' -and
                $null -eq $limited.playniteComponents.fullscreenCandidateFolders -and
                $limited.playniteComponents.fullscreenSelection -ceq 'USE EXPLICIT FOLDER: STANDARD INVENTORY LIMIT REACHED') {
                $selectionChecks++
            }
            $picked = Invoke-Projection -PlayniteFolder $other | ConvertFrom-Json
            if ($picked.playniteComponents.fullscreenCandidateFolders -eq 1 -and
                $picked.playniteComponents.fullscreenSelection -ceq 'ONE FULLSCREEN FOLDER OBSERVED') {
                $selectionChecks++
            }
        } finally {
            [Environment]::SetEnvironmentVariable('PARUX_TEST_PLAYNITE_PATH', $savedSearch)
        }
        Write-Host "Fullscreen selection: $selectionChecks/7 fixture checks passed."
        if ($selectionChecks -ne 7) { throw 'Fullscreen selection evidence was missing, ambiguous or overstated.' }

        if ($fake.nativeTests -cne 'NOT RUN' -or $fake.windows.ramGiB -ne 16 -or
            $fake.windows.architecture -cne 'AMD64' -or
            $fake.windows.nativeAmd64Runner -cne 'OBSERVED NATIVE AMD64' -or $fake.playnite -cne 'DETECTED' -or
            ($fake.gpuClasses -join ',') -cne 'Intel,NVIDIA' -or
            $fake.windows.isolatedCleanTestHost -cne 'NOT VERIFIED' -or
            $fake.windows.interactiveDesktop -cne 'NOT VERIFIED' -or
            $fake.windows.uiSmokeSession -cne 'OBSERVED INTERACTIVE SESSION SIGNALS') {
            throw 'Fixture observations were missing, incorrectly classified or overstated.'
        }
    } finally { [Environment]::SetEnvironmentVariable('PARUX_TEST_NATIVE_AMD64', $previousProbe) }
} finally {
    Remove-Item -LiteralPath $temp -Force -Recurse
}
Write-Host 'Prerequisite inventory checks passed (local host + fixtures only).'
