#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$FfmpegPath,
    [Parameter(Mandatory)][string]$FfprobePath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pwsh = (Get-Process -Id $PID).Path
$verify = Join-Path $PSScriptRoot 'verify-video-output.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('parux-video-probe-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)

function New-Clip([string]$Name, [int]$Rate, [int]$Count, [bool]$AddSecondVideo = $false) {
    $file = Join-Path $root $Name
    $args = @('-v','error','-f','lavfi','-i',"testsrc2=s=640x352:r=$Rate",'-map','0:v:0')
    if ($AddSecondVideo) { $args += @('-map','0:v:0','-frames:v:1',"$Count") }
    $args += @('-frames:v:0',"$Count",'-threads','1','-c:v','mpeg4','-pix_fmt','yuv420p',$file)
    & $FfmpegPath @args
    if ($LASTEXITCODE -ne 0) { throw 'Fixture encoding did not complete.' }
    return $file
}

function New-AudioClip([string]$Name, [string]$Duration = '1', [string]$Offset = '0',
    [bool]$AddSecondAudio = $false, [string]$AudioCodec = 'aac', [int]$SampleRate = 16000) {
    $file = Join-Path $root $Name
    $args = @('-v','error','-filter_threads','1','-f','lavfi','-i','testsrc2=s=640x352:r=16:d=1',
        '-itsoffset',$Offset,'-f','lavfi','-i',"sine=frequency=440:sample_rate=${SampleRate}:duration=$Duration",
        '-map','0:v:0','-map','1:a:0')
    if ($AddSecondAudio) { $args += @('-map','1:a:0') }
    $args += @('-threads','1','-c:v','mpeg4','-pix_fmt','yuv420p','-c:a',$AudioCodec,$file)
    & $FfmpegPath @args
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic audio fixture encoding failed.' }
    return $file
}

