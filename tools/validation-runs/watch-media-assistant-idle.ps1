#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$BootstrapPath,
    [ValidateRange(-1, 15)][int]$GpuIndex = -1,
    [switch]$ConfiguredForTest,
    [switch]$TwoImageJobs
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Complete-Observation([string]$state, [string]$reason, [int]$code, [hashtable]$sample = @{}) {
    [ordered]@{
        scenario = 'media-assistant-shared-idle-vram'
        status = $state
        reason = $reason
        measured = $sample
    } | ConvertTo-Json -Compress -Depth 4
    exit $code
}

function Get-IdleStampTicks($value) {
    if ($value -is [datetime]) {
        if ($value.Kind -eq [DateTimeKind]::Utc) { return $value.Ticks }
        return $null
    }
    # PowerShell versions that retain ISO timestamps as strings must preserve all ticks.
    if ($value -isnot [string] -or $value -cnotmatch '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:[.]\d{1,7})?Z$') { return $null }
    $parsed = [datetime]::MinValue
    if ([datetime]::TryParse($value, [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::RoundtripKind, [ref]$parsed)) { return $parsed.Ticks }
    return $null
}

function Test-ExactIdleStamp($expected, $observed) {
    if ($expected -is [datetime]) {
        return ($observed -is [datetime] -and $expected.Kind -eq [DateTimeKind]::Utc -and
            $observed.Kind -eq $expected.Kind -and $observed.Ticks -eq $expected.Ticks)
    }
    return ($expected -is [string] -and $observed -is [string] -and $observed -ceq $expected -and
        $null -ne (Get-IdleStampTicks $expected))
}

function Test-IdleStampAfter($later, $earlier) {
    if ($null -eq $later -or $null -eq $earlier -or $later.GetType() -ne $earlier.GetType()) { return $false }
    $first = Get-IdleStampTicks $earlier
    $second = Get-IdleStampTicks $later
    return ($null -ne $first -and $null -ne $second -and $second -gt $first)
}

function Get-SharedIdleTiming($armedStamp, $releaseStamp, [double]$observedSeconds) {
    if (-not (Test-IdleStampAfter $releaseStamp $armedStamp) -or
        -not [double]::IsFinite($observedSeconds) -or $observedSeconds -lt 0) {
        return @{ state = 'unconfirmed'; seconds = $null }
    }
    $seconds = ((Get-IdleStampTicks $releaseStamp) - (Get-IdleStampTicks $armedStamp)) /
        [double][TimeSpan]::TicksPerSecond
    # Receipts are wall-clock observations. Require them to agree with the
    # independent monotonic polling interval within bounded polling jitter.
    if ([Math]::Abs($seconds - $observedSeconds) -gt 20) {
        return @{ state = 'unconfirmed'; seconds = $seconds }
    }
    if ($seconds -lt 600 -and $observedSeconds -lt 590) {
        return @{ state = 'early'; seconds = $seconds }
    }
    if ($seconds -lt 600 -or $observedSeconds -lt 590) {
        return @{ state = 'unconfirmed'; seconds = $seconds }
    }
    return @{ state = 'confirmed'; seconds = $seconds }
}

function Test-ContinuousObservation([double]$beforeSeconds, [double]$afterSeconds,
    [datetime]$beforeUtc, [datetime]$afterUtc) {
    if (-not [double]::IsFinite($beforeSeconds) -or -not [double]::IsFinite($afterSeconds) -or
        $beforeSeconds -lt 0 -or $beforeUtc.Kind -ne [DateTimeKind]::Utc -or
        $afterUtc.Kind -ne [DateTimeKind]::Utc) { return $false }
    $monotonicGap = $afterSeconds - $beforeSeconds
    $wallGap = ($afterUtc - $beforeUtc).TotalSeconds
    # A 20-second bracket allows the normal poll delay and bounded queries,
    # but does not credit suspend, scheduler stalls or clock discontinuities.
    return ($monotonicGap -ge 0 -and $monotonicGap -le 20 -and $wallGap -ge 0 -and $wallGap -le 20)
}

function Update-ObservationCheckpoint($previous, [Diagnostics.Stopwatch]$clock, [hashtable]$sample = @{}) {
    $next = @{ seconds = $clock.Elapsed.TotalSeconds; utc = [datetime]::UtcNow }
    if (-not (Test-ContinuousObservation $previous.seconds $next.seconds $previous.utc $next.utc)) {
        Complete-Observation 'NOT RUN' 'observation-gap-or-clock-discontinuity' 2 $sample
    }
    return $next
}

function Select-NvidiaAdapterSample([string]$output, [int]$index) {
    $observedIndices = [Collections.Generic.HashSet[int]]::new()
    $observedUuids = [Collections.Generic.HashSet[guid]]::new()
    $eligible = @()
    foreach ($line in ($output -split '\r?\n' | Where-Object { $_.Trim() })) {
        if ($line -cnotmatch '^\s*(\d{1,2})\s*,\s*GPU-([a-fA-F0-9-]{36})\s*,\s*(\d{1,6})\s*,\s*(\d{1,6})\s*$') {
            throw 'Invalid GPU measurement.'
        }
        $gpuId = [guid]::Empty
        $candidateIndex, $used, $total = [int]$Matches[1], [int]$Matches[3], [int]$Matches[4]
        if (-not [guid]::TryParseExact($Matches[2], 'D', [ref]$gpuId) -or $gpuId -eq [guid]::Empty -or
            -not $observedIndices.Add($candidateIndex) -or -not $observedUuids.Add($gpuId) -or
            $used -lt 0 -or $total -le 0 -or $used -gt $total) {
            throw 'Invalid or ambiguous GPU measurement.'
        }
        if ($index -lt 0 -or $index -eq $candidateIndex) {
            $eligible += @{ identity = 'GPU-' + $gpuId.ToString('D'); used = $used; total = $total }
        }
    }
    if ($eligible.Count -ne 1) { throw 'A unique NVIDIA adapter is required.' }
    return $eligible[0]
}

function Test-SameIdleCycle($expected, $observed, [switch]$AllowNoCycle) {
    if ($null -eq $expected -or $null -eq $observed -or
        $expected.observationScope -isnot [string] -or $observed.observationScope -isnot [string] -or
        $expected.observationScope -cne $observed.observationScope) { return $false }
    $scope = [guid]::Empty
    if (-not [guid]::TryParseExact($expected.observationScope, 'D', [ref]$scope) -or $scope -eq [guid]::Empty) { return $false }
    if ($null -eq $expected.cycle -and $null -eq $observed.cycle) { return [bool]$AllowNoCycle }
    foreach ($cycle in @($expected.cycle, $observed.cycle)) {
        if (($cycle -isnot [int] -and $cycle -isnot [long]) -or $cycle -le 0) { return $false }
    }
    return $expected.cycle -eq $observed.cycle
}

function Test-ImageIdleCycle($expected, $observed) {
    return ((Test-SameIdleCycle $expected $observed) -and
        $expected.imageCycle -is [bool] -and $expected.imageCycle -and
        $observed.imageCycle -is [bool] -and $observed.imageCycle)
}

# The second job must begin under the same Core before the first timer
# could expire. The coordinator increments once for the first job's release
# and once for the next acquisition. A larger gap leaves unobserved work and
# cannot isolate the two-image test (even if the intervening work was benign).
function Test-SecondImageCycle($first, $next, $firstArmedStamp, [double]$observedSeconds) {
    if ($null -eq $first -or $null -eq $next -or $first.state -cne 'busy' -or $next.state -cne 'busy' -or
        $first.observationScope -cne $next.observationScope -or
        -not (Test-ImageIdleCycle $first $first) -or -not (Test-ImageIdleCycle $next $next) -or
        $next.cycle -le $first.cycle -or ($next.cycle - $first.cycle) -ne 2 -or
        -not (Test-IdleStampAfter $firstArmedStamp $first.atUtc) -or
        -not (Test-IdleStampAfter $next.atUtc $firstArmedStamp) -or
        -not [double]::IsFinite($observedSeconds) -or $observedSeconds -lt 0 -or $observedSeconds -gt 80) {
        return $false
    }
    $seconds = ((Get-IdleStampTicks $next.atUtc) - (Get-IdleStampTicks $firstArmedStamp)) /
        [double][TimeSpan]::TicksPerSecond
    return ($seconds -le 60 -and [Math]::Abs($seconds - $observedSeconds) -le 20)
}

function Get-ObservedBusyPeak([int]$peak, [int]$used, $busyStamp, $before, $after) {
    # Total adapter VRAM, not memory attributed to the assistant or a specific process.
    if ($null -ne $before -and $before.state -ceq 'busy' -and
        $null -ne $after -and $after.state -ceq 'busy' -and (Test-ImageIdleCycle $before $after) -and
        (Test-ExactIdleStamp $busyStamp $before.atUtc) -and (Test-ExactIdleStamp $busyStamp $after.atUtc)) {
        return [Math]::Max($peak, $used)
    }
    return $peak
}

function Get-ExplicitIdleStartTransition($snapshot) {
    if ($snapshot -is [System.Collections.IDictionary]) { return $snapshot['explicitIdleStartTransition'] }
    $property = $snapshot.PSObject.Properties['explicitIdleStartTransition']
    if ($null -ne $property) { return $property.Value }
    return $null
}

function Test-QuiescentBaselinePair($before, $after) {
    if ($null -eq $before -or $null -eq $after -or $before.state -cne $after.state -or
        $before.state -cnotin @('idle', 'released', 'partially-released', 'not-released', 'skipped', 'failed')) { return $false }
    if (-not (Test-SameIdleCycle $before $after -AllowNoCycle)) { return $false }
    if ($before.imageCycle -cne $after.imageCycle -or $before.assistantUnloaded -cne $after.assistantUnloaded -or
        $before.cachedModelsReleased -cne $after.cachedModelsReleased) { return $false }
    $startBefore = Get-ExplicitIdleStartTransition $before
    $startAfter = Get-ExplicitIdleStartTransition $after
    if ($before.state -ceq 'idle') {
        foreach ($observation in @($before, $after)) {
            if ($null -ne $observation.cycle -or $null -ne $observation.imageCycle -or
                $null -ne $observation.assistantUnloaded -or $null -ne $observation.cachedModelsReleased) { return $false }
        }
        if ($null -eq $startBefore -and $null -eq $startAfter) {
            return ($null -eq $before.atUtc -and $null -eq $after.atUtc)
        }
        foreach ($transition in @($startBefore, $startAfter)) {
            if (($transition -isnot [int] -and $transition -isnot [long]) -or $transition -le 0) { return $false }
        }
        # A preparatory explicit start is quiescent, but a second start in the
        # same clock tick is a different observation and invalidates the baseline.
        return ($startBefore -eq $startAfter -and (Test-ExactIdleStamp $before.atUtc $after.atUtc))
    }
    return ($null -eq $startBefore -and $null -eq $startAfter -and (Test-ExactIdleStamp $before.atUtc $after.atUtc))
}

function Test-PostReleaseVramSample($receipt, [string]$adapterIdentity, [int]$adapterTotal, $before, $gpu, $after) {
    if ($null -eq $before -or $null -eq $after -or $null -eq $gpu -or
        $gpu.identity -cne $adapterIdentity -or $gpu.total -ne $adapterTotal) { return $false }

    # A terminal result is not owned by a later transition, even if its memory fits.
    foreach ($status in @($before, $after)) {
        if ($status.state -cne 'released' -or -not (Test-ImageIdleCycle $receipt $status) -or
            -not (Test-ExactIdleStamp $receipt.atUtc $status.atUtc) -or
            $status.assistantUnloaded -isnot [bool] -or -not $status.assistantUnloaded -or
            $status.cachedModelsReleased -isnot [bool] -or -not $status.cachedModelsReleased) { return $false }
    }
    return $true
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    Complete-Observation 'NOT RUN' 'native-windows-required' 2
}
if (-not $ConfiguredForTest -or -not $BootstrapPath) {
    Write-Information 'Keep PaRuX open with its local media assistant configured. Stop other GPU jobs, keep Gaming Mode off, and rerun with the current local Core bootstrap file and -ConfiguredForTest. Wait for ARMED before starting one image job. Do not start a game, chat or another media job during observation.' -InformationAction Continue
    Complete-Observation 'NOT RUN' 'operator-preconditions-not-acknowledged' 2
}

$client = $null
try {
    # Never use a proxy or follow a redirect with the private desktop credential.
    # The operator supplies their own local Core bootstrap file; never echo it or its fields.
    $path = [IO.Path]::GetFullPath($BootstrapPath)
    if (-not [IO.Path]::IsPathFullyQualified($BootstrapPath) -or $path -notmatch '^[A-Za-z]:\\') {
        Complete-Observation 'NOT RUN' 'fixed-local-bootstrap-required' 2
    }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($path))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed) { Complete-Observation 'NOT RUN' 'fixed-local-bootstrap-required' 2 }
    $file = [IO.FileInfo]::new($path)
    if (-not $file.Exists -or (([long]$file.Attributes -band 0x00441400) -ne 0)) {
        Complete-Observation 'NOT RUN' 'fixed-local-bootstrap-required' 2
    }
    for ($dir = $file.Directory; $null -ne $dir; $dir = $dir.Parent) {
        if (([long]$dir.Attributes -band 0x00441400) -ne 0) {
            Complete-Observation 'NOT RUN' 'fixed-local-bootstrap-required' 2
        }
    }
    $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 2 -or $stream.Length -gt 4096) { Complete-Observation 'NOT RUN' 'invalid-bootstrap' 2 }
        $bytes = [byte[]]::new([int]$stream.Length)
        $stream.ReadExactly($bytes)
        $boot = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    } finally { $stream.Dispose() }
    if ([string]$boot.endpoint -cnotmatch '^http://127[.]0[.]0[.]1:[0-9]{2,5}/?$') {
        Complete-Observation 'NOT RUN' 'invalid-local-control-endpoint' 2
    }
    $endpoint = [uri]$boot.endpoint
    $token = [string]$boot.token
    if (-not $endpoint.IsAbsoluteUri -or $endpoint.Scheme -cne 'http' -or $endpoint.DnsSafeHost -cne '127.0.0.1' -or
        $endpoint.Port -le 0 -or $endpoint.AbsolutePath -cne '/' -or $endpoint.UserInfo -or $endpoint.Query -or
        $endpoint.Fragment -or $token -cnotmatch '^[A-Za-z0-9._-]{16,512}$') {
        Complete-Observation 'NOT RUN' 'invalid-local-control-endpoint' 2
    }
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseProxy = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(5)
    $client.MaxResponseContentBufferSize = 4096
    $client.DefaultRequestHeaders.Add('X-PaRuX-Token', $token)
    $route = [uri]::new($endpoint, '/api/v1/media/idle-release')

    $smi = $null
    foreach ($candidate in @((Join-Path $env:SystemRoot 'System32\nvidia-smi.exe'), (Join-Path $env:ProgramFiles 'NVIDIA Corporation\NVSMI\nvidia-smi.exe'))) {
        if ((Test-Path -LiteralPath $candidate -PathType Leaf) -and
            (Get-AuthenticodeSignature -LiteralPath $candidate).Status -eq 'Valid') {
            $smi = $candidate
            break
        }
    }
    if (-not $smi) { Complete-Observation 'NOT RUN' 'trusted-nvidia-query-not-available' 2 }

    function Read-IdleStatus {
        $json = $client.GetStringAsync($route).GetAwaiter().GetResult() | ConvertFrom-Json
        if ($null -eq $json -or -not $json.PSObject.Properties['observationScope'] -or -not $json.PSObject.Properties['cycle'] -or -not $json.PSObject.Properties['imageCycle']) {
            Complete-Observation 'NOT RUN' 'core-media-cycle-receipts-required' 2
        }
        if ($json.state -cnotin @('idle', 'busy', 'armed', 'released', 'partially-released', 'not-released', 'skipped', 'failed') -or
            ($null -ne $json.imageCycle -and $json.imageCycle -isnot [bool]) -or
            ($null -ne $json.assistantUnloaded -and $json.assistantUnloaded -isnot [bool]) -or
            ($null -ne $json.cachedModelsReleased -and $json.cachedModelsReleased -isnot [bool])) {
            throw 'Unexpected idle status schema.'
        }
        return $json
    }
    function Read-Vram {
        $start = [Diagnostics.ProcessStartInfo]::new($smi)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.ArgumentList.Add('--query-gpu=index,uuid,memory.used,memory.total')
        $start.ArgumentList.Add('--format=csv,noheader,nounits')
        $process = [Diagnostics.Process]::Start($start)
        try {
            $read = $process.StandardOutput.ReadToEndAsync()
            $err = $process.StandardError.ReadToEndAsync()
            if (-not $process.WaitForExit(4000)) {
                # Terminate only the read-only helper launched by this script.
                $process.Kill()
                throw 'NVIDIA query timed out.'
            }
            if ($process.ExitCode -ne 0 -or $err.GetAwaiter().GetResult().Length -gt 4096) {
                throw 'NVIDIA query failed.'
            }
            $output = $read.GetAwaiter().GetResult()
            if ($output.Length -gt 4096) { throw 'Unexpected NVIDIA response.' }
        } finally { $process.Dispose() }
        return (Select-NvidiaAdapterSample $output $GpuIndex)
    }

    $observationClock = [Diagnostics.Stopwatch]::StartNew()
    $checkpoint = @{ seconds = $observationClock.Elapsed.TotalSeconds; utc = [datetime]::UtcNow }
    $baselineAnchor = Read-IdleStatus
    $baseline = @(for ($i = 0; $i -lt 5; $i++) {
        $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock
        $before = Read-IdleStatus
        if (-not (Test-QuiescentBaselinePair $baselineAnchor $before)) {
            Complete-Observation 'NOT RUN' 'media-baseline-interrupted' 2
        }
        $gpu = Read-Vram
        $after = Read-IdleStatus
        $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock
        if (-not (Test-QuiescentBaselinePair $baselineAnchor $after)) {
            Complete-Observation 'NOT RUN' 'media-baseline-interrupted' 2
        }
        $gpu
        if ($i -lt 4) { Start-Sleep -Seconds 2 }
    })
    $device = $baseline[0].identity
    $total = $baseline[0].total
    if (@($baseline | Where-Object { $_.identity -cne $device -or $_.total -ne $total }).Count -ne 0) {
        Complete-Observation 'NOT RUN' 'adapter-changed-during-baseline' 2
    }
    $ordered = @($baseline | ForEach-Object { $_.used } | Sort-Object)
    if (($ordered[-1] - $ordered[0]) -gt 128) { Complete-Observation 'NOT RUN' 'unstable-vram-baseline' 2 }
    $base = [int]$ordered[2]
    $peak = $base
    if ($TwoImageJobs) {
        Write-Information 'ARMED. Start the first local image job in PaRuX. Wait for SECOND IMAGE before starting another job.' -InformationAction Continue
    } else {
        Write-Information 'ARMED. Start one local image job through PaRuX now, then leave PaRuX and the GPU idle.' -InformationAction Continue
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $busyAt = $null
    $busyStamp = $null
    $busyReceipt = $null
    $armedAt = $null
    $armedStamp = $null
    $secondImageObserved = $false
    while ($clock.Elapsed.TotalSeconds -lt $(if ($TwoImageJobs) { 1700 } else { 1250 })) {
        $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock
        $seconds = $clock.Elapsed.TotalSeconds
        $state = Read-IdleStatus
        $gpu = Read-Vram
        $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock
        if ($gpu.identity -cne $device -or $gpu.total -ne $total) {
            Complete-Observation 'NOT RUN' 'adapter-changed' 2
        }
        if ($state.state -ceq 'busy') {
            if ($null -ne $armedAt) {
                if (-not $TwoImageJobs -or $secondImageObserved -or
                    -not (Test-SecondImageCycle $busyReceipt $state $armedStamp ($seconds - $armedAt))) {
                    Complete-Observation 'NOT RUN' 'another-media-job-started' 2
                }
                $secondImageObserved = $true
                $busyAt = $busyStamp = $busyReceipt = $armedAt = $armedStamp = $null
                # Only the last job may supply the VRAM rise for the final verdict.
                $peak = $base
            }
            if ($null -eq $busyAt) {
                $busyAt = $seconds
                $busyStamp = $state.atUtc
                $busyReceipt = $state
                if ($state.observationScope -cne $baselineAnchor.observationScope -or
                    -not (Test-ImageIdleCycle $busyReceipt $state) -or (Test-SameIdleCycle $baselineAnchor $state)) {
                    Complete-Observation 'NOT RUN' 'new-media-cycle-unconfirmed' 2
                }
            }
            if (-not (Test-ImageIdleCycle $busyReceipt $state) -or -not (Test-ExactIdleStamp $busyStamp $state.atUtc)) {
                Complete-Observation 'NOT RUN' 'busy-event-unavailable-or-replaced' 2
            }
            $afterGpu = Read-IdleStatus
            $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock
            if ($afterGpu.state -ceq 'busy' -and (-not (Test-ImageIdleCycle $busyReceipt $afterGpu) -or
                -not (Test-ExactIdleStamp $busyStamp $afterGpu.atUtc))) {
                Complete-Observation 'NOT RUN' 'busy-event-unavailable-or-replaced' 2
            }
            $peak = Get-ObservedBusyPeak $peak $gpu.used $busyStamp $state $afterGpu
        } elseif ($state.state -ceq 'armed' -and $null -ne $busyAt) {
            if (-not (Test-ImageIdleCycle $busyReceipt $state) -or -not (Test-IdleStampAfter $state.atUtc $busyStamp)) {
                Complete-Observation 'NOT RUN' 'idle-window-timestamp-unconfirmed' 2
            }
            if ($null -eq $armedAt) {
                $armedAt = $seconds
                $armedStamp = $state.atUtc
                if ($TwoImageJobs -and -not $secondImageObserved) {
                    Write-Information 'SECOND IMAGE. Start exactly one more local image job within 60 seconds, then leave PaRuX and the GPU idle.' -InformationAction Continue
                }
            } elseif (-not (Test-ExactIdleStamp $armedStamp $state.atUtc)) {
                Complete-Observation 'NOT RUN' 'idle-window-replaced' 2
            }
        } elseif ($null -ne $armedAt) {
            if ($TwoImageJobs -and -not $secondImageObserved) {
                Complete-Observation 'NOT RUN' 'second-image-cycle-not-observed' 2
            }
            if ($state.state -cin @('failed', 'not-released', 'partially-released', 'released')) { break }
            Complete-Observation 'NOT RUN' 'release-not-observed' 2
        }
        if (($null -eq $busyAt -and $seconds -gt 180) -or
            ($null -ne $busyAt -and $null -eq $armedAt -and ($seconds - $busyAt) -gt 360) -or
            ($null -ne $armedAt -and $TwoImageJobs -and -not $secondImageObserved -and ($seconds - $armedAt) -gt 80) -or
            ($null -ne $armedAt -and ($seconds - $armedAt) -gt 720)) {
            Complete-Observation 'NOT RUN' 'phase-timeout' 2
        }
        Start-Sleep -Seconds 2
    }
    if ($null -eq $armedAt -or $state.state -cnotin @('failed', 'not-released', 'partially-released', 'released')) {
        Complete-Observation 'NOT RUN' 'release-not-observed' 2
    }
    if (-not (Test-ImageIdleCycle $busyReceipt $state) -or -not (Test-IdleStampAfter $state.atUtc $armedStamp)) {
        Complete-Observation 'NOT RUN' 'release-timestamp-unconfirmed' 2
    }
    $elapsed = $seconds - $armedAt
    $timing = Get-SharedIdleTiming $armedStamp $state.atUtc $elapsed
    $sample = @{
        baselineMib = $base; peakMib = $peak; observedIdleSeconds = [int][Math]::Floor($elapsed)
        receiptIdleSeconds = $timing.seconds; imageCycles = $(if ($secondImageObserved) { 2 } else { 1 })
        vramScope = 'whole-adapter-only'; assistantProcessVram = 'NOT RUN'
    }
    if ($state.assistantUnloaded -eq $false -or $state.cachedModelsReleased -eq $false -or $state.state -ceq 'failed') {
        Complete-Observation 'FAIL' 'core-did-not-confirm-both-releases' 1 $sample
    }
    if ($state.assistantUnloaded -ne $true -or $state.cachedModelsReleased -ne $true -or ($peak - $base) -lt 384) {
        Complete-Observation 'NOT RUN' 'no-provable-resident-assistant-and-vram-rise' 2 $sample
    }
    if ($timing.state -ceq 'early') { Complete-Observation 'FAIL' 'release-observed-before-shared-timeout' 1 $sample }
    if ($timing.state -cne 'confirmed') { Complete-Observation 'NOT RUN' 'shared-timeout-measurement-unconfirmed' 2 $sample }
    $releasedReceipt = $state
    $after = @(for ($i = 0; $i -lt 3; $i++) {
        $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock $sample
        $stateBefore = Read-IdleStatus
        $gpu = Read-Vram
        $stateAfter = Read-IdleStatus
        $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock $sample
        if (-not (Test-PostReleaseVramSample $releasedReceipt $device $total $stateBefore $gpu $stateAfter)) {
            Complete-Observation 'NOT RUN' 'post-release-observation-interrupted' 2 $sample
        }
        $gpu.used
        if ($i -lt 2) { Start-Sleep -Seconds 2 }
    })
    $sample['postReleaseMaxMib'] = [int]($after | Measure-Object -Maximum).Maximum
    if ($sample.postReleaseMaxMib -gt ($base + 256)) { Complete-Observation 'FAIL' 'vram-did-not-return-to-baseline-tolerance' 1 $sample }
    Complete-Observation 'PASS' 'shared-release-and-baseline-vram-observed' 0 $sample
} catch {
    Complete-Observation 'NOT RUN' 'observation-unavailable' 2
} finally {
    if ($null -ne $client) { $client.Dispose() }
}
