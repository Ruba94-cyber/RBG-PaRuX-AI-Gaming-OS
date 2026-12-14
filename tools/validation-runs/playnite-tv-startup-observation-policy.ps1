# Synthetic-testable observer state. Inputs are observations, never launch or settings commands.
function New-PlayniteTvPlacementDwell {
    @{ since = $null; last = $null; windowIdentity = 0L }
}

function Update-PlayniteTvPlacementDwell {
    param([hashtable]$State, [bool]$Matching, [double]$Seconds, [long]$WindowIdentity)
    if (-not $Matching -or $WindowIdentity -eq 0 -or [double]::IsNaN($Seconds) -or [double]::IsInfinity($Seconds) -or $Seconds -lt 0) {
        $State.since = $null
        $State.last = $null
        $State.windowIdentity = 0L
        return $false
    }

    # The observer polls every 300 ms. A long pause or a non-monotonic sample
    # cannot prove continuous placement across the unobserved interval.
    # A same-process window replacement is not the same placement.
    if ($null -eq $State.last -or $Seconds -le $State.last -or $Seconds - $State.last -gt 1 -or
        $State.windowIdentity -ne $WindowIdentity) {
        $State.since = $Seconds
    }
    $State.last = $Seconds
    $State.windowIdentity = $WindowIdentity
    return ($Seconds - $State.since -ge 3)
}
function New-PlayniteTvStartupObservation {
    @{
        paruxIdentity = $null
        fullscreenIdentity = $null
        placement = New-PlayniteTvPlacementDwell
        paRuXObserved = $false
        fullscreenObserved = $false
        visibleOnTarget = $false
    }
}

function Update-PlayniteTvStartupObservation {
    param(
        [hashtable]$State,
        [bool]$TopologyUnchanged,
        [int]$PaRuXCount,
        [AllowNull()][string]$PaRuXIdentity,
        [int]$PlayniteCount,
        [bool]$IsFullscreen,
        [AllowNull()][string]$PlayniteIdentity,
        [bool]$PlayniteStartedBeforePaRuX,
        [bool]$WindowOnTarget,
        [long]$WindowIdentity,
        [double]$Seconds,
        [switch]$Deadline
    )

    if (-not $TopologyUnchanged) { return 'NOT RUN:target-display-topology-changed' }
    if ($PaRuXCount -gt 1) { return 'NOT RUN:ambiguous-parux-startup' }
    if ($PaRuXCount -eq 0) {
        if ($State.paRuXObserved) { return 'FAIL:parux-exited-before-placement-confirmation' }
        if ($PlayniteCount -gt 0) { return 'NOT RUN:playnite-observed-before-parux' }
        if ($Deadline) { return 'NOT RUN:no-parux-startup-observed' }
        return
    }
    if ([string]::IsNullOrEmpty($PaRuXIdentity)) { return 'NOT RUN:parux-identity-unavailable' }
    if ($State.paRuXObserved -and $State.paruxIdentity -ne $PaRuXIdentity) { return 'NOT RUN:parux-startup-identity-changed' }
    if ($PlayniteStartedBeforePaRuX) { return 'NOT RUN:playnite-observed-before-parux' }
    $State.paRuXObserved = $true
    $State.paruxIdentity = $PaRuXIdentity
    if ($PlayniteCount -gt 1 -or ($PlayniteCount -eq 1 -and -not $IsFullscreen)) {
        return 'FAIL:unexpected-playnite-mode-or-duplicate'
    }
    if ($PlayniteCount -eq 0) {
        if ($State.fullscreenObserved) { return 'FAIL:fullscreen-exited-before-placement-confirmation' }
        if ($Deadline) { return 'FAIL:no-fullscreen-process-after-parux-startup' }
        return
    }
    if ([string]::IsNullOrEmpty($PlayniteIdentity)) { return 'NOT RUN:fullscreen-identity-unavailable' }
    if ($State.fullscreenObserved -and $State.fullscreenIdentity -ne $PlayniteIdentity) {
        return 'FAIL:fullscreen-process-changed-during-observation'
    }
    $State.fullscreenObserved = $true
    $State.fullscreenIdentity = $PlayniteIdentity
    $State.visibleOnTarget = $WindowOnTarget -and $WindowIdentity -ne 0
    # As in HotPlug, a placement sampled at or after the configured cutoff
    # cannot finish the dwell, even when the last poll overshot only slightly.
    if (-not $Deadline -and (Update-PlayniteTvPlacementDwell $State.placement $State.visibleOnTarget $Seconds $WindowIdentity)) {
        return 'PASS:one-fullscreen-window-on-target-after-parux-startup'
    }
    if ($Deadline) { return 'FAIL:fullscreen-placement-not-confirmed-after-parux-startup' }
}

# Only an explicitly reviewed baseline alias may leave during a HotPlug run.
# An alias is an observation, not proof of a physical monitor's stable identity.
function New-PlayniteTvHotPlugTopology {
    @{ target = $null; expectedRemovalObserved = $false; transitionSince = $null }
}

function Update-PlayniteTvHotPlugTopology {
    param([hashtable]$State, [string[]]$Added, [string[]]$Removed, [string]$ExpectedRemovedDisplay, [double]$Seconds)
    if ($Added.Count -gt 1 -or $Removed.Count -gt 1 -or
        ($Removed.Count -eq 1 -and $Removed[0] -ine $ExpectedRemovedDisplay) -or
        ($State.expectedRemovalObserved -and $Removed.Count -eq 0) -or
        ($null -ne $State.target -and ($Added.Count -ne 1 -or $Added[0] -ine $State.target))) {
        return 'target-display-observation-ambiguous'
    }
    if ($ExpectedRemovedDisplay -and -not ($State.expectedRemovalObserved -and $null -ne $State.target)) {
        if ($null -eq $State.transitionSince -and ($Added.Count -eq 1 -or $Removed.Count -eq 1)) {
            $State.transitionSince = $Seconds
        }
        if ($null -ne $State.transitionSince -and $Seconds - $State.transitionSince -gt 3) {
            return 'reviewed-display-transitions-not-in-same-burst'
        }
    }
    if ($Removed.Count -eq 1) { $State.expectedRemovalObserved = $true }
    if ($Added.Count -eq 1) { $State.target = $Added[0] }
}
