# PowerShell 7+, Windows only. No tool discovery, installation, elevation, or game launch.
[CmdletBinding()]
param(
    [switch]$AllowCapture,
    [int]$GameProcessId,
    [string]$PresentMonExe,
    [string]$ExpectedPresentMonSha256,
    [string]$OutputDirectory,
    [int]$DurationSeconds = 45
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$MaxCaptureBytes = 16MB # Bound per capture to the offline evaluator's input limit.

function New-PaRuXPresentMonArguments {
    param([int]$Game, [int]$Seconds, [string]$Csv, [string]$Session)
    if ($Game -le 0 -or $Seconds -lt 30 -or $Seconds -gt 180 -or
        $Session -cnotmatch '^PaRuX-FPS-[a-f0-9]{32}$' -or
        -not [IO.Path]::IsPathFullyQualified($Csv) -or [IO.Path]::GetExtension($Csv) -ine '.csv') {
        throw [ArgumentException]::new('Invalid capture parameters.')
    }
    @('--process_id', $Game.ToString([Globalization.CultureInfo]::InvariantCulture),
        '--output_file', $Csv, '--v1_metrics', '--no_console_stats', '--no_track_input',
        '--session_name', $Session, '--timed', $Seconds.ToString([Globalization.CultureInfo]::InvariantCulture),
        '--terminate_after_timed')
}

function Test-PaRuXReadyLocalDrive {
    param([IO.DriveType]$DriveType, [bool]$IsReady)
    return $IsReady -and $DriveType -in @([IO.DriveType]::Fixed, [IO.DriveType]::Removable, [IO.DriveType]::Ram)
}

function Get-PaRuXOrdinaryWindowsPath {
    param([string]$Path, [bool]$Directory)
    if ([string]::IsNullOrWhiteSpace($Path) -or $Path -notmatch '^[A-Za-z]:[\\/]') {
        throw [ArgumentException]::new('An absolute local Windows path is required.')
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.Substring(2).Contains(':')) { throw [ArgumentException]::new('Alternate data streams are not allowed.') }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
    # A drive-letter path can still be mapped to a remote share. Classify first;
    # do not query volume readiness or open any path on a rejected drive type.
    if (-not (Test-PaRuXReadyLocalDrive $drive.DriveType $true) -or -not $drive.IsReady) {
        throw [ArgumentException]::new('A ready, local fixed, removable or RAM drive is required.')
    }
    $item = Get-Item -LiteralPath $full
    if (($Directory -and $item -isnot [IO.DirectoryInfo]) -or (-not $Directory -and $item -isnot [IO.FileInfo])) {
        throw [ArgumentException]::new('Unexpected path type.')
    }
    $part = $item
    while ($null -ne $part) {
        if ($part.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw [ArgumentException]::new('Linked input or output paths are not allowed.')
        }
        $part = if ($part -is [IO.DirectoryInfo]) { $part.Parent } else { $part.Directory }
    }
    return $item.FullName
}

function Get-PaRuXStreamSha256 {
    param([IO.Stream]$Stream)
    $Stream.Position = 0
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Stream)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-PaRuXCaptureFileEvidence {
    param([string]$Csv, [long]$ByteLimit = 16MB)
    $file = Get-Item -LiteralPath $Csv
    if ($file -isnot [IO.FileInfo] -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw [IO.InvalidDataException]::new('The capture output is not a regular file.')
    }
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $length = $stream.Length
        if ($length -le 0 -or $length -gt $ByteLimit) {
            throw [IO.InvalidDataException]::new('The capture CSV is empty or beyond its byte limit.')
        }
        $line = [Text.StringBuilder]::new()
        $reader = [IO.StreamReader]::new($stream, [Text.UTF8Encoding]::new($false, $true), $false, 1024, $true)
        try {
            while (($value = $reader.Read()) -ge 0 -and $value -ne 10) {
                if ($line.Length -ge 8192) { throw [IO.InvalidDataException]::new('The capture CSV header is too long.') }
                [void]$line.Append([char]$value)
            }
            # This is only a format sanity check. The evaluator owns process, chain and timing acceptance.
            if ($value -ne 10 -or $reader.Read() -lt 0) {
                throw [IO.InvalidDataException]::new('The capture CSV has no rows.')
            }
        } finally { $reader.Dispose() }
        $headers = @($line.ToString().TrimStart([char]0xFEFF).TrimEnd([char]13).Split(',') | ForEach-Object { $_.Trim('"').ToLowerInvariant() })
        if ($headers.Count -ne @($headers | Sort-Object -Unique).Count -or
            @('application', 'processid', 'swapchainaddress', 'msbetweenpresents').Where({ $_ -notin $headers }).Count -ne 0) {
            throw [IO.InvalidDataException]::new('The capture CSV lacks unambiguous PresentMon v1 metric columns.')
        }
        $digest = Get-PaRuXStreamSha256 -Stream $stream
        if ($stream.Length -ne $length) { throw [IO.InvalidDataException]::new('The capture CSV changed while hashing.') }
        return [ordered]@{ path = 'capture.csv'; sizeBytes = $length; sha256 = $digest }
    } finally { $stream.Dispose() }
}

# Allow the portable tests to import pure helper functions without invoking the capture path.
if ($MyInvocation.InvocationName -eq '.') { return }

function Write-PaRuXBlockedCapture([string]$Reason) {
    [ordered]@{ schemaVersion = 1; status = 'BLOCKED'; reason = $Reason; performanceAcceptance = 'NOT RUN' } |
        ConvertTo-Json -Compress | Write-Output
}

