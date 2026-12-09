#requires -Version 7.4
<#
.SYNOPSIS
  Check encoded video size, average frame rate, decoded frame count and stream
  duration against an independently recorded render plan.
.EXAMPLE
  pwsh -NoProfile -File tools/validation-runs/verify-video-output.ps1 -VideoPath ./candidate.mp4 -FfprobePath ./ffprobe.exe -Width 640 -Height 352 -Fps 16 -Frames 16
.NOTES
  Use a trusted, locally installed ffprobe executable and a PaRuX-generated
  MP4. This read-only check neither starts PaRuX nor attests model identity,
  GPU fit, per-frame cadence, visual quality or native acceptance.
  Output is path-free JSON: 0 = PASS, 1 = FAIL, 2 = BLOCKED.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$VideoPath,
    [Parameter(Mandatory)][string]$FfprobePath,
    [Parameter(Mandatory)][ValidateRange(1, 8192)][int]$Width,
    [Parameter(Mandatory)][ValidateRange(1, 8192)][int]$Height,
    [Parameter(Mandatory)][ValidateRange(1, 60)][int]$Fps,
    [Parameter(Mandatory)][ValidateRange(1, 4096)][int]$Frames
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$culture = [Globalization.CultureInfo]::InvariantCulture

function Get-LocalFile([string]$Path) {
    $file = Get-Item -LiteralPath $Path -Force
    if ($file -isnot [IO.FileInfo] -or $file.FullName.StartsWith('\\')) {
        throw 'A local regular file is required.'
    }
    for ($entry = $file; $null -ne $entry; $entry = if ($entry -is [IO.FileInfo]) { $entry.Directory } else { $entry.Parent }) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Linked files and directories are not supported.'
        }
    }
    return $file
}

function Read-PositiveInteger($Value) {
    [long]$parsed = 0
    if ([long]::TryParse([string]$Value, [Globalization.NumberStyles]::None, $culture, [ref]$parsed) -and $parsed -gt 0) {
        return $parsed
    }
    throw 'A positive integer is missing from the probe.'
}

function Read-Rational($Value) {
    if ([string]$Value -cnotmatch '^([0-9]{1,10})/([0-9]{1,10})$') {
        throw 'A bounded rational is missing from the probe.'
    }
    $numerator = Read-PositiveInteger $Matches[1]
    $denominator = Read-PositiveInteger $Matches[2]
    return @{ numerator = $numerator; denominator = $denominator }
}

function Invoke-VideoProbe([string]$Probe, [string]$InputFile) {
    $start = [Diagnostics.ProcessStartInfo]::new($Probe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('-v','error','-protocol_whitelist','file','-f','mov','-enable_drefs','0',
        '-use_absolute_path','0','-threads','1','-select_streams','v','-count_frames','-show_entries',
        'stream=width,height,avg_frame_rate,nb_read_frames,duration_ts,time_base:stream_disposition=attached_pic',
        '-of','json','-i',$InputFile)) {
        $start.ArgumentList.Add($argument)
    }
    # The fields and decoded-frame count are documented at https://ffmpeg.org/ffprobe.html.
    $process = [Diagnostics.Process]::Start($start)
    try {
        # A local executable is trusted, but its output may reflect a
        # malformed input. Never accumulate an unbounded diagnostic stream.
        $output = [char[]]::new(65537)
        $errors = [char[]]::new(1)
        $stdout = $process.StandardOutput.ReadBlockAsync($output, 0, $output.Length)
        $stderr = $process.StandardError.ReadBlockAsync($errors, 0, $errors.Length)
        if (!$process.WaitForExit(30000)) {
            $process.Kill($true)
            [void]$process.WaitForExit(2000)
            throw 'The probe timed out.'
        }
        if (!$stdout.Wait(2000) -or !$stderr.Wait(2000)) { throw 'Probe output did not close.' }
        if ($process.ExitCode -ne 0 -or $stderr.Result -ne 0 -or $stdout.Result -gt 65536) {
            throw 'The probe did not decode the video cleanly.'
        }
        return [string]::new($output, 0, $stdout.Result) | ConvertFrom-Json -AsHashtable -Depth 6
    }
    finally { $process.Dispose() }
}

