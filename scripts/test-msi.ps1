[CmdletBinding()]
param(
    [string]$CurrentMsi = "",
    [string]$PreviousMsi = "",
    [switch]$DisposableHost,
    [switch]$VerifyRepair,
    [switch]$InspectUpgradePair,
    [switch]$PinsOnly,
    [switch]$PinLifecycleInputs,
    [string]$ExpectedCurrentSha256,
    [string]$ExpectedCurrentSizeBytes,
    [string]$ExpectedPreviousSha256,
    [string]$ExpectedPreviousSizeBytes
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function New-MsiAcceptanceResult {
    [ordered]@{
        status = 'NOT RUN'
        previousInstall = 'NOT RUN'
        cleanInstall = 'NOT RUN'
        upgrade = 'NOT RUN'
        downgradeGuard = 'NOT RUN'
        uninstall = 'NOT RUN'
        statePreservation = 'NOT RUN'
        rebootCheck = 'NOT RUN'
    }
}

function Format-MsiUtc([DateTime]$Instant, [string]$Pattern) {
    if ($Instant.Kind -ne [DateTimeKind]::Utc) { throw 'MSI evidence requires UTC timestamps.' }
    $Instant.ToString($Pattern, [Globalization.CultureInfo]::InvariantCulture)
}

function Complete-MsiRunTime([DateTime]$Started, [DateTime]$Completed) {
    if ($Completed -lt $Started) { throw 'MSI run clock moved backwards; the evidence was not accepted.' }
    Format-MsiUtc $Completed "yyyy-MM-dd'T'HH:mm:ss'Z'"
}

# Bind scoped results to archive bytes. A package path or filename is not evidence
# of the candidate build. This measures identity without reading a signing key.
function Get-MsiHeldInputEvidence([IO.Stream]$Stream) {
    $Stream.Position = 0
    $size = $Stream.Length
    if ($size -le 0) { throw 'MSI input must be nonempty.' }
    $digest = Get-FileHash -InputStream $Stream -Algorithm SHA256 -ErrorAction Stop
    if ($Stream.Length -ne $size -or $Stream.Position -ne $size) {
        throw 'An MSI input changed while measuring its bytes.'
    }
    [ordered]@{
        sizeBytes = [long]$size
        sha256 = $digest.Hash.ToLowerInvariant()
    }
}

function Get-MsiInputEvidence([string]$Path, [switch]$RequireExactLocal) {
    $file = if ($RequireExactLocal) { Get-PlainMsiInspectionFile $Path ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) }
        else { Get-Item -LiteralPath $Path -ErrorAction Stop }
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Use an ordinary local MSI file, not a linked installer.'
    }
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try { Get-MsiHeldInputEvidence $stream } finally { $stream.Dispose() }
}

function Assert-MsiMeasuredInput($Actual, $Expected) {
    if ($Actual.sizeBytes -ne $Expected.sizeBytes -or $Actual.sha256 -cne $Expected.sha256) {
        throw 'An MSI input changed or did not match the reviewed pin during acceptance. Do not use this run as candidate evidence.'
    }
}

function Assert-MsiInputEvidence([string]$Path, $Expected) {
    $exactLocal = $Expected -is [Collections.IDictionary] -and $Expected.Contains('requireExactLocal')
    Assert-MsiMeasuredInput (Get-MsiInputEvidence $Path -RequireExactLocal:$exactLocal) $Expected
}

function ConvertTo-MsiProductVersion([string]$Value) {
    if ($Value -cnotmatch '\A[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}\z') {
        throw 'Expected an exact three-part MSI ProductVersion.'
    }
    $version = [version]::Parse($Value)
    if ($version.Major -gt 255 -or $version.Minor -gt 255 -or $version.Build -gt 65535) {
        throw 'MSI ProductVersion field exceeds the Windows Installer limit.'
    }
    return $version
}

function Assert-MsiUpgradePair([string[]]$Current, [string[]]$Previous) {
    if ($Current.Count -ne 2 -or $Previous.Count -ne 2) {
        throw 'MSI ProductVersion or UpgradeCode was not read.'
    }
    $newVersion = ConvertTo-MsiProductVersion $Current[0]
    $oldVersion = ConvertTo-MsiProductVersion $Previous[0]
    $currentCode = [Guid]::Empty
    $previousCode = [Guid]::Empty
    if (-not [Guid]::TryParseExact($Current[1], 'B', [ref]$currentCode) -or
        -not [Guid]::TryParseExact($Previous[1], 'B', [ref]$previousCode) -or
        $currentCode -eq [Guid]::Empty -or $currentCode -ne $previousCode) {
        throw 'The candidate and baseline MSI must have the same valid UpgradeCode.'
    }
    if ($newVersion -le $oldVersion) {
        throw "The candidate MSI ProductVersion ($newVersion) must be newer than the baseline ($oldVersion). Use a separate diagnostic for same-version installs."
    }
    return [ordered]@{
        currentProductVersion = $newVersion.ToString()
        previousProductVersion = $oldVersion.ToString()
        upgradeCode = $currentCode.ToString('B')
    }
}

function Test-MsiDowngradeEvidence([int]$ExitCode, [string]$LogPath) {
    if ($ExitCode -notin @(1603, 1638) -or -not (Test-Path -LiteralPath $LogPath -PathType Leaf)) {
        return $false
    }
    # Match the authored WiX MajorUpgrade error, not any unrelated MSI failure.
    return $null -ne (Select-String -LiteralPath $LogPath -SimpleMatch 'A newer version of PaRuX is already installed.' |
        Select-Object -First 1)
}

