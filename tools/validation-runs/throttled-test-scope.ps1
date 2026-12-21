# Testable source identity and CPU budget for the native Windows batch runner.
function Get-PaRuXThrottledSource {
    param([Parameter(Mandatory)][string]$Repo, [switch]$NoOptionalLocks)
    [string[]]$gitOptions = @()
    if ($NoOptionalLocks) { $gitOptions += @('--no-optional-locks', '-c', 'core.fsmonitor=false') }
    $head = @(& git @gitOptions -C $Repo rev-parse --verify HEAD)
    if ($LASTEXITCODE -ne 0 -or $head.Count -ne 1 -or $head[0] -cnotmatch '^[0-9a-f]{40}$') {
        throw 'Cannot identify the exact source commit for this batch.'
    }
    $status = @(& git @gitOptions -C $Repo status --porcelain --untracked-files=normal)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read the source checkout status for this batch.' }
    [pscustomobject]@{ Commit = $head[0]; Clean = ($status.Count -eq 0) }
}

function Get-PaRuXThrottleOutputPath {
    param([Parameter(Mandatory)]$Source, [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug')
    if ($Source.Clean) {
        # The prior default lane remains reusable as before; Release/x64 evidence has its own identity.
        $suffix = if ($Configuration -eq 'Release') { '-release-x64' } else { '' }
        return ".ai/artifacts/throttled-tests/$($Source.Commit)$suffix"
    }
    return ".ai/artifacts/throttled-tests/diagnostic-$([Guid]::NewGuid().ToString('N'))"
}

function Assert-PaRuXThrottledSourceUnchanged {
    param([Parameter(Mandatory)][string]$Repo, [Parameter(Mandatory)]$Expected)
    $current = Get-PaRuXThrottledSource -Repo $Repo
    # A dirty diagnostic does not certify source contents, even when its HEAD
    # is unchanged. It never reads or writes reusable markers.
    if ($current.Commit -cne $Expected.Commit -or ($Expected.Clean -and -not $current.Clean)) {
        throw 'The source changed during throttled validation; do not reuse this batch result.'
    }
}

function Select-PaRuXThrottledCpuMask {
    param([Parameter(Mandatory)][long]$AllowedMask, [ValidateRange(1, 64)][int]$Cores)
    [long]$mask = 0
    $count = 0
    for ($i = 0; $i -lt 64 -and $count -lt $Cores; $i++) {
        [long]$bit = [long]1 -shl $i
        if (($AllowedMask -band $bit) -eq 0) { continue }
        $mask = $mask -bor $bit
        $count++
    }
    if ($count -eq 0) { throw 'No eligible logical processors are available.' }
    [pscustomobject]@{ Mask = $mask; Count = $count }
}

# A nonblocking process-spanning lease serializes cooperating full server runs.
function Enter-PaRuXThrottledRun {
    param([Parameter(Mandatory)][string]$Name)
    $gate = [Threading.Mutex]::new($false, $Name)
    $ownsGate = $false
    try {
        try {
            $ownsGate = $gate.WaitOne(0)
        } catch [Threading.AbandonedMutexException] {
            # WaitOne transfers an abandoned mutex to its caller. Do not retain it:
            # the previous execution might have left child processes alive.
            $gate.ReleaseMutex()
            throw 'The prior full server runner disappeared. Check for remaining build or test processes before retrying.'
        }
        if (-not $ownsGate) { throw 'Another throttled full server run is active. Wait for it before retrying.' }
        return $gate
    } finally {
        if (-not $ownsGate) { $gate.Dispose() }
    }
}


# Release the current phase once, even when an earlier handoff already cleared it.
function Exit-PaRuXThrottledRun {
    param([Parameter(Mandatory)][ref]$Lease)
    $owned = $Lease.Value
    $Lease.Value = $null
    if ($null -eq $owned) { return }
    try { $owned.ReleaseMutex() }
    finally { $owned.Dispose() }
}