if ($PSVersionTable.PSEdition -ne 'Core' -or -not $IsWindows) {
    Write-PaRuXBlockedCapture 'Requires Windows and PowerShell 7 or newer (pwsh).'
    exit 2
}
if (-not $AllowCapture) {
    Write-PaRuXBlockedCapture 'Explicit -AllowCapture is required.'
    exit 2
}
if ($GameProcessId -le 0 -or $DurationSeconds -lt 30 -or $DurationSeconds -gt 180 -or
    $ExpectedPresentMonSha256 -notmatch '^[a-f0-9]{64}$') {
    Write-PaRuXBlockedCapture 'Requires a running game PID, a 30–180 second duration, and the trusted EXE SHA-256.'
    exit 2
}

$game = $probe = $toolStream = $null
$started = $false
$stage = 'Trusted tool, output directory or target game unavailable.'
try {
    $game = [Diagnostics.Process]::GetProcessById($GameProcessId)
    # Hold a handle to the original process so a reused PID cannot be accepted later.
    $null = $game.Handle
    if ($game.HasExited) { throw [InvalidOperationException]::new() }

    $exe = Get-PaRuXOrdinaryWindowsPath -Path $PresentMonExe -Directory $false
    if ([IO.Path]::GetExtension($exe) -ine '.exe') { throw [ArgumentException]::new() }
    $output = Get-PaRuXOrdinaryWindowsPath -Path $OutputDirectory -Directory $true
    $toolStream = [IO.File]::Open($exe, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    if ($toolStream.Length -le 0 -or $toolStream.Length -gt 128MB) { throw [IO.InvalidDataException]::new() }
    $stage = 'PresentMon executable SHA-256 did not match the supplied digest.'
    $toolHash = Get-PaRuXStreamSha256 $toolStream
    if ($toolHash -ine $ExpectedPresentMonSha256) { throw [IO.InvalidDataException]::new() }

    $stage = 'Could not create an isolated capture output.'
    $id = [Guid]::NewGuid().ToString('N')
    $runName = "presentmon-$id"
    $run = Join-Path $output $runName
    if (Test-Path -LiteralPath $run) { throw [InvalidOperationException]::new() }
    $null = [IO.Directory]::CreateDirectory($run)
    $csv = Join-Path $run 'capture.csv'
    $session = "PaRuX-FPS-$id"
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.WorkingDirectory = $run
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in (New-PaRuXPresentMonArguments $GameProcessId $DurationSeconds $csv $session)) {
        $info.ArgumentList.Add($argument)
    }
    $probe = [Diagnostics.Process]::new()
    $probe.StartInfo = $info
    $stage = 'PresentMon did not start or the selected game exited.'
    if ($game.HasExited) { throw [InvalidOperationException]::new() }
    if (-not $probe.Start()) { throw [InvalidOperationException]::new() }
    $started = $true
    # Discard raw child console output without buffering or surfacing host information.
    $out = $probe.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
    $err = $probe.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)

    $watch = [Diagnostics.Stopwatch]::StartNew()
    $stage = 'PresentMon did not complete within the capture limits.'
    while (-not $probe.WaitForExit(250)) {
        if ($watch.Elapsed.TotalSeconds -ge $DurationSeconds + 20 -or $game.HasExited) {
            throw [InvalidOperationException]::new()
        }
        if ((Test-Path -LiteralPath $csv -PathType Leaf) -and (Get-Item -LiteralPath $csv).Length -gt $MaxCaptureBytes) {
            throw [IO.InvalidDataException]::new()
        }
    }
    if ($probe.ExitCode -ne 0 -or $game.HasExited -or
        -not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($out, $err), 2000)) {
        throw [InvalidOperationException]::new()
    }
    $stage = 'Capture CSV is missing, out of bounds or not a PresentMon v1 output.'
    $measurement = Get-PaRuXCaptureFileEvidence $csv $MaxCaptureBytes
    $receipt = [ordered]@{
        schemaVersion = 1
        status = 'CAPTURED'
        captureProfile = 'presentmon-v1-all-presents'
        metric = 'application-present FPS input only, not displayed FPS'
        targetProcessId = $GameProcessId
        requestedDurationSeconds = $DurationSeconds
        outputFolder = $runName
        capture = $measurement
        presentMonSha256 = $toolHash
        performanceAcceptance = 'NOT RUN'
    }
    $stage = 'Could not write the capture receipt.'
    $json = $receipt | ConvertTo-Json -Depth 4
    $receiptPath = Join-Path $run 'receipt.json'
    $receiptTemp = Join-Path $run 'receipt.tmp'
    $handle = [IO.File]::Open($receiptTemp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes($json + [Environment]::NewLine)
        $handle.Write($bytes, 0, $bytes.Length)
    } finally { $handle.Dispose() }
    [IO.File]::Move($receiptTemp, $receiptPath)
    Write-Output $json
} catch {
    Write-PaRuXBlockedCapture $stage
    exit 2
} finally {
    try {
        if ($started -and $null -ne $probe -and -not $probe.HasExited) {
            $probe.Kill() # Only this invocation's process handle, never a session name, PID search or process tree.
            $null = $probe.WaitForExit(2000)
        }
    } catch { }
    finally {
        if ($null -ne $probe) { $probe.Dispose() }
        if ($null -ne $game) { $game.Dispose() }
        if ($null -ne $toolStream) { $toolStream.Dispose() }
    }
}