function Read-MsiInspectionPin([string]$Sha256, [string]$SizeBytes) {
    # Textual input avoids rounding fractional CLI arguments during binding.
    if ($Sha256 -cnotmatch '\A[0-9a-f]{64}\z' -or $SizeBytes -cnotmatch '\A[1-9][0-9]{0,10}\z') {
        return $null
    }
    [long]$length = $SizeBytes
    if ($length -gt 32GB) { return $null }
    return @{ sizeBytes = $length; sha256 = $Sha256 }
}

function Resolve-MsiLifecyclePins([bool]$Enabled, [bool]$HasPrevious, [bool]$PinsOnly, $Parameters) {
    $pinNames = @('ExpectedCurrentSha256', 'ExpectedCurrentSizeBytes', 'ExpectedPreviousSha256', 'ExpectedPreviousSizeBytes')
    if ($PinsOnly -or $Parameters.ContainsKey('PinsOnly')) {
        throw 'MSI PinsOnly requires the explicit read-only mode.'
    }
    if (-not $Enabled) {
        if (@($pinNames | Where-Object { $Parameters.ContainsKey($_) }).Count -ne 0) {
            throw 'Lifecycle pins require explicit PinLifecycleInputs.'
        }
        return $null
    }

    $candidate = Read-MsiInspectionPin $Parameters['ExpectedCurrentSha256'] $Parameters['ExpectedCurrentSizeBytes']
    if ($null -eq $candidate) { throw 'A reviewed current MSI SHA-256 and length are required.' }
    $previous = $null
    if ($HasPrevious) {
        $previous = Read-MsiInspectionPin $Parameters['ExpectedPreviousSha256'] $Parameters['ExpectedPreviousSizeBytes']
        if ($null -eq $previous -or $previous.sha256 -ceq $candidate.sha256) {
            throw 'A distinct reviewed previous MSI SHA-256 and length are required for upgrade.'
        }
        $previous.requireExactLocal = $true
    } elseif ($Parameters.ContainsKey('ExpectedPreviousSha256') -or $Parameters.ContainsKey('ExpectedPreviousSizeBytes')) {
        throw 'A clean lifecycle run cannot consume previous MSI pins.'
    }
    $candidate.requireExactLocal = $true
    return @{ current = $candidate; previous = $previous }
}

function Get-PlainMsiInspectionFile([string]$Path, [bool]$Windows) {
    if ($Path -match '(?:^|[\\/])\.{1,2}(?:[\\/]|$)' -or (-not $Windows -and $Path.Contains([char]92))) {
        throw 'An exact local MSI path is required.'
    }
    $file = Get-PaRuXPlainCorporatePath $Path $false $Windows
    if ($file.Extension -ine '.msi') { throw 'An exact local MSI file is required.' }
    return $file
}

function Assert-MsiInspectionInputsUnchanged([string[]]$Paths, $Files, $Streams, [bool]$Windows) {
    for ($i = 0; $i -lt 2; $i++) {
        $fresh = Get-PlainMsiInspectionFile $Paths[$i] $Windows
        $expected = $Files[$i]
        if ($fresh.FullName -cne $expected.FullName -or $fresh.Length -ne $expected.Length -or
            $fresh.LastWriteTimeUtc -ne $expected.LastWriteTimeUtc -or $fresh.CreationTimeUtc -ne $expected.CreationTimeUtc -or
            $Streams[$i].Length -ne $expected.Length) {
            throw 'An MSI input changed during inspection.'
        }
    }
}