function New-GappedAudioClip {
    $file = Join-Path $root 'audio timestamps with a gap.mp4'
    # Drop audio chunks in the middle while leaving the first/last timestamps intact.
    & $FfmpegPath '-v' 'error' '-filter_threads' '1' '-f' 'lavfi' '-i' 'testsrc2=s=640x352:r=16:d=1' `
        '-f' 'lavfi' '-i' 'sine=frequency=440:sample_rate=16000:duration=1' `
        '-af' 'aselect=not(between(t\,0.25\,0.70))' '-threads' '1' '-c:v' 'mpeg4' '-pix_fmt' 'yuv420p' `
        '-c:a' 'alac' $file
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic gapped-audio fixture encoding failed.' }
    return $file
}

function New-PaddedContainerAudioClip {
    $file = Join-Path $root 'audio duration without decoded samples.mp4'
    # A single 100 ms ALAC packet advertises a 1 s duration in the container.
    & $FfmpegPath '-v' 'error' '-filter_threads' '1' '-f' 'lavfi' '-i' 'testsrc2=s=640x352:r=16:d=1' `
        '-f' 'lavfi' '-i' 'sine=frequency=440:sample_rate=16000:duration=0.1' '-map' '0:v:0' '-map' '1:a:0' `
        '-threads' '1' '-c:v' 'mpeg4' '-pix_fmt' 'yuv420p' '-c:a' 'alac' '-bsf:a' 'setts=duration=16000' $file
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic padded-container fixture encoding failed.' }
    return $file
}

function New-IrregularClip {
    $file = Join-Path $root 'irregular cadence.mp4'
    # Shift just frame 2 by 250 ticks, preserving total count, average rate and duration.
    $args = @('-v','error','-filter_threads','1','-f','lavfi','-i','testsrc2=s=640x352:r=16',
        '-vf','settb=1/16000,setpts=PTS+if(eq(N\,2)\,250\,0)',
        '-frames:v','16','-fps_mode','passthrough','-enc_time_base','1:16000',
        '-threads','1','-c:v','mpeg4','-pix_fmt','yuv420p','-bsf:v','setts=duration=1000',
        '-video_track_timescale','16000',$file)
    & $FfmpegPath @args
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic cadence fixture encoding failed.' }
    return $file
}

function Invoke-Check([string]$File, [int]$ExpectedCode, [string]$ExpectedStatus,
    [string]$ExpectedReason, [int]$ExpectedWidth = 640, [string]$Probe = $FfprobePath,
    [switch]$RequireAudio, [switch]$RequireFrameCadence, [string]$ExpectedSha256) {
    $arguments = @('-NoProfile','-File',$verify,'-VideoPath',$File,'-FfprobePath',$Probe,
        '-Width',$ExpectedWidth,'-Height',352,'-Fps',16,'-Frames',16)
    if ($RequireAudio) { $arguments += '-RequireAudio' }
    if ($RequireFrameCadence) { $arguments += '-RequireFrameCadence' }
    if ($PSBoundParameters.ContainsKey('ExpectedSha256')) { $arguments += @('-ExpectedSha256', $ExpectedSha256) }
    $raw = & $pwsh @arguments
    $code = $LASTEXITCODE
    $output = $raw -join [Environment]::NewLine
    $report = $output | ConvertFrom-Json -AsHashtable
    $expectedScope = if ($RequireAudio) { 'encoded-video-and-audio' } else { 'encoded-video-only' }
    $expectedSchema = if ($RequireAudio) { 4 } elseif ($RequireFrameCadence) { 3 } else { 1 }
    if ($code -ne $ExpectedCode -or $report.status -cne $ExpectedStatus -or
        $report.code -cne $ExpectedReason -or $report.scope -cne $expectedScope -or
        $report.schemaVersion -ne $expectedSchema) {
        throw "Unexpected probe result: exit=$code, status=$($report.status), code=$($report.code)"
    }
    if ($output.Contains($root)) { throw 'A local path leaked into the report.' }
    return $report
}

try {
    $good = New-Clip 'one second.mp4' 16 16
    $hashBefore = (Get-FileHash -LiteralPath $good).Hash
    $pass = Invoke-Check $good 0 PASS encoded_plan_matches
    if ($pass.sha256 -cne $hashBefore.ToLowerInvariant() -or
        (Get-FileHash -LiteralPath $good).Hash -cne $hashBefore -or
        $pass.observed.frames -ne 16 -or $pass.observed.fpsNumerator -ne 16) {
        throw 'Evidence must describe the unchanged encoded bytes.'
    }
    $bound = Invoke-Check $good 0 PASS encoded_plan_matches -ExpectedSha256 $hashBefore -RequireFrameCadence
    if ($bound.expected.sha256 -cne $hashBefore.ToLowerInvariant() -or !$bound.checks.sha256 -or
        !$bound.checks.frameCadence -or $pass.expected.Contains('sha256') -or $pass.checks.Contains('sha256')) {
        throw 'The optional reviewed digest must be checked without changing legacy reports.'
    }
    $wrongWidth = Invoke-Check $good 1 FAIL encoded_plan_mismatch 624
    if ($wrongWidth.checks.dimensions -or !$wrongWidth.checks.frames -or !$wrongWidth.checks.averageRate -or
        !$wrongWidth.checks.duration) { throw 'Only the dimensions should differ.' }
    $extra = Invoke-Check (New-Clip 'extra.mp4' 16 17) 1 FAIL encoded_plan_mismatch
    if ($extra.checks.frames -or $extra.checks.duration -or !$extra.checks.averageRate) {
        throw 'An extra frame should fail count and duration, not average rate.'
    }
    $wrongRate = Invoke-Check (New-Clip 'wrong rate.mp4' 24 16) 1 FAIL encoded_plan_mismatch
    if ($wrongRate.checks.averageRate -or $wrongRate.checks.duration -or !$wrongRate.checks.frames) {
        throw 'A different rate should fail average rate and duration, not count.'
    }
    $null = Invoke-Check (New-Clip 'two video streams.mp4' 16 16 $true) 2 BLOCKED unexpected_video_streams
    $corrupt = Join-Path $root 'invalid.mp4'
    [IO.File]::WriteAllText($corrupt, 'not a video')
    $null = Invoke-Check $corrupt 2 BLOCKED probe_unavailable_or_invalid
    $wrongBytes = Invoke-Check $corrupt 1 FAIL encoded_sha256_mismatch -ExpectedSha256 $hashBefore
    if ($wrongBytes.Contains('observed') -or $wrongBytes.Contains('sha256') -or $wrongBytes.Contains('checks')) {
        throw 'Substituted bytes must fail before decoding or emitting evidence.'
    }
    $null = Invoke-Check $good 2 BLOCKED inputs_unavailable -Probe (Join-Path $root 'absent/ffprobe')
    $aligned = Invoke-Check (New-AudioClip 'matched.mp4') 0 PASS encoded_plan_matches -RequireAudio
    if (!$aligned.checks.audioStream -or !$aligned.checks.audioStart -or !$aligned.checks.audioDuration -or !$aligned.checks.audioEnd -or
        $aligned.observed.audio.sampleRate -ne 16000 -or $aligned.observed.audio.decodedFrames -lt 1) {
        throw 'A report must show one decoded audio stream and all timing checks.'
    }
    if (!$aligned.checks.audioContinuity -or $aligned.observed.audio.continuity.decodedSamples -lt 16000) {
        throw 'Ordinary aligned AAC must report a contiguous decoded sample sequence.'
    }
    $lossless = Invoke-Check (New-AudioClip 'matched lossless.mp4' -AudioCodec alac) 0 PASS encoded_plan_matches -RequireAudio
    if (!$lossless.checks.audioContinuity -or $lossless.observed.audio.codec -cne 'alac' -or
        $lossless.observed.audio.continuity.decodedSamples -ne 16000) { throw 'Aligned ALAC must pass exact sample continuity.' }
    $null = Invoke-Check (New-AudioClip 'unsupported audio codec.mp4' -AudioCodec ac3 -SampleRate 48000) `
        2 BLOCKED encoded_audio_codec_unverified -RequireAudio
    $null = Invoke-Check (New-AudioClip 'outside bounded audio frame count.mp4' -Duration '48' -SampleRate 96000) `
        2 BLOCKED encoded_audio_continuity_unavailable -RequireAudio
    $gapped = Invoke-Check (New-GappedAudioClip) 1 FAIL encoded_plan_mismatch -RequireAudio
    if ($gapped.checks.audioContinuity -or !$gapped.checks.audioDuration -or !$gapped.checks.audioStart -or
        !$gapped.checks.audioEnd -or $gapped.observed.audio.continuity.maxDiscontinuityTicks -le 1) {
        throw 'Missing interior audio must fail even when encoded bounds all match.'
    }
    $padded = Invoke-Check (New-PaddedContainerAudioClip) 1 FAIL encoded_plan_mismatch -RequireAudio
    if ($padded.checks.audioDecodedCoverage -or !$padded.checks.audioContinuity -or
        !$padded.checks.audioStart -or !$padded.checks.audioDuration -or !$padded.checks.audioEnd -or
        $padded.observed.audio.continuity.decodedSamples -ne 1600) {
        throw 'Matching container timing must not certify missing decoded audio samples.'
    }
    $oneFrameShort = Invoke-Check (New-AudioClip 'exact decoded lower bound.mp4' -Duration '0.9375' -AudioCodec alac) `
        0 PASS encoded_plan_matches -RequireAudio
    if (!$oneFrameShort.checks.audioDecodedCoverage -or $oneFrameShort.observed.audio.continuity.decodedSamples -ne 15000) {
        throw 'Decoded audio exactly one video frame short should pass.'
    }
    $missing = Invoke-Check $good 1 FAIL encoded_plan_mismatch -RequireAudio
    if ($missing.checks.audioStream -or $missing.observed.audio.streamCount -ne 0) { throw 'Video-only must not pass audio acceptance.' }
    $multi = Invoke-Check (New-AudioClip 'two audio.mp4' -AddSecondAudio $true) 1 FAIL encoded_plan_mismatch -RequireAudio
    if ($multi.checks.audioStream -or $multi.observed.audio.streamCount -ne 2) { throw 'Ambiguous audio must not pass.' }
    $short = Invoke-Check (New-AudioClip 'short audio.mp4' -Duration '0.5') 1 FAIL encoded_plan_mismatch -RequireAudio
    if (!$short.checks.audioStream -or $short.checks.audioDuration) { throw 'Short decoded audio must fail its timing check.' }
    $late = Invoke-Check (New-AudioClip 'late audio.mp4' -Offset '0.25') 1 FAIL encoded_plan_mismatch -RequireAudio
    if (!$late.checks.audioStream -or $late.checks.audioStart) { throw 'Late decoded audio must fail its start check.' }
    # Lossless audio avoids encoder priming, so both isolated 50 ms errors
    # pass at 16 fps but their 100 ms combined overrun must fail.
    $tail = Invoke-Check (New-AudioClip 'late audio end.mp4' -Offset '0.05' -Duration '1.05' -AudioCodec alac) 1 FAIL encoded_plan_mismatch -RequireAudio
    if (!$tail.checks.audioStart -or !$tail.checks.audioDuration -or $tail.checks.audioEnd) {
        throw 'Only the encoded audio end should fail for compounded timing.'
    }
    $tolerance = Invoke-Check (New-AudioClip 'one frame tail.mp4' -Duration '1.0625' -AudioCodec alac) 0 PASS encoded_plan_matches -RequireAudio
    if (!$tolerance.checks.audioEnd -or !$tolerance.observed.audio.endMatches) {
        throw 'An encoded end exactly one frame away should pass.'
    }
    $steady = Invoke-Check $good 0 PASS encoded_plan_matches -RequireFrameCadence
    if (!$steady.checks.frameCadence -or $steady.observed.cadence.decodedTimestamps -ne 16 -or
        $steady.observed.cadence.maxDeviationTicks -ne 0) { throw 'Constant cadence should attest all timestamps.' }
    $irregular = New-IrregularClip
    $null = Invoke-Check $irregular 0 PASS encoded_plan_matches
    $vfr = Invoke-Check $irregular 1 FAIL encoded_plan_mismatch -RequireFrameCadence
    if ($vfr.checks.frameCadence -or $vfr.observed.cadence.maxDeviationTicks -ne 250 -or
        !$vfr.checks.duration -or !$vfr.checks.averageRate -or !$vfr.checks.frames -or
        !$vfr.checks.dimensions) { throw 'Only the frame cadence should fail.' }
    $combined = Invoke-Check (New-AudioClip 'matched and steady.mp4') 0 PASS encoded_plan_matches -RequireAudio -RequireFrameCadence
    if (!$combined.checks.frameCadence -or !$combined.checks.audioStream) {
        throw 'Cadence and audio can be checked together.'
    }
    '26 video, optional audio, cadence and reviewed digest output probe checks PASS.'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
