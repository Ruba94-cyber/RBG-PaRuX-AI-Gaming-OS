param(
  [Parameter(Mandatory)][string]$AppDir,
  [string]$ProfileDir,
  [ValidateRange(1, 900)][int]$TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'

function New-CleanStartEvidence([string]$Status, [string]$Reason, [double]$Seconds = 0) {
    [ordered]@{
        schemaVersion = 1
        scope = 'scrubbed-profile fresh Corporate bootstrap observation'
        status = $Status
        reason = $Reason
        elapsedSeconds = [Math]::Round($Seconds, 3)
        cleanWindowsHost = 'NOT VERIFIED'
        coreHealth = 'NOT VERIFIED'
        packageIdentity = 'NOT VERIFIED'
    }
}

function Assert-CleanLocalPath([string]$Path) {
    # Walk from the root so a redirected ancestor is refused before inspecting children.
    $parts = [Collections.Generic.Stack[string]]::new()
    for ($current = $Path; $current; $current = [IO.Path]::GetDirectoryName($current)) { $parts.Push($current) }
    foreach ($part in $parts) {
        $item = Get-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline))) {
            throw 'unsafe-local-path'
        }
    }
}

function Assert-CorporatePackageLayout([string]$Package) {
    # Edition/layout check only, not package authenticity. The acceptance runner binds archive provenance.
    $launcher = Join-Path $Package 'PaRuX.exe'
    $app = Join-Path $Package 'app'
    $marker = Join-Path $app 'parux.corporate'
    foreach ($path in @($launcher, $marker, (Join-Path $app 'PaRuX.exe'))) {
        Assert-CleanLocalPath $path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'corporate-layout-unavailable' }
    }
    return $launcher
}

function Assert-CleanStartInputs([string]$Profile, [string]$Bootstrap) {
    Assert-CleanLocalPath $Bootstrap
    if (Get-Item -LiteralPath $Bootstrap -Force -ErrorAction SilentlyContinue) { throw 'preexisting-bootstrap' }

    Assert-CleanLocalPath $Profile
    $existing = Get-Item -LiteralPath $Profile -Force -ErrorAction SilentlyContinue
    if ($existing -and (-not $existing.PSIsContainer -or
        (Get-ChildItem -LiteralPath $Profile -Force | Select-Object -First 1))) {
        throw 'profile-not-empty'
    }
}

