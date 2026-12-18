#requires -Version 7.4
<#
.SYNOPSIS
  Check encoded video size, average frame rate, decoded frame count and stream
  duration against an independently recorded render plan. -RequireAudio also
  checks one AAC or ALAC audio stream, encoded bounds, decoded sample coverage and gaps.
  -RequireFrameCadence checks every decoded video presentation timestamp.
  -ExpectedSha256 also requires the independently recorded clip digest before decoding.
.EXAMPLE
  pwsh -NoProfile -File tools/validation-runs/verify-video-output.ps1 -VideoPath ./candidate.mp4 -FfprobePath ./ffprobe.exe -Width 640 -Height 352 -Fps 16 -Frames 16 -RequireFrameCadence
.NOTES
  Use a trusted, locally installed ffprobe executable and a PaRuX-generated
  MP4. This read-only check neither starts PaRuX nor attests model identity,
  GPU fit, speech identity, perceptual sync or native acceptance.
  Output is path-free JSON: 0 = PASS, 1 = FAIL, 2 = BLOCKED.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$VideoPath,
    [Parameter(Mandatory)][string]$FfprobePath,
    [Parameter(Mandatory)][ValidateRange(1, 8192)][int]$Width,
    [Parameter(Mandatory)][ValidateRange(1, 8192)][int]$Height,
    [Parameter(Mandatory)][ValidateRange(1, 60)][int]$Fps,
    [Parameter(Mandatory)][ValidateRange(1, 4096)][int]$Frames,
    [switch]$RequireAudio,
    [switch]$RequireFrameCadence,
    [ValidatePattern('\A[0-9A-Fa-f]{64}\z')][string]$ExpectedSha256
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

function Read-BoundedTicks($Value) {
    if ([string]$Value -cnotmatch '^-?[0-9]{1,14}$') { throw 'A bounded timestamp is missing.' }
    return [long]::Parse([string]$Value, $culture)
}

function Test-FrameCadence($Decoded, [long]$Count, [hashtable]$Clock) {
    if ($Decoded -isnot [array] -or $Decoded.Count -ne $Count -or $Count -gt 4096) {
        throw 'A complete bounded sequence of decoded timestamps is required.'
    }
    $first = Read-BoundedTicks $Decoded[0]['pts']
    $previous = $first
    $matches = $true
    $maximumError = [decimal]0
    # Compare to the planned grid anchored at the actual first PTS. One
    # stream time-base tick is allowed for quantization, without accumulating it.
    $oneTick = [decimal]$Clock.numerator * $Fps
    for ($i = 1; $i -lt $Decoded.Count; $i++) {
        $current = Read-BoundedTicks $Decoded[$i]['pts']
        $gridError = [Math]::Abs(([decimal]$current - $first) * $oneTick -
            [decimal]$i * $Clock.denominator)
        $maximumError = [Math]::Max($maximumError, $gridError)
        if ($current -le $previous -or $gridError -gt $oneTick) { $matches = $false }
        $previous = $current
    }
    return [ordered]@{
        matches = $matches
        decodedTimestamps = $Decoded.Count
        maxDeviationTicks = $maximumError / $oneTick
        toleranceTicks = 1
    }
}

function Test-AudioContinuity($Decoded, [long]$Count, [hashtable]$Clock, [long]$SampleRate) {
    if ($Decoded -isnot [array] -or $Decoded.Count -ne $Count -or $Count -gt 4096) {
        throw 'A complete bounded sequence of decoded audio frames is required.'
    }
    $oneTick = [decimal]$Clock.numerator * $SampleRate
    $previous = $null
    $previousSamples = 0
    $totalSamples = 0L
    $maximumError = [decimal]0
    $matches = $true
    foreach ($frame in $Decoded) {
        $current = Read-BoundedTicks $frame['pts']
        $samples = Read-PositiveInteger $frame['nb_samples']
        if ($samples -gt $SampleRate * 10) { throw 'The decoded audio sample count is outside the bounded check.' }
        if ($null -ne $previous) {
            $delta = [Math]::Abs(([decimal]$current - $previous) * $oneTick -
                [decimal]$previousSamples * $Clock.denominator)
            $maximumError = [Math]::Max($maximumError, $delta)
            if ($current -le $previous -or $delta -gt $oneTick) { $matches = $false }
        }
        $totalSamples += $samples
        $previous = $current
        $previousSamples = $samples
    }
    # This measures adjacent decoded presentation timestamps, not the sound content.
    return [ordered]@{
        matches = $matches
        decodedSamples = $totalSamples
        maxDiscontinuityTicks = $maximumError / $oneTick
        toleranceTicks = 1
    }
}