function Invoke-MsiPinnedPairInspection([string[]]$Paths, $Pins, [bool]$Windows, $Report, [scriptblock]$ReadProperties,
    [switch]$CaptureLifecycleBindings, [switch]$VerifyProductRegistration) {
    $files = @(
        (Get-PlainMsiInspectionFile $Paths[0] $Windows),
        (Get-PlainMsiInspectionFile $Paths[1] $Windows)
    )
    $comparison = if ($Windows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if ([string]::Equals($files[0].FullName, $files[1].FullName, $comparison)) {
        throw 'The candidate and baseline must be distinct files.'
    }

    $streams = [Collections.Generic.List[IO.FileStream]]::new()
    $observed = [Collections.Generic.List[object]]::new()
    $Report.pinValidation = 'FAIL'
    try {
        for ($i = 0; $i -lt 2; $i++) {
            if ($files[$i].Length -ne $Pins[$i].sizeBytes) { throw 'Pinned MSI length does not match.' }
            $stream = [IO.File]::Open($files[$i].FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            $streams.Add($stream)
            if ($stream.Length -ne $Pins[$i].sizeBytes) { throw 'Pinned MSI length does not match held input.' }
            $identity = Get-MsiHeldInputEvidence $stream
            if ($identity.sizeBytes -ne $Pins[$i].sizeBytes -or $identity.sha256 -cne $Pins[$i].sha256) {
                throw 'Pinned MSI bytes do not match.'
            }
            $observed.Add($identity)
        }
        Assert-MsiInspectionInputsUnchanged $Paths $files $streams $Windows
        $Report.pinValidation = 'PASS'
        if ($null -ne $ReadProperties) {
            $Report.upgradePairValidation = 'FAIL'
            # The existing Windows reader opens only the Property table, not a
            # product session. Keep both read-sharing leases across the calls.
            try {
                $currentProperties = & $ReadProperties $files[0].FullName
                $previousProperties = & $ReadProperties $files[1].FullName
                if ($VerifyProductRegistration) {
                    $codes = Get-MsiLifecycleProductCodes $currentProperties $previousProperties
                    if ($null -eq $codes.previous) { throw 'The exact baseline ProductCode was not read.' }
                    $pair = Assert-MsiUpgradePair $currentProperties[0..1] $previousProperties[0..1]
                } else {
                    $pair = Assert-MsiUpgradePair $currentProperties $previousProperties
                }
            } finally {
                $Report.pinValidation = 'FAIL'
                Assert-MsiInspectionInputsUnchanged $Paths $files $streams $Windows
                $Report.pinValidation = 'PASS'
            }
            $Report.versions = [ordered]@{
                candidate = $pair.currentProductVersion; baseline = $pair.previousProductVersion
            }
            $Report.upgradePairValidation = 'PASS'
            if ($CaptureLifecycleBindings) {
                $Report.bindings = @{ current = $observed[0]; previous = $observed[1]; upgradePair = $pair }
                if ($VerifyProductRegistration) { $Report.bindings.productCodes = $codes }
            }
        }
    } finally {
        foreach ($stream in $streams) { $stream.Dispose() }
    }
}

function Read-MsiMetadataOnly([string]$Path, [switch]$IncludeProductCode) {
    if (-not ('PaRuX.Validation.MsiReadOnlyProperties' -as [type])) {
        $validationRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/validation-runs'
        Add-Type -Path (Join-Path $validationRoot 'msi-readonly-properties.cs')
    }
    if ($IncludeProductCode) { [PaRuX.Validation.MsiReadOnlyProperties]::ReadWithProductCode($Path) }
    else { [PaRuX.Validation.MsiReadOnlyProperties]::Read($Path) }
}

function Get-MsiLifecycleProductCodes([string[]]$Current, [string[]]$Previous) {
    $codes = [ordered]@{ current = $null; previous = $null }
    foreach ($role in @('current', 'previous')) {
        $properties = if ($role -ceq 'current') { $Current } else { $Previous }
        if ($role -ceq 'previous' -and ($null -eq $properties -or $properties.Count -eq 0)) { continue }
        $code = [guid]::Empty
        if ($null -eq $properties -or $properties.Count -ne 3 -or $properties[2].Length -ne 38 -or
            -not [guid]::TryParseExact($properties[2], 'B', [ref]$code) -or $code -eq [guid]::Empty) {
            throw 'The exact MSI must contain one ordinary nonzero ProductCode.'
        }
        $codes[$role] = $code.ToString('B')
    }
    if ($codes.current -ceq $codes.previous) { throw 'A major upgrade must observe distinct MSI ProductCodes.' }
    return $codes
}

function Read-MsiLifecycleArtifactMetadata([string]$Path, [bool]$Windows, $Pin, [scriptblock]$ReadProperties) {
    $file = if ($null -ne $Pin) { Get-PlainMsiInspectionFile $Path $Windows }
        else { Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
    if ($file -isnot [IO.FileInfo] -or -not (Test-MsiAvailablePayloadMetadata $file.Attributes)) {
        throw 'Use an ordinary available MSI file for lifecycle metadata.'
    }
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $inputEvidence = Get-MsiHeldInputEvidence $stream
        if ($null -ne $Pin) { Assert-MsiMeasuredInput $inputEvidence $Pin }
        $properties = & $ReadProperties $file.FullName
        $after = Get-Item -LiteralPath $file.FullName -Force -ErrorAction Stop
        if ($after -isnot [IO.FileInfo] -or -not (Test-MsiAvailablePayloadMetadata $after.Attributes) -or
            $after.Length -ne $inputEvidence.sizeBytes -or $stream.Length -ne $inputEvidence.sizeBytes -or
            $after.CreationTimeUtc -ne $file.CreationTimeUtc -or $after.LastWriteTimeUtc -ne $file.LastWriteTimeUtc) {
            throw 'An MSI lifecycle metadata input changed during inspection.'
        }
        return @{ input = $inputEvidence; properties = $properties }
    } finally { $stream.Dispose() }
}

function Read-MsiLifecyclePreflight([string]$Current, [string]$Previous, $LifecyclePins, [bool]$Windows,
    [scriptblock]$ReadProperties, [switch]$VerifyProductRegistration) {
    $hasPrevious = -not [string]::IsNullOrWhiteSpace($Previous)
    if ($hasPrevious -and $null -ne $LifecyclePins) {
        # The same two FileShare.Read handles must span byte pinning and
        # both properties. Do not mix receipts from different file visits.
        $held = [ordered]@{ pinValidation = 'BLOCKED'; upgradePairValidation = 'NOT RUN'; bindings = $null }
        Invoke-MsiPinnedPairInspection @($Current, $Previous) @($LifecyclePins.current, $LifecyclePins.previous) `
            $Windows $held $ReadProperties -CaptureLifecycleBindings -VerifyProductRegistration:$VerifyProductRegistration
        if ($held.pinValidation -cne 'PASS' -or $held.upgradePairValidation -cne 'PASS' -or $null -eq $held.bindings) {
            throw 'The exact pinned MSI upgrade metadata could not be verified.'
        }
        return $held.bindings
    }

    if ($VerifyProductRegistration) {
        $pin = if ($null -ne $LifecyclePins) { $LifecyclePins.current }
        $candidate = Read-MsiLifecycleArtifactMetadata $Current $Windows $pin $ReadProperties
        $baseline = if ($hasPrevious) { Read-MsiLifecycleArtifactMetadata $Previous $Windows $null $ReadProperties }
        $previousProperties = if ($null -ne $baseline) { $baseline.properties }
        $codes = Get-MsiLifecycleProductCodes $candidate.properties $previousProperties
        if ($hasPrevious -and $null -eq $codes.previous) { throw 'The exact baseline ProductCode was not read.' }
        return @{
            current = $candidate.input
            previous = if ($null -ne $baseline) { $baseline.input }
            upgradePair = if ($null -ne $baseline) { Assert-MsiUpgradePair $candidate.properties[0..1] $previousProperties[0..1] }
            productCodes = $codes
        }
    }

    $currentInput = Get-MsiInputEvidence $Current -RequireExactLocal:($null -ne $LifecyclePins)
    if ($null -ne $LifecyclePins) { Assert-MsiMeasuredInput $currentInput $LifecyclePins.current }
    if ($hasPrevious) {
        $previousInput = Get-MsiInputEvidence $Previous
        $upgradePair = Assert-MsiUpgradePair (& $ReadProperties $Current) (& $ReadProperties $Previous)
    } else {
        $previousInput = $null
        $upgradePair = $null
    }
    return @{ current = $currentInput; previous = $previousInput; upgradePair = $upgradePair }
}

# Only status 5 (DEFAULT) proves installed for this observer, and -1
# (UNKNOWN) proves no registered/advertised instance in this observation.
# ABSENT can mean a different user, and ADVERTISED is not absence.
function Assert-MsiRegistrationStage($Evidence, $ProductCodes,
    [ValidateSet('initial', 'previousInstall', 'cleanInstall', 'upgrade', 'downgradeGuard', 'repair', 'uninstall')][string]$Stage,
    [scriptblock]$ReadState) {
    $Evidence.stages[$Stage] = 'UNCONFIRMED'
    $candidateExpected = if ($Stage -cin @('cleanInstall', 'upgrade', 'downgradeGuard', 'repair')) { 5 } else { -1 }
    $baselineExpected = if ($Stage -ceq 'previousInstall') { 5 } else { -1 }
    if (($Stage -cin @('previousInstall', 'upgrade', 'downgradeGuard') -and $null -eq $ProductCodes.previous) -or
        ($Stage -ceq 'cleanInstall' -and $null -ne $ProductCodes.previous) -or
        [string]::IsNullOrWhiteSpace($ProductCodes.current) -or $ProductCodes.current -ceq $ProductCodes.previous) {
        throw 'The registration stage does not match the reviewed MSI scope.'
    }
    $candidate = & $ReadState $ProductCodes.current
    $baseline = if ($null -ne $ProductCodes.previous) { & $ReadState $ProductCodes.previous }
    if ($candidate -isnot [int] -or $candidate -notin @(-1, 5) -or
        ($null -ne $ProductCodes.previous -and ($baseline -isnot [int] -or $baseline -notin @(-1, 5)))) {
        throw "Exact MSI ProductCode registration is unconfirmed at stage: $Stage."
    }
    if ($candidate -ne $candidateExpected -or ($null -ne $ProductCodes.previous -and $baseline -ne $baselineExpected)) {
        $Evidence.stages[$Stage] = 'FAIL'
        throw "Exact MSI ProductCode registration is unexpected at stage: $Stage."
    }
    $Evidence.stages[$Stage] = 'PASS'
}

$inspectionParameters = @('PinsOnly', 'ExpectedCurrentSha256', 'ExpectedCurrentSizeBytes',
    'ExpectedPreviousSha256', 'ExpectedPreviousSizeBytes')
if ($InspectUpgradePair) {
    $report = [ordered]@{
        schemaVersion = 1; scope = 'MSI input inspection only'; pinValidation = 'BLOCKED'; upgradePairValidation = 'NOT RUN'
        install = 'NOT RUN'; signing = 'NOT RUN'; releaseReadiness = 'NOT EVALUATED'; reason = $null
    }
    $allowed = @('InspectUpgradePair', 'CurrentMsi', 'PreviousMsi') + $inspectionParameters
    $candidatePin = Read-MsiInspectionPin $ExpectedCurrentSha256 $ExpectedCurrentSizeBytes
    $baselinePin = Read-MsiInspectionPin $ExpectedPreviousSha256 $ExpectedPreviousSizeBytes
    if (@($PSBoundParameters.Keys | Where-Object { $_ -notin $allowed }).Count -ne 0 -or
        [string]::IsNullOrWhiteSpace($CurrentMsi) -or [string]::IsNullOrWhiteSpace($PreviousMsi) -or
        $null -eq $candidatePin -or $null -eq $baselinePin -or $candidatePin.sha256 -ceq $baselinePin.sha256) {
        $report.reason = 'distinct_pinned_pair_required_without_runtime_options'
        $report | ConvertTo-Json -Compress
        exit 1
    }
    try {
        $validationRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/validation-runs'
        . (Join-Path $validationRoot 'corporate-local-package-path.ps1')
        $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
        $reader = $null
        if (-not $PinsOnly -and $windows) {
            . (Join-Path $validationRoot 'require-native-windows-amd64.ps1')
            Assert-PaRuXNativeWindowsAmd64
            $reader = { Read-MsiMetadataOnly ([string]$args[0]) }
        }
        Invoke-MsiPinnedPairInspection @($CurrentMsi, $PreviousMsi) @($candidatePin, $baselinePin) $windows $report $reader
        if (-not $PinsOnly -and -not $windows) {
            $report.upgradePairValidation = 'BLOCKED'
            $report.reason = 'read_only_native_windows_properties_required'
        }
    } catch { $report.reason = 'local_input_or_read_only_compatibility_not_verified' }
    $report | ConvertTo-Json -Compress
    if ($report.pinValidation -cne 'PASS' -or (!$PinsOnly -and $report.upgradePairValidation -cne 'PASS')) { exit 1 }
    return
}
if ([string]::IsNullOrWhiteSpace($CurrentMsi)) { throw 'An explicit current MSI is required.' }
$hasPrevious = -not [string]::IsNullOrWhiteSpace($PreviousMsi)
$lifecyclePins = Resolve-MsiLifecyclePins ([bool]$PinLifecycleInputs) $hasPrevious ([bool]$PinsOnly) $PSBoundParameters

. (Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/validation-runs/require-native-windows-amd64.ps1')
Assert-PaRuXNativeWindowsAmd64
if (-not $DisposableHost) { throw "Use a clean disposable Windows VM or test machine and explicitly pass -DisposableHost." }

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this acceptance harness from an elevated PowerShell. The PaRuX MSI is per-machine."
}

$repoRoot = Split-Path -Parent $PSScriptRoot
if ($PinLifecycleInputs) {
    . (Join-Path $repoRoot 'tools/validation-runs/corporate-local-package-path.ps1')
    $CurrentMsi = (Get-PlainMsiInspectionFile $CurrentMsi $true).FullName
    if ($hasPrevious) {
        $PreviousMsi = (Get-PlainMsiInspectionFile $PreviousMsi $true).FullName
        if ([string]::Equals($CurrentMsi, $PreviousMsi, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The candidate and baseline must be distinct files.'
        }
    }
} else {
    $CurrentMsi = [IO.Path]::GetFullPath($CurrentMsi)
    if (-not (Test-Path -LiteralPath $CurrentMsi -PathType Leaf)) { throw "Current MSI not found: $CurrentMsi" }
    if ([IO.Path]::GetExtension($CurrentMsi) -ne ".msi") { throw "CurrentMsi must be an .msi file." }

    if ($hasPrevious) {
        $PreviousMsi = [IO.Path]::GetFullPath($PreviousMsi)
        if (-not (Test-Path -LiteralPath $PreviousMsi -PathType Leaf)) { throw "Previous MSI not found: $PreviousMsi" }
        if ([IO.Path]::GetExtension($PreviousMsi) -ne ".msi") { throw "PreviousMsi must be an .msi file." }
    }
}

$preflight = Read-MsiLifecyclePreflight $CurrentMsi $PreviousMsi $lifecyclePins $true {
    Read-MsiMetadataOnly ([string]$args[0]) -IncludeProductCode
} -VerifyProductRegistration
$currentInput = $preflight.current
$previousInput = $preflight.previous
$upgradePair = $preflight.upgradePair
$currentBound = if ($PinLifecycleInputs) { $lifecyclePins.current } else { $currentInput }
$previousBound = if ($PinLifecycleInputs) { $lifecyclePins.previous } else { $previousInput }
$acceptanceRoot = Join-Path $repoRoot "artifacts\installer\acceptance"
$runStarted = [DateTime]::UtcNow
$runId = (Format-MsiUtc $runStarted "yyyyMMdd'T'HHmmss'Z'") + '-' + [Guid]::NewGuid().ToString('N')
$logRoot = Join-Path $acceptanceRoot $runId

$programFiles64 = if (-not [string]::IsNullOrWhiteSpace($env:ProgramW6432)) {
    $env:ProgramW6432
} else {
    [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
}
$installDir = Join-Path $programFiles64 "PaRuX"
$appExe = Join-Path $installDir "PaRuX.exe"
$serverExe = Join-Path $installDir "PaRuX.Server\PaRuX.Server.exe"
$serverDll = Join-Path $installDir "PaRuX.Server\PaRuX.Server.dll"
$cliExe = Join-Path $installDir "Cli\parux.exe"
$updateHelperExe = Join-Path $installDir "UpdateHelper\PaRuX.UpdateHelper.exe"
$cliPath = Join-Path $installDir "Cli"
$licenseFile = Join-Path $installDir "LICENSE.txt"
$noticesFile = Join-Path $installDir "THIRD_PARTY_NOTICES.md"
$cudaNoticeFile = Join-Path $installDir "NVIDIA_CUDA_NOTICE.txt"
$cudaBaselineDir = Join-Path $installDir "PaRuX.Server\runtime-baseline\llama.cpp-b13035-cuda13.5"
$cudaBaselineFiles = @(
    (Join-Path $cudaBaselineDir "llama-server.exe"),
    (Join-Path $cudaBaselineDir "cudart64_13.dll"),
    (Join-Path $cudaBaselineDir "cublas64_13.dll"),
    (Join-Path $cudaBaselineDir "cublasLt64_13.dll")
)
$startMenuShortcut = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\PaRuX\PaRuX.lnk"
$systemEnvironmentKey = "HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment"

# This test deliberately installs and uninstalls a machine-wide product; never run it over a
# prior PaRuX instance. Avoid Win32_Product, which can run MSI consistency/repair actions.
if ((Test-Path -LiteralPath $installDir) -or
    (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Ruba94-cyber\PaRuX') -or
    (Test-Path -LiteralPath 'HKLM:\SOFTWARE\WOW6432Node\Ruba94-cyber\PaRuX') -or
    (Test-Path -LiteralPath $startMenuShortcut)) {
    throw 'Existing PaRuX install markers detected. Use a fresh disposable machine.'
}
$registration = [ordered]@{
    scope = 'reviewed ProductCodes in the current Windows Installer observation'
    stages = [ordered]@{
        initial = 'NOT RUN'; previousInstall = 'NOT RUN'; cleanInstall = 'NOT RUN'; upgrade = 'NOT RUN'
        downgradeGuard = 'NOT RUN'; repair = 'NOT RUN'; uninstall = 'NOT RUN'
    }
}
$readProductState = { [PaRuX.Validation.MsiReadOnlyProperties]::QueryProductState([string]$args[0]) }
Assert-MsiRegistrationStage $registration $preflight.productCodes 'initial' $readProductState
New-Item -ItemType Directory -Path $logRoot | Out-Null
$msiResult = New-MsiAcceptanceResult
$msiResult.productRegistration = $registration
$repairProbe = $null

# The application still uses the legacy LOCALAPPDATA root for backward compatibility. MSI must
# never own or remove it; a future state-root migration is a separate Server migration, not installer cleanup.
$stateTestRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) "PaRuX\_msi-acceptance"
$sentinel = Join-Path $stateTestRoot ("sentinel-" + [Guid]::NewGuid().ToString("N") + ".txt")
New-Item -ItemType Directory -Path $stateTestRoot -Force | Out-Null
$sentinelValue = "PaRuX MSI state-preservation sentinel " + [Guid]::NewGuid().ToString("N")
Set-Content -LiteralPath $sentinel -Value $sentinelValue -Encoding UTF8

function Invoke-Msi([string]$Arguments, [string]$Name, [bool]$ExpectSuccess = $true) {
    $log = Join-Path $logRoot ($Name + ".log")
    $fullArguments = $Arguments + " /norestart /l*v `"$log`""
    Write-Host "msiexec $fullArguments"
    $process = Start-Process -FilePath "msiexec.exe" -ArgumentList $fullArguments -Wait -PassThru
    # 3010 means a restart is required to complete the operation; 1641
    # means a restart was initiated. This harness cannot verify post-boot state.
    if ($process.ExitCode -in @(1641, 3010)) {
        $msiResult.rebootCheck = 'FAIL'
        throw "$Name returned MSI exit code $($process.ExitCode) indicating a restart. This lane cannot verify post-restart state. See $log"
    }
    if ($ExpectSuccess -and $process.ExitCode -ne 0) {
        throw "$Name failed with MSI exit code $($process.ExitCode). See $log"
    }
    if (-not $ExpectSuccess -and $process.ExitCode -eq 0) {
        throw "$Name unexpectedly succeeded; the downgrade guard did not hold. See $log"
    }
    return $process.ExitCode
}

function Invoke-CheckedMsi(
    [string]$Path, $Expected, [ValidateSet('/i', '/x', '/fp')][string]$Operation,
    [string]$Name, [bool]$ExpectSuccess = $true
) {
    # Catch ordinary replacement between lifecycle steps. This is a point-in-time
    # check, not a held Windows Installer handle or an attestation of the host.
    Assert-MsiInputEvidence $Path $Expected
    return Invoke-Msi "$Operation `"$Path`" /qn" $Name $ExpectSuccess
}

function Assert-Sentinel {
    if (-not (Test-Path -LiteralPath $sentinel -PathType Leaf)) {
        throw "MSI operation removed mutable PaRuX LOCALAPPDATA state: sentinel is missing."
    }
    $actual = (Get-Content -LiteralPath $sentinel -Raw).Trim()
    if ($actual -ne $sentinelValue) {
        throw "MSI operation modified mutable PaRuX LOCALAPPDATA state: sentinel content changed."
    }
}

function Get-SystemPathParts {
    $raw = (Get-ItemProperty -LiteralPath $systemEnvironmentKey -Name Path -ErrorAction Stop).Path
    return @($raw -split ';' | ForEach-Object { $_.Trim().TrimEnd('\') } | Where-Object { $_ })
}

function Assert-CliPathInstalled {
    $wanted = $cliPath.TrimEnd('\')
    if (-not (Get-SystemPathParts | Where-Object { $_ -ieq $wanted })) {
        throw "PaRuX CLI folder is not registered in the machine PATH: $cliPath"
    }
}

function Assert-CliPathRemoved {
    $wanted = $cliPath.TrimEnd('\')
    if (Get-SystemPathParts | Where-Object { $_ -ieq $wanted }) {
        throw "PaRuX CLI folder remains in the machine PATH after uninstall: $cliPath"
    }
}

# One list of the exact owned payload slots this harness observes. Keep user-owned
# directories out of it: uninstall need not remove their contents or the directory.
function Get-MsiObservedPayload {
    @(
        @{ Path = $appExe; Label = "desktop executable" },
        @{ Path = $serverExe; Label = "Server executable" },
        @{ Path = $serverDll; Label = "Server assembly" },
        @{ Path = $cliExe; Label = "CLI executable" },
        @{ Path = $licenseFile; Label = "license" },
        @{ Path = $noticesFile; Label = "third-party notices" },
        @{ Path = $cudaNoticeFile; Label = "NVIDIA CUDA notice" },
        @{ Path = $startMenuShortcut; Label = "machine Start Menu shortcut" },
        @{ Path = $updateHelperExe; Label = "protected Update Helper executable"; LegacyOptional = $true }
    )
    foreach ($path in $cudaBaselineFiles) {
        @{ Path = $path; Label = "bundled CUDA 13.5 baseline payload" }
    }
}

function Test-MsiAvailablePayloadMetadata([int]$Attributes) {
    # The recall flags can exist even when Windows does not report ReparsePoint.
    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor [IO.FileAttributes]::Device -bor 0x00440000
    return ($Attributes -band $unavailable) -eq 0
}

function Assert-OrdinaryMsiPayloadParents([string]$Path) {
    $ancestors = [Collections.Generic.Stack[string]]::new()
    for ($directory = [IO.Directory]::GetParent($Path); $null -ne $directory; $directory = $directory.Parent) {
        $ancestors.Push($directory.FullName)
    }
    # An unavailable ancestor cannot authorize even a metadata read of its children.
    foreach ($ancestor in $ancestors) {
        $entry = Get-Item -LiteralPath $ancestor -Force -ErrorAction Stop
        if ($entry -isnot [IO.DirectoryInfo] -or -not (Test-MsiAvailablePayloadMetadata $entry.Attributes)) {
            throw 'The observed MSI payload must have ordinary available parent directories.'
        }
    }
}

function Assert-Installed([bool]$RequireUpdateHelper = $true) {
    foreach ($item in (Get-MsiObservedPayload)) {
        if (-not $RequireUpdateHelper -and $item['LegacyOptional']) { continue }
        # Existence alone admits empty files and linked/deferred leaves.
        # Observe metadata only; this does not authenticate or launch the payload.
        Assert-OrdinaryMsiPayloadParents $item.Path
        $file = Get-Item -LiteralPath $item.Path -Force -ErrorAction SilentlyContinue
        if ($file -isnot [IO.FileInfo] -or -not (Test-MsiAvailablePayloadMetadata $file.Attributes) -or $file.Length -le 0) {
            throw "PaRuX $($item.Label) was not observed as a nonempty ordinary file after install: $($item.Path)"
        }
    }
    Assert-CliPathInstalled
    Assert-Sentinel
}

function Invoke-MsiMissingCliRepair([string]$Path, $Expected, [string]$ProbeFile) {
    # Called only by the explicitly opted-in, clean disposable lifecycle run.
    # Touch only the MSI-owned CLI executable; never touch actual user state.
    Assert-MsiInputEvidence $Path $Expected
    Assert-Installed
    Assert-OrdinaryMsiPayloadParents $ProbeFile
    $before = Get-MsiInputEvidence $ProbeFile
    Remove-Item -LiteralPath $ProbeFile -ErrorAction Stop
    if (Test-Path -LiteralPath $ProbeFile) { throw 'The MSI repair probe file was not absent before repair.' }

    # /fp reinstalls missing files from the installed product. Supplying the
    # already measured candidate package selects that product, not a filename alias.
    Invoke-CheckedMsi $Path $Expected /fp '03a-repair-missing-cli' | Out-Null
    Assert-OrdinaryMsiPayloadParents $ProbeFile
    if (-not (Test-Path -LiteralPath $ProbeFile -PathType Leaf)) {
        throw 'MSI repair did not restore the missing installed CLI.'
    }
    $restored = Get-MsiInputEvidence $ProbeFile
    if ($restored.sizeBytes -ne $before.sizeBytes -or $restored.sha256 -cne $before.sha256) {
        throw 'MSI repair did not restore the installed CLI bytes.'
    }
    Assert-MsiInputEvidence $Path $Expected
    Assert-Installed
    return [pscustomobject]@{ Before = $before; Restored = $restored }
}

function New-MsiRepairObservation([string]$SummaryFile, $Lifecycle, $Restored) {
    # Separately scoped observation of the exact written summary, not a
    # lifecycle gate or release collector verdict.
    $before = $Lifecycle.repairBeforeFile
    $exactRestoration = $null -ne $before -and $null -ne $Restored -and
        $before.sizeBytes -gt 0 -and $before.sha256 -cmatch '^[0-9a-f]{64}$' -and
        $Restored.sizeBytes -eq $before.sizeBytes -and $Restored.sha256 -ceq $before.sha256
    [ordered]@{
        observationVersion = 2
        lifecycleReport = Get-MsiInputEvidence $SummaryFile
        status = if ($Lifecycle.status -ceq 'PASS' -and $exactRestoration) { 'PASS' } else { 'FAIL' }
        runId = $Lifecycle.runId
        candidateInput = $Lifecycle.currentInput
        probe = 'missing-installed-cli'
        restoredFile = $Restored
    }
}

function Assert-Uninstalled {
    foreach ($item in (Get-MsiObservedPayload)) {
        # Absence means the slot is absent, not merely that the same name is no
        # longer a leaf. Neither this check nor the list removes anything.
        if (Test-Path -LiteralPath $item.Path) {
            throw "MSI-owned PaRuX path remains after uninstall: $($item.Path)"
        }
    }
    Assert-CliPathRemoved
    Assert-Sentinel
}

try {
    $msiResult.status = 'FAIL'
    $msiResult.evidenceVersion = 5
    $msiResult.runId = $runId
    $msiResult.startedUtc = Format-MsiUtc $runStarted "yyyy-MM-dd'T'HH:mm:ss'Z'"
    $msiResult.completedUtc = $null
    $msiResult.scope = if ($hasPrevious) { 'upgrade-downgrade-and-uninstall' } else { 'clean-install-and-uninstall' }
    $msiResult.currentInput = $currentInput
    $msiResult.previousInput = $previousInput
    $msiResult.upgradePair = $upgradePair
    $msiResult.inputRecheck = 'NOT RUN'
    $msiResult.statePreservation = 'UNCONFIRMED'
    if ($hasPrevious) {
        $msiResult.previousInstall = 'FAIL'
        Write-Host "=== Install previous MSI ==="
        Invoke-CheckedMsi $PreviousMsi $previousBound /i "01-install-previous" | Out-Null
        # Older accepted MSI baselines may predate the protected Update Helper.
        Assert-Installed $false
        Assert-MsiRegistrationStage $registration $preflight.productCodes 'previousInstall' $readProductState
        $msiResult.previousInstall = 'PASS'

        $msiResult.upgrade = 'FAIL'
        Write-Host "=== Major upgrade to current MSI ==="
        Invoke-CheckedMsi $CurrentMsi $currentBound /i "02-major-upgrade" | Out-Null
        Assert-Installed
        Assert-MsiRegistrationStage $registration $preflight.productCodes 'upgrade' $readProductState

        $msiResult.upgrade = 'PASS'
        $msiResult.downgradeGuard = 'FAIL'
        Write-Host "=== Prove downgrade is blocked ==="
        $downgradeCode = Invoke-CheckedMsi $PreviousMsi $previousBound /i "03-downgrade-must-fail" $false
        if (-not (Test-MsiDowngradeEvidence $downgradeCode (Join-Path $logRoot '03-downgrade-must-fail.log'))) {
            throw 'The downgrade command failed without evidence that PaRuX rejected the older version.'
        }
        Write-Host "Downgrade correctly failed with MSI exit code $downgradeCode."
        Assert-Installed
        Assert-MsiRegistrationStage $registration $preflight.productCodes 'downgradeGuard' $readProductState
        $msiResult.downgradeGuard = 'PASS'
    } else {
        $msiResult.cleanInstall = 'FAIL'
        Write-Host "=== Clean install current MSI ==="
        Invoke-CheckedMsi $CurrentMsi $currentBound /i "01-clean-install" | Out-Null
        Assert-Installed
        Assert-MsiRegistrationStage $registration $preflight.productCodes 'cleanInstall' $readProductState
        $msiResult.cleanInstall = 'PASS'
    }

    if ($VerifyRepair) {
        Write-Host "=== Repair missing installed CLI using the current MSI ==="
        $repair = Invoke-MsiMissingCliRepair $CurrentMsi $currentBound $cliExe
        Assert-MsiRegistrationStage $registration $preflight.productCodes 'repair' $readProductState
        # Bind the exact pre-probe identity in the lifecycle bytes, separately
        # from the restored-file identity that will appear in the sidecar.
        $msiResult.repairBeforeFile = $repair.Before
        $repairProbe = $repair.Restored
    }

    $msiResult.uninstall = 'FAIL'
    Write-Host "=== Uninstall current MSI ==="
    Invoke-CheckedMsi $CurrentMsi $currentBound /x "04-uninstall" | Out-Null
    Assert-Uninstalled
    Assert-MsiRegistrationStage $registration $preflight.productCodes 'uninstall' $readProductState

    Write-Host ""
    $msiResult.uninstall = 'PASS'
    $msiResult.statePreservation = 'PASS'
    $msiResult.inputRecheck = 'FAIL'
    Assert-MsiInputEvidence $CurrentMsi $currentBound
    if ($hasPrevious) {
        Assert-MsiInputEvidence $PreviousMsi $previousBound
    }
    $msiResult.inputRecheck = 'PASS'
    $msiResult.rebootCheck = 'PASS'
    $msiResult.completedUtc = Complete-MsiRunTime $runStarted ([DateTime]::UtcNow)
    $msiResult.status = 'PASS'
    if ($hasPrevious) { Write-Host "PASS: MSI upgrade and downgrade guard." }
    else { Write-Host "PASS: clean install. Upgrade and downgrade: NOT RUN." }
    Write-Host "PASS: MSI uninstall."
    Write-Host "PASS: PaRuX.exe + PaRuX.Server.exe + parux.exe + protected Update Helper were installed as one product."
    Write-Host "PASS: CLI PATH registration was installed and removed by MSI."
    Write-Host "PASS: mutable state under LOCALAPPDATA\PaRuX survived every MSI operation."
    Write-Host "Logs: $logRoot"
}
finally {
    try {
        $summaryFile = Join-Path $logRoot 'run-summary.json'
        $msiResult | ConvertTo-Json | Set-Content -LiteralPath $summaryFile -Encoding UTF8
        if ($VerifyRepair) {
            New-MsiRepairObservation $summaryFile $msiResult $repairProbe |
                ConvertTo-Json | Set-Content -LiteralPath (Join-Path $logRoot 'repair-observation.json') -Encoding UTF8
        }
    } finally {
        try { Remove-Item -LiteralPath $sentinel -Force -ErrorAction SilentlyContinue } catch { }
        try {
            if ((Test-Path -LiteralPath $stateTestRoot) -and -not (Get-ChildItem -LiteralPath $stateTestRoot -Force | Select-Object -First 1)) {
                Remove-Item -LiteralPath $stateTestRoot -Force -ErrorAction SilentlyContinue
            }
        } catch { }
    }
}