function Read-CleanBootstrap([string]$Bootstrap, [DateTimeOffset]$AttemptStartedUtc, [scriptblock]$ObservedUtc) {
    $stream = $null
    $document = $null
    try {
        Assert-CleanLocalPath $Bootstrap
        $item = Get-Item -LiteralPath $Bootstrap -Force -ErrorAction SilentlyContinue
        if (-not $item) { return 'missing' }
        if ($item.PSIsContainer -or $item.Length -le 0 -or $item.Length -gt 16384) { return 'invalid-bootstrap' }
        $stream = [IO.File]::Open($Bootstrap, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $buffer = [byte[]]::new(16385)
        $count = 0
        while ($count -lt $buffer.Length) {
            $read = $stream.Read($buffer, $count, $buffer.Length - $count)
            if ($read -eq 0) { break }
            $count += $read
        }
        if ($count -le 0 -or $count -gt 16384) { return 'invalid-bootstrap' }
        $text = [Text.UTF8Encoding]::new($false, $true).GetString($buffer, 0, $count).TrimStart([char]0xfeff).TrimStart()
        if (-not $text.StartsWith('{', [StringComparison]::Ordinal)) { return 'invalid-bootstrap' }
        $document = [System.Text.Json.JsonDocument]::Parse($text)
        if ($document.RootElement.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) { return 'invalid-bootstrap' }
        $required = @('endpoint', 'processId', 'startedUtc')
        $fields = [Collections.Generic.Dictionary[string, System.Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
        foreach ($property in $document.RootElement.EnumerateObject()) {
            if ($property.Name -notin $required) { continue } # Do not retrieve the token or unrelated values.
            if ($property.Name -cnotin $required -or -not $fields.TryAdd($property.Name, $property.Value)) { return 'invalid-bootstrap' }
        }
        if ($fields.Count -ne $required.Count) { return 'invalid-bootstrap' }

        $pidValue = 0
        if ($fields['processId'].ValueKind -ne [System.Text.Json.JsonValueKind]::Number -or
            -not $fields['processId'].TryGetInt32([ref]$pidValue) -or $pidValue -lt 1 -or
            $fields['endpoint'].ValueKind -ne [System.Text.Json.JsonValueKind]::String -or
            $fields['startedUtc'].ValueKind -ne [System.Text.Json.JsonValueKind]::String) { return 'invalid-bootstrap' }

        # Match ServerState's literal origin, not Uri's wider interpretation of
        # loopback aliases, normalized path/port spellings, or other schemes.
        $endpoint = $fields['endpoint'].GetString()
        $endpointShape = [regex]::Match($endpoint, '\Ahttp://127\.0\.0\.1:([1-9][0-9]{0,4})\z')
        if (-not $endpointShape.Success -or [int]$endpointShape.Groups[1].Value -gt 65535) { return 'invalid-bootstrap' }

        $started = [DateTimeOffset]::MinValue
        $timeText = $fields['startedUtc'].GetString()
        if ($timeText -cnotmatch '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|\+00:00)\z' -or
            -not $fields['startedUtc'].TryGetDateTimeOffset([ref]$started)) { return 'invalid-bootstrap' }
        if ($started -lt $AttemptStartedUtc -or $started -gt (& $ObservedUtc)) { return 'stale-bootstrap' }
        return 'fresh-bootstrap'
    } catch { return 'invalid-bootstrap' } # No credentials or raw exception/body in output.
    finally {
        if ($null -ne $document) { $document.Dispose() }
        if ($null -ne $stream) { $stream.Dispose() }
    }
}

function Wait-CleanBootstrap([int]$Timeout, [scriptblock]$Elapsed, [scriptblock]$HasExited, [scriptblock]$Observe, [scriptblock]$Pause) {
    while ($true) {
        $seconds = [double](& $Elapsed)
        if ($seconds -ge $Timeout) { break }
        if (& $HasExited) { return @{ Reason = 'launcher-exited'; ElapsedSeconds = [double](& $Elapsed) } }
        $seconds = [double](& $Elapsed)
        if ($seconds -ge $Timeout) { break }

        $observed = & $Observe
        if ($observed -ne 'missing' -and (& $HasExited)) {
            return @{ Reason = 'launcher-exited'; ElapsedSeconds = [double](& $Elapsed) }
        }
        # The read and final liveness check may complete after the deadline.
        # Seal the result and its duration with the same post-observation sample.
        $seconds = [double](& $Elapsed)
        if ($seconds -ge $Timeout) { break }
        if ($observed -ne 'missing') { return @{ Reason = $observed; ElapsedSeconds = $seconds } }
        & $Pause
    }
    return @{ Reason = 'bootstrap-timeout'; ElapsedSeconds = $seconds }
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    New-CleanStartEvidence 'NOT RUN' 'requires-windows' | ConvertTo-Json
    exit 4
}
$sw = [Diagnostics.Stopwatch]::new()
$process = $null
try {
    if (-not $ProfileDir) {
        $ProfileDir = Join-Path ([IO.Path]::GetTempPath()) ('parux-clean-profile-' + [Guid]::NewGuid().ToString('N'))
    }
    $AppDir = [IO.Path]::GetFullPath($AppDir)
    $ProfileDir = [IO.Path]::GetFullPath($ProfileDir)
    foreach ($path in @($AppDir, $ProfileDir)) {
        if ($path.StartsWith([string][char]92, [StringComparison]::Ordinal) -or
            [IO.DriveInfo]::new([IO.Path]::GetPathRoot($path)).DriveType -notin @('Fixed', 'Removable')) {
            throw 'unsafe-local-path'
        }
    }
    $appPrefix = $AppDir.TrimEnd([char]92, [char]47) + [IO.Path]::DirectorySeparatorChar
    $profilePrefix = $ProfileDir.TrimEnd([char]92, [char]47) + [IO.Path]::DirectorySeparatorChar
    if ($profilePrefix.StartsWith($appPrefix, [StringComparison]::OrdinalIgnoreCase) -or
        $appPrefix.StartsWith($profilePrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'profile-overlaps-package' }

    $launcher = Assert-CorporatePackageLayout $AppDir
    $dataRoot = Join-Path $AppDir 'PaRuXData'
    $boot = Join-Path (Join-Path $dataRoot 'server') 'bootstrap.json'
    Assert-CleanStartInputs $ProfileDir $boot

    $local = Join-Path $ProfileDir 'Local'; $roaming = Join-Path $ProfileDir 'Roaming'; $temp = Join-Path $ProfileDir 'Temp'
    foreach ($path in @($local, $roaming, $temp)) {
        if (Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue) { throw 'profile-not-empty' }
        $null = [IO.Directory]::CreateDirectory($path)
    }

    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $launcher
    $psi.WorkingDirectory = $AppDir
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables.Clear()
    $sys = $env:SystemRoot
    $vars = @{
        SystemRoot = $sys; windir = $sys; SystemDrive = $env:SystemDrive; ComSpec = "$sys\System32\cmd.exe"
        PATH = "$sys\System32;$sys"; PATHEXT = '.COM;.EXE;.BAT;.CMD'
        USERNAME = $env:USERNAME; COMPUTERNAME = $env:COMPUTERNAME; USERPROFILE = $ProfileDir
        LOCALAPPDATA = $local; APPDATA = $roaming; TEMP = $temp; TMP = $temp
        ProgramFiles = $env:ProgramFiles; 'ProgramFiles(x86)' = ${env:ProgramFiles(x86)}; ProgramData = $env:ProgramData
        NUMBER_OF_PROCESSORS = $env:NUMBER_OF_PROCESSORS; PROCESSOR_ARCHITECTURE = $env:PROCESSOR_ARCHITECTURE
        PARUX_CORPORATE = '1'; PARUX_CORPORATE_MODEL_DOWNLOADS = '0'
        PARUX_DATA_ROOT = $dataRoot; PARUX_LOCALAI_STATE_DIR = $dataRoot
    }
    foreach ($key in $vars.Keys) { if ($null -ne $vars[$key]) { $psi.EnvironmentVariables[$key] = [string]$vars[$key] } }
    Assert-CleanLocalPath $boot
    if (Get-Item -LiteralPath $boot -Force -ErrorAction SilentlyContinue) { throw 'preexisting-bootstrap' }
    $attempt = [DateTimeOffset]::UtcNow
    $sw.Start()
    $process = [Diagnostics.Process]::Start($psi)
    if (-not $process) { throw 'launcher-unavailable' }
    $observation = Wait-CleanBootstrap $TimeoutSeconds { $sw.Elapsed.TotalSeconds } { $process.HasExited } `
        { Read-CleanBootstrap $boot $attempt { [DateTimeOffset]::UtcNow } } { Start-Sleep -Milliseconds 250 }
    $reason = $observation.Reason
    if ($reason -eq 'fresh-bootstrap') {
        New-CleanStartEvidence 'PASS' $reason $observation.ElapsedSeconds | ConvertTo-Json
        exit 0
    }

    New-CleanStartEvidence 'FAIL' $reason $observation.ElapsedSeconds | ConvertTo-Json
    if ($reason -eq 'launcher-exited') { exit 2 }
    if ($reason -eq 'bootstrap-timeout') { exit 3 }
    exit 1
} catch {
    $reason = $_.Exception.Message
    if ($reason -cnotin @('unsafe-local-path', 'preexisting-bootstrap', 'profile-not-empty', 'profile-overlaps-package', 'launcher-unavailable', 'corporate-layout-unavailable')) {
        $reason = 'startup-evidence-error'
    }
    New-CleanStartEvidence 'FAIL' $reason $sw.Elapsed.TotalSeconds | ConvertTo-Json
    exit 1
} finally {
    # Disposing the handle does not stop the package; the operator can exit it normally.
    if ($null -ne $process) { $process.Dispose() }
}