function Invoke-StreamProbe([string]$Probe, [string]$InputFile, [bool]$Audio) {
    $start = [Diagnostics.ProcessStartInfo]::new($Probe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $streamKind = if ($Audio) { 'a' } else { 'v' }
    $entries = if ($Audio) {
        'stream=codec_name,sample_rate,channels,nb_read_frames,start_pts,duration_ts,time_base:frame=pts,nb_samples'
    } elseif ($RequireAudio) {
        'stream=width,height,avg_frame_rate,nb_read_frames,start_pts,duration_ts,time_base:stream_disposition=attached_pic'
    } else {
        'stream=width,height,avg_frame_rate,nb_read_frames,duration_ts,time_base:stream_disposition=attached_pic'
    }
    $maxOutput = 65536
    if ($Audio) {
        $maxOutput = 393216
    } elseif ($RequireFrameCadence) {
        $entries += ':frame=pts'
        $maxOutput = 393216
    }
    foreach ($argument in @('-v','error','-protocol_whitelist','file','-f','mov','-enable_drefs','0',
        '-use_absolute_path','0','-threads','1','-select_streams',$streamKind,'-count_frames','-show_entries',
        $entries,'-of','json','-i',$InputFile)) {
        $start.ArgumentList.Add($argument)
    }
    # The fields and decoded-frame count are documented at https://ffmpeg.org/ffprobe.html.
    $process = [Diagnostics.Process]::Start($start)
    try {
        # A local executable is trusted, but its output may reflect a
        # malformed input. Never accumulate an unbounded diagnostic stream.
        $output = [char[]]::new($maxOutput + 1)
        $errors = [char[]]::new(1)
        $stdout = $process.StandardOutput.ReadBlockAsync($output, 0, $output.Length)
        $stderr = $process.StandardError.ReadBlockAsync($errors, 0, $errors.Length)
        if (!$process.WaitForExit(30000)) {
            $process.Kill($true)
            [void]$process.WaitForExit(2000)
            throw 'The probe timed out.'
        }
        if (!$stdout.Wait(2000) -or !$stderr.Wait(2000)) { throw 'Probe output did not close.' }
        if ($process.ExitCode -ne 0 -or $stderr.Result -ne 0 -or $stdout.Result -gt $maxOutput) {
            throw 'The probe did not decode the video cleanly.'
        }
        return [string]::new($output, 0, $stdout.Result) | ConvertFrom-Json -AsHashtable -Depth 6
    }
    finally { $process.Dispose() }
}

$report = [ordered]@{
    schemaVersion = if ($RequireAudio) { 4 } elseif ($RequireFrameCadence) { 3 } else { 1 }
    scope = if ($RequireAudio) { 'encoded-video-and-audio' } else { 'encoded-video-only' }
    platform = if ($IsWindows) { 'windows' } else { 'non-windows' }
    status = 'BLOCKED'
    code = 'inputs_unavailable'
    expected = [ordered]@{ width = $Width; height = $Height; fps = $Fps; frames = $Frames }
}
$expectedHash = if ($PSBoundParameters.ContainsKey('ExpectedSha256')) { $ExpectedSha256.ToLowerInvariant() } else { $null }
if ($null -ne $expectedHash) { $report.expected.sha256 = $expectedHash }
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
    if ($null -ne $expectedHash -and $hash -cne $expectedHash) {
        $report.status = 'FAIL'
        $report.code = 'encoded_sha256_mismatch'
        $exitCode = 1
        throw 'The input does not match the reviewed digest.'
    }
    $report.code = 'probe_unavailable_or_invalid'
    $result = Invoke-StreamProbe $probe.FullName $media.FullName $false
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

    $cadenceEvidence = $null
    if ($RequireFrameCadence) {
        $report.code = 'encoded_cadence_unavailable'
        $cadenceEvidence = Test-FrameCadence $result['frames'] $actualFrames $timeBase
    }

    $audioEvidence = $null
    if ($RequireAudio) {
        $report.code = 'encoded_audio_probe_unavailable'
        $audioResult = Invoke-StreamProbe $probe.FullName $media.FullName $true
        if ($audioResult -isnot [System.Collections.IDictionary] -or $audioResult['streams'] -isnot [array]) {
            throw 'Missing audio probe result.'
        }
        $audioStreams = $audioResult['streams']
        $audioEvidence = [ordered]@{
            streamCount = $audioStreams.Count
            durationMatches = $false
            startMatches = $false
            endMatches = $false
            continuityMatches = $false
            decodedCoverageMatches = $false
        }
        if ($audioStreams.Count -eq 1) {
            $audio = $audioStreams[0]
            $report.code = 'encoded_audio_codec_unverified'
            $codec = $audio['codec_name']
            if ($codec -isnot [string] -or $codec -cnotin @('aac', 'alac')) {
                throw 'Audio continuity verification requires AAC or ALAC.'
            }
            $report.code = 'encoded_audio_metadata_unavailable'
            $audioEvidence.codec = $codec
            $sampleRate = Read-PositiveInteger $audio['sample_rate']
            $channels = Read-PositiveInteger $audio['channels']
            $audioFrames = Read-PositiveInteger $audio['nb_read_frames']
            $audioTicks = Read-PositiveInteger $audio['duration_ts']
            $audioBase = Read-Rational $audio['time_base']
            if ($sampleRate -gt 192000 -or $channels -gt 8 -or $audioFrames -gt 10000000 -or
                $audioTicks -gt 1000000000000000 -or $audioBase.numerator * $Fps * 2 -gt $audioBase.denominator -or
                $audioBase.denominator -gt 1000000 -or $timeBase.denominator -gt 1000000) {
                throw 'Audio metadata is outside the bounded check.'
            }
            $start = Read-BoundedTicks $observed['start_pts']
            $audioStart = Read-BoundedTicks $audio['start_pts']
            $audioEvidence.sampleRate = $sampleRate
            $audioEvidence.channels = $channels
            $audioEvidence.decodedFrames = $audioFrames
            $report.code = 'encoded_audio_continuity_unavailable'
            $continuity = Test-AudioContinuity $audioResult['frames'] $audioFrames $audioBase $sampleRate
            $audioEvidence.continuityMatches = $continuity.matches
            $audioEvidence.continuity = $continuity
            # A container can give a short packet a long presentation duration.
            # Require enough decoded samples for the plan, allowing the existing
            # one-video-frame shortfall. Do not treat codec padding as overrun.
            $audioEvidence.decodedCoverageMatches = (
                [decimal]$continuity.decodedSamples * $Fps -ge [decimal]($Frames - 1) * $sampleRate)
            $audioEvidence.durationTicks = $audioTicks
            $audioEvidence.timeBaseNumerator = $audioBase.numerator
            $audioEvidence.timeBaseDenominator = $audioBase.denominator
            $audioEvidence.startTicks = $audioStart
            $audioEvidence.videoStartTicks = $start
            # Exact rational clock arithmetic: compare within one planned video frame.
            $audioDurationError = [Math]::Abs([decimal]$audioTicks * $audioBase.numerator * $Fps -
                [decimal]$Frames * $audioBase.denominator)
            $startError = [Math]::Abs([decimal]$audioStart * $audioBase.numerator * $timeBase.denominator -
                [decimal]$start * $timeBase.numerator * $audioBase.denominator)
            $audioEvidence.durationMatches = $audioDurationError -le [decimal]$audioBase.denominator
            $audioEvidence.startMatches = $startError * $Fps -le ([decimal]$timeBase.denominator * $audioBase.denominator)
            # Start offset and duration error can compound. Compare the actual
            # encoded ends as well, using the same one-frame tolerance.
            $endError = [Math]::Abs(([decimal]$audioStart + $audioTicks) * $audioBase.numerator * $timeBase.denominator -
                ([decimal]$start + $ticks) * $timeBase.numerator * $audioBase.denominator)
            $audioEvidence.endMatches = $endError * $Fps -le ([decimal]$timeBase.denominator * $audioBase.denominator)
        }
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
    if ($null -ne $expectedHash) { $report.checks.sha256 = $true }
    if ($RequireAudio) {
        $report.observed.audio = $audioEvidence
        $report.checks.audioStream = $audioEvidence.streamCount -eq 1
        $report.checks.audioDuration = $audioEvidence.durationMatches
        $report.checks.audioStart = $audioEvidence.startMatches
        $report.checks.audioEnd = $audioEvidence.endMatches
        $report.checks.audioContinuity = $audioEvidence.continuityMatches
        $report.checks.audioDecodedCoverage = $audioEvidence.decodedCoverageMatches
    }
    if ($RequireFrameCadence) {
        $report.observed.cadence = $cadenceEvidence
        $report.checks.frameCadence = $cadenceEvidence.matches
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