$report = [ordered]@{
    schemaVersion = 1
    scope = 'encoded-video-only'
    platform = if ($IsWindows) { 'windows' } else { 'non-windows' }
    status = 'BLOCKED'
    code = 'inputs_unavailable'
    expected = [ordered]@{ width = $Width; height = $Height; fps = $Fps; frames = $Frames }
}
$stream = $null
$exitCode = 2
try {
    $media = Get-LocalFile $VideoPath
    $probe = Get-LocalFile $FfprobePath
    if ($media.Extension -ine '.mp4' -or $media.Length -lt 1 -or $media.Length -gt 1GB -or
        $probe.Name -inotmatch '^ffprobe(?:\.exe)?$') {
        throw 'A bounded MP4 and an explicit ffprobe executable are required.'
    }
    $stream = [IO.File]::Open($media.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $hash = (Get-FileHash -InputStream $stream).Hash.ToLowerInvariant()
    $report.code = 'probe_unavailable_or_invalid'
    $result = Invoke-VideoProbe $probe.FullName $media.FullName
    if ($result -isnot [System.Collections.IDictionary]) { throw 'Missing probe result.' }
    $report.code = 'unexpected_video_streams'
    $streams = $result['streams']
    if ($streams -isnot [array] -or $streams.Count -ne 1 -or $streams[0]['disposition']['attached_pic'] -ne 0) {
        throw 'Exactly one video stream, excluding cover art, is required.'
    }
    $report.code = 'encoded_metadata_unavailable'
    $observed = $streams[0]
    $actualWidth = Read-PositiveInteger $observed['width']
    $actualHeight = Read-PositiveInteger $observed['height']
    $rate = Read-Rational $observed['avg_frame_rate']
    $actualFrames = Read-PositiveInteger $observed['nb_read_frames']
    $ticks = Read-PositiveInteger $observed['duration_ts']
    $timeBase = Read-Rational $observed['time_base']
    if ($ticks -gt 1000000000000000 -or $timeBase.numerator * $Fps * 2 -gt $timeBase.denominator) {
        throw 'The duration cannot be checked within half a frame.'
    }

    # A probe must refer to the unchanged bytes; Windows also denies writes and
    # replacement while the witness handle is open.
    $report.code = 'input_changed'
    $mediaAfter = Get-LocalFile $media.FullName
    if ((Get-FileHash -LiteralPath $mediaAfter.FullName).Hash.ToLowerInvariant() -cne $hash) {
        throw 'The input changed during the probe.'
    }

    $report.sha256 = $hash
    $report.observed = [ordered]@{
        width = $actualWidth; height = $actualHeight; frames = $actualFrames
        fpsNumerator = $rate.numerator; fpsDenominator = $rate.denominator
        durationTicks = $ticks; timeBaseNumerator = $timeBase.numerator; timeBaseDenominator = $timeBase.denominator
    }
    $durationError = [Math]::Abs([decimal]$ticks * $timeBase.numerator * $Fps - [decimal]$Frames * $timeBase.denominator)
    $report.checks = [ordered]@{
        dimensions = ($actualWidth -eq $Width -and $actualHeight -eq $Height)
        frames = ($actualFrames -eq $Frames)
        averageRate = ($rate.numerator -eq ($Fps * $rate.denominator))
        duration = ($durationError -le ([decimal]$timeBase.numerator * $Fps))
    }
    if ($report.checks.Values -contains $false) {
        $report.status = 'FAIL'
        $report.code = 'encoded_plan_mismatch'
        $exitCode = 1
    } else {
        $report.status = 'PASS'
        $report.code = 'encoded_plan_matches'
        $exitCode = 0
    }
}
catch {
    # Never echo decoder stderr, the command line, or user paths in reports.
}
finally {
    if ($null -ne $stream) { $stream.Dispose() }
}
$report | ConvertTo-Json -Depth 6
exit $exitCode
