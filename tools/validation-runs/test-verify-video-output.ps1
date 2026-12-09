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

function Invoke-Check([string]$File, [int]$ExpectedCode, [string]$ExpectedStatus,
    [string]$ExpectedReason, [int]$ExpectedWidth = 640, [string]$Probe = $FfprobePath) {
    $raw = & $pwsh -NoProfile -File $verify -VideoPath $File -FfprobePath $Probe -Width $ExpectedWidth -Height 352 -Fps 16 -Frames 16
    $code = $LASTEXITCODE
    $output = $raw -join [Environment]::NewLine
    $report = $output | ConvertFrom-Json -AsHashtable
    if ($code -ne $ExpectedCode -or $report.status -cne $ExpectedStatus -or
        $report.code -cne $ExpectedReason -or $report.scope -cne 'encoded-video-only') {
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
    $null = Invoke-Check $good 2 BLOCKED inputs_unavailable -Probe (Join-Path $root 'absent/ffprobe')
    '7 video output probe checks PASS.'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
