#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$BootstrapPath,
    [string]$CoreExecutable,
    [string]$AssistantExecutable,
    [string]$GpuUuid,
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

function Select-NvidiaAdapterSample([string]$output, [int]$index, [string]$expectedIdentity) {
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
        $identity = 'GPU-' + $gpuId.ToString('D')
        if (($index -lt 0 -or $index -eq $candidateIndex) -and (-not $expectedIdentity -or $identity -ceq $expectedIdentity)) {
            $eligible += @{ identity = $identity; used = $used; total = $total }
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

function Get-ObservedBusyPeak([int]$peak, [int]$used, $busyStamp, $before, $after, $retainedAssistant) {
    # Require the same retained assistant to overlap both receipts for
    # this busy sample. The memory amount remains whole-adapter only.
    if ($null -ne $before -and $before.state -ceq 'busy' -and
        $null -ne $after -and $after.state -ceq 'busy' -and (Test-ImageIdleCycle $before $after) -and
        (Test-ExactIdleStamp $busyStamp $before.atUtc) -and (Test-ExactIdleStamp $busyStamp $after.atUtc) -and
        (Test-SameAssistantRoot $retainedAssistant $before['observedAssistant']) -and
        (Test-SameAssistantRoot $retainedAssistant $after['observedAssistant'])) {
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

function Test-AssistantRoot($observation) {
    return ($observation -is [Collections.IDictionary] -and $observation.Count -eq 2 -and
        (Test-ShortlistInt $observation['processId']) -and $observation['processId'] -gt 0 -and
        $observation['processId'] -le [int]::MaxValue -and (Test-ShortlistInt $observation['startUtcTicks']) -and
        $observation['startUtcTicks'] -gt 0 -and $observation['startUtcTicks'] -le [DateTime]::MaxValue.Ticks)
}

function Test-SameAssistantRoot($expected, $actual) {
    return ((Test-AssistantRoot $expected) -and (Test-AssistantRoot $actual) -and
        $expected['processId'] -eq $actual['processId'] -and $expected['startUtcTicks'] -eq $actual['startUtcTicks'])
}

function Test-ConfirmedNativeAssistantExit($expected, $terminal, $independentExit) {
    return ($null -ne $terminal -and $terminal.state -ceq 'released' -and
        $terminal.assistantUnloaded -is [bool] -and $terminal.assistantUnloaded -and
        (Test-SameAssistantRoot $expected $terminal['exitedAssistant']) -and
        $independentExit -is [bool] -and $independentExit)
}

try {
    . (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
    Assert-PaRuXNativeWindowsAmd64
} catch { Complete-Observation 'NOT RUN' 'native-windows-amd64-required' 2 }
$expectedGpuId = [guid]::Empty
if (-not $ConfiguredForTest -or -not $BootstrapPath -or -not $CoreExecutable -or -not $AssistantExecutable -or
    $GpuUuid -notmatch '^GPU-[a-fA-F0-9-]{36}$' -or
    -not [guid]::TryParseExact($GpuUuid.Substring(4), 'D', [ref]$expectedGpuId) -or $expectedGpuId -eq [guid]::Empty) {
    Write-Information 'Keep PaRuX open, GPU otherwise idle, with Gaming off and the local media assistant configured. Supply the reviewed Core/assistant executable paths and NVIDIA GPU UUID. Wait for ARMED before the single image job.' -InformationAction Continue
    Complete-Observation 'NOT RUN' 'operator-preconditions-not-acknowledged' 2
}

. (Join-Path $PSScriptRoot 'reviewed-local-observation.ps1')
$client = $null; $assistant = $null; $assistantIdentity = $null
try {
    Add-Type -Path @((Join-Path $PSScriptRoot '../../src/PaRuX.Server/ConnectedPeerAttestation.cs'),
        (Join-Path $PSScriptRoot 'review-shortlist-attested-peer.cs')) -CompilerOptions '/nullable:enable'
    $expectedImage = Get-FixedShortlistFile $AssistantExecutable
    if ($expectedImage.Name -ine 'llama-server.exe') { Complete-Observation 'NOT RUN' 'reviewed-assistant-image-required' 2 }
    $peer = Read-ReviewedShortlistPeer $BootstrapPath $CoreExecutable
    if (-not (Test-SameShortlistPeer $peer (Read-ReviewedShortlistPeer $BootstrapPath $CoreExecutable))) {
        Complete-Observation 'NOT RUN' 'reviewed-core-changed' 2
    }
    $handler = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::CreateHandler(
        $peer.uri.Port, $peer.pid, $peer.start, $peer.image)
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(5)
    $route = [uri]::new($peer.uri, '/api/v1/media/idle-release?observeAssistant=true')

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
        if (-not (Test-SameShortlistPeer $peer (Read-ReviewedShortlistPeer $BootstrapPath $CoreExecutable))) {
            Complete-Observation 'NOT RUN' 'reviewed-core-changed' 2
        }
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $route)
        $budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
        try {
            $request.Headers.Add('X-PaRuX-Token', $peer.token)
            $response = $client.SendAsync($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $budget.Token).GetAwaiter().GetResult()
            try { $json = Read-ShortlistResponseEnvelope $response $budget.Token 4096 }
            finally { $response.Dispose() }
        } finally { $request.Dispose(); $budget.Dispose() }
        if (-not (Test-SameShortlistPeer $peer (Read-ReviewedShortlistPeer $BootstrapPath $CoreExecutable))) {
            Complete-Observation 'NOT RUN' 'reviewed-core-changed' 2
        }
        if (-not (Test-ShortlistInt $json['assistantObservationVersion']) -or $json['assistantObservationVersion'] -ne 1) {
            Complete-Observation 'NOT RUN' 'core-assistant-observation-protocol-required' 2
        }
        if (-not $json.ContainsKey('observationScope') -or -not $json.ContainsKey('cycle') -or -not $json.ContainsKey('imageCycle')) {
            Complete-Observation 'NOT RUN' 'core-media-cycle-receipts-required' 2
        }
        if ($json['state'] -cnotin @('idle', 'busy', 'armed', 'released', 'partially-released', 'not-released', 'skipped', 'failed') -or
            ($null -ne $json['imageCycle'] -and $json['imageCycle'] -isnot [bool]) -or
            ($null -ne $json['assistantUnloaded'] -and $json['assistantUnloaded'] -isnot [bool]) -or
            ($null -ne $json['cachedModelsReleased'] -and $json['cachedModelsReleased'] -isnot [bool]) -or
            ($json.ContainsKey('observedAssistant') -and -not (Test-AssistantRoot $json['observedAssistant'])) -or
            ($json.ContainsKey('exitedAssistant') -and -not (Test-AssistantRoot $json['exitedAssistant']))) {
            throw 'Unexpected idle status schema.'
        }
        return ,$json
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
        return (Select-NvidiaAdapterSample $output $GpuIndex ('GPU-' + $expectedGpuId.ToString('D')))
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
        if ($state.state -cin @('busy','armed') -and $state['observedAssistant']) {
            if ($null -eq $assistant) {
                if (-not (Test-ImageIdleCycle $state $state) -or $state.observationScope -cne $baselineAnchor.observationScope) {
                    Complete-Observation 'NOT RUN' 'assistant-outside-reviewed-image-cycle' 2
                }
                $assistantIdentity = $state['observedAssistant']
                $assistant = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::ObserveAssistant(
                    [int]$assistantIdentity['processId'], [long]$assistantIdentity['startUtcTicks'], $expectedImage.FullName)
            } elseif (-not (Test-SameAssistantRoot $assistantIdentity $state['observedAssistant'])) {
                Complete-Observation 'NOT RUN' 'reviewed-assistant-changed' 2
            }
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
            if ($null -ne $assistant) {
                $peak = Get-ObservedBusyPeak $peak $gpu.used $busyStamp $state $afterGpu $assistantIdentity
            }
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
        vramScope = 'whole-adapter-only'; peakScope = 'busy bracket with exact retained assistant observed at both endpoints'
        assistantProcessVram = 'NOT RUN'
    }
    if ($state.assistantUnloaded -eq $false -or $state.cachedModelsReleased -eq $false -or $state.state -ceq 'failed') {
        Complete-Observation 'FAIL' 'core-did-not-confirm-both-releases' 1 $sample
    }
    if ($state.assistantUnloaded -ne $true -or $state.cachedModelsReleased -ne $true -or ($peak - $base) -lt 384) {
        Complete-Observation 'NOT RUN' 'no-provable-resident-assistant-and-vram-rise' 2 $sample
    }
    if ($timing.state -ceq 'early') { Complete-Observation 'FAIL' 'release-observed-before-shared-timeout' 1 $sample }
    if ($timing.state -cne 'confirmed') { Complete-Observation 'NOT RUN' 'shared-timeout-measurement-unconfirmed' 2 $sample }
    if ($null -eq $assistant -or -not (Test-ConfirmedNativeAssistantExit $assistantIdentity $state ($assistant.ReadPositiveExit()))) {
        Complete-Observation 'NOT RUN' 'exact-native-assistant-exit-unconfirmed' 2 $sample
    }
    $sample['assistantRootExit'] = 'observed-on-retained-handle'
    $releasedReceipt = $state
    $after = @(for ($i = 0; $i -lt 3; $i++) {
        $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock $sample
        $stateBefore = Read-IdleStatus
        $gpu = Read-Vram
        $stateAfter = Read-IdleStatus
        $checkpoint = Update-ObservationCheckpoint $checkpoint $observationClock $sample
        if (-not (Test-PostReleaseVramSample $releasedReceipt $device $total $stateBefore $gpu $stateAfter) -or
            -not (Test-ConfirmedNativeAssistantExit $assistantIdentity $stateBefore ($assistant.ReadPositiveExit())) -or
            -not (Test-ConfirmedNativeAssistantExit $assistantIdentity $stateAfter ($assistant.ReadPositiveExit()))) {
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
    if ($null -ne $assistant) { $assistant.Dispose() }
    if ($null -ne $client) { $client.Dispose() }
}
