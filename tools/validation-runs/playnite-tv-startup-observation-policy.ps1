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
# Hot-plug placement combines a topology read and a later window read. A
# stalled acquisition cannot count as a fresh sample or bridge prior dwell.
function Update-PlayniteHotPlugPlacementDwell {
    param([hashtable]$State, [bool]$Matching, [double]$Started, [double]$Completed, [long]$WindowIdentity)

    $fresh = -not ([double]::IsNaN($Started) -or [double]::IsInfinity($Started)) -and
        $Started -ge 0 -and $Completed -ge $Started -and $Completed - $Started -le 1
    return (Update-PlayniteTvPlacementDwell $State ($Matching -and $fresh) $Completed $WindowIdentity)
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
        return 'CONFIRM STARTUP'
    }
    if ($Deadline) { return 'FAIL:fullscreen-placement-not-confirmed-after-parux-startup' }
}

# Candidate dwell cannot certify placement from an acquisition already
# superseded by a new process, window, or topology. Re-observe the same
# identities and bracket the fresh inventories with the same window.
function Confirm-PlayniteTvStartupCandidate {
    param([hashtable]$State, [long]$CandidateWindow, [double]$CandidateSeconds,
        [double]$TimeoutSeconds, [scriptblock]$ReadFinalObservation)

    if (-not $State.paRuXObserved -or -not $State.fullscreenObserved -or -not $State.visibleOnTarget -or
        $CandidateWindow -eq 0 -or $CandidateWindow -ne $State.placement.windowIdentity -or
        $null -eq $State.placement.since -or $CandidateSeconds -ne $State.placement.last -or
        $CandidateSeconds - $State.placement.since -lt 3 -or $CandidateSeconds -ge $TimeoutSeconds) {
        return 'NOT RUN:startup-placement-recheck-unconfirmed'
    }
    try { $observed = & $ReadFinalObservation }
    catch { return 'NOT RUN:startup-placement-recheck-unavailable' }
    if ($observed -isnot [hashtable] -or $observed['Seconds'] -isnot [double] -or
        [double]::IsNaN($observed.Seconds) -or [double]::IsInfinity($observed.Seconds) -or
        $observed.Seconds -lt $CandidateSeconds -or $observed.Seconds - $CandidateSeconds -gt 1 -or
        $observed.Seconds -ge $TimeoutSeconds) {
        return 'NOT RUN:startup-placement-recheck-stale-or-outside-deadline'
    }
    if (-not $observed['TopologyUnchanged'] -or $observed['PaRuXIdentity'] -cne $State.paruxIdentity -or
        $observed['FullscreenIdentity'] -cne $State.fullscreenIdentity -or
        $observed['WindowBefore'] -ne $CandidateWindow -or $observed['WindowAfter'] -ne $CandidateWindow) {
        return 'NOT RUN:startup-placement-recheck-changed-or-unconfirmed'
    }
    return 'PASS:one-fullscreen-window-on-target-after-parux-startup'
}

# Only an explicitly reviewed baseline alias may leave during a HotPlug run.
# An alias is an observation, not proof of a physical monitor's stable identity.
function New-PlayniteTvHotPlugTopology {
    @{ target = $null; expectedRemovalObserved = $false; transitionSince = $null }
}

function Get-PlayniteHotPlugTargetBaselineIssue {
    param([string[]]$Active, [string]$ExpectedAddedDisplay, [string]$ExpectedRemovedDisplay)
    if (-not $ExpectedAddedDisplay) { return }
    if ($ExpectedAddedDisplay -ieq $ExpectedRemovedDisplay) {
        return 'reviewed-hotplug-addition-and-removal-alias-must-differ'
    }
    if ($ExpectedAddedDisplay -in $Active) {
        return 'reviewed-hotplug-display-alias-already-active'
    }
}

function Update-PlayniteTvHotPlugTopology {
    param([hashtable]$State, [string[]]$Added, [string[]]$Removed, [string]$ExpectedRemovedDisplay, [double]$Seconds, [string]$ExpectedAddedDisplay)
    if ($Added.Count -gt 1 -or $Removed.Count -gt 1 -or
        ($Removed.Count -eq 1 -and $Removed[0] -ine $ExpectedRemovedDisplay) -or
        ($State.expectedRemovalObserved -and $Removed.Count -eq 0) -or
        ($null -ne $State.target -and ($Added.Count -ne 1 -or $Added[0] -ine $State.target))) {
        return 'target-display-observation-ambiguous'
    }
    if ($ExpectedAddedDisplay -and $Added.Count -eq 1 -and $Added[0] -ine $ExpectedAddedDisplay) {
        return 'unexpected-hotplug-display-alias'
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

# Dwell is a candidate, not final proof. Its last topology and window reads
# need one bounded corroboration against the exact two process generations.
function Confirm-PlayniteHotPlugPlacementCandidate {
    param([hashtable]$Placement, [long]$Window, [double]$CandidateSeconds, [double]$TimeoutSeconds,
        [string]$PaRuXIdentity, [string]$FullscreenIdentity, [scriptblock]$ReadFinalObservation)

    if (!$PaRuXIdentity -or !$FullscreenIdentity -or $Window -eq 0 -or $Window -ne $Placement.windowIdentity -or
        $null -eq $Placement.since -or $CandidateSeconds -ne $Placement.last -or
        $CandidateSeconds - $Placement.since -lt 3 -or $CandidateSeconds -ge $TimeoutSeconds) {
        return 'NOT RUN:hotplug-placement-recheck-unconfirmed'
    }
    try { $observed = & $ReadFinalObservation }
    catch { return 'NOT RUN:hotplug-placement-recheck-unavailable' }
    if ($observed -isnot [hashtable] -or $observed['Seconds'] -isnot [double] -or
        $observed['TopologyUnchanged'] -isnot [bool] -or
        $observed['PaRuXIdentity'] -isnot [string] -or $observed['FullscreenIdentity'] -isnot [string] -or
        $observed['WindowBefore'] -isnot [long] -or $observed['WindowAfter'] -isnot [long]) {
        return 'NOT RUN:hotplug-placement-recheck-unavailable'
    }
    if ([double]::IsNaN($observed.Seconds) -or [double]::IsInfinity($observed.Seconds) -or
        $observed.Seconds -lt $CandidateSeconds -or $observed.Seconds - $CandidateSeconds -gt 1 -or
        $observed.Seconds -ge $TimeoutSeconds) {
        return 'NOT RUN:hotplug-placement-recheck-outside-observation-window'
    }
    if (!$observed.TopologyUnchanged -or $observed.PaRuXIdentity -cne $PaRuXIdentity -or
        $observed.FullscreenIdentity -cne $FullscreenIdentity -or
        $observed.WindowBefore -ne $Window -or $observed.WindowAfter -ne $Window) {
        return 'NOT RUN:hotplug-placement-recheck-changed-or-unconfirmed'
    }
    return 'PASS:one-fullscreen-process-with-visible-window-on-new-monitor'
}

# Correlate a switch and return. The observations cannot attribute them to a controller event.
function New-PlayniteControllerSwitchObservation {
    param([string]$PaRuXIdentity, [string]$DesktopIdentity)
    @{
        parux = $PaRuXIdentity
        desktop = $DesktopIdentity
        desktopExited = $false
        fullscreen = $null
        placement = New-PlayniteTvPlacementDwell
        placementConfirmed = $false
        closure = $false
        focus = New-PlayniteTvPlacementDwell
    }
}

function Update-PlayniteControllerSwitchObservation {
    param(
        [hashtable]$State, [bool]$TopologyUnchanged, [string]$PaRuXIdentity,
        [string[]]$DesktopIdentities, [string[]]$FullscreenIdentities,
        [bool]$FullscreenMatchesInstallation, [long]$FullscreenForegroundOnTarget,
        [long]$PaRuXForegroundWindow, [double]$Seconds, [switch]$Deadline
    )

    if (-not $TopologyUnchanged) { return 'NOT RUN:target-display-topology-changed' }
    if (-not $PaRuXIdentity -or $PaRuXIdentity -cne $State.parux) { return 'NOT RUN:parux-identity-changed-or-ambiguous' }
    if ($DesktopIdentities.Count -gt 1 -or $FullscreenIdentities.Count -gt 1) { return 'NOT RUN:ambiguous-playnite-processes' }
    if ($DesktopIdentities.Count -eq 1 -and ($DesktopIdentities[0] -cne $State.desktop -or $State.desktopExited)) {
        return 'NOT RUN:desktop-reappeared-or-changed'
    }
    if ($DesktopIdentities.Count -eq 0) { $State.desktopExited = $true }
    if ($FullscreenIdentities.Count -eq 1) {
        if (-not $FullscreenMatchesInstallation -or -not $FullscreenIdentities[0] -or
            $FullscreenIdentities[0] -ceq $State.desktop) {
            return 'NOT RUN:fullscreen-installation-or-identity-not-correlated'
        }
        if ($State.closure -or ($State.fullscreen -and $FullscreenIdentities[0] -cne $State.fullscreen)) {
            return 'NOT RUN:fullscreen-reappeared-or-changed'
        }
        $State.fullscreen = $FullscreenIdentities[0]
    }

    if (-not $State.placementConfirmed) {
        if ($State.fullscreen -and $FullscreenIdentities.Count -eq 0) {
            return 'FAIL:fullscreen-exited-before-target-placement'
        }
        if ($Deadline) {
            if (-not $State.fullscreen -and -not $State.desktopExited) { return 'NOT RUN:no-switch-observed' }
            if (-not $State.desktopExited) { return 'FAIL:desktop-did-not-exit' }
            return 'FAIL:fullscreen-foreground-on-target-not-confirmed'
        }
        $matchesPlacement = $State.desktopExited -and $FullscreenIdentities.Count -eq 1
        if (Update-PlayniteTvPlacementDwell $State.placement $matchesPlacement $Seconds $FullscreenForegroundOnTarget) {
            $State.placementConfirmed = $true
            return 'AWAIT CLOSE'
        }
        return
    }

    if ($FullscreenIdentities.Count -eq 0) { $State.closure = $true }
    if ($Deadline) {
        if (-not $State.closure) { return 'NOT RUN:no-fullscreen-closure-observed' }
        return 'FAIL:parux-foreground-return-not-confirmed'
    }
    if (Update-PlayniteTvPlacementDwell $State.focus $State.closure $Seconds $PaRuXForegroundWindow) {
        return 'CONFIRM RETURN'
    }
}

# Candidate dwell is not a terminal verdict until a fresh inventory is
# bracketed by the same PaRuX foreground window. This is passive, not atomic.
function Confirm-PlayniteControllerReturnCandidate {
    param([hashtable]$State, [long]$CandidateWindow, [double]$CandidateSeconds,
        [double]$TimeoutSeconds, [scriptblock]$ReadFinalObservation)

    if (-not $State.placementConfirmed -or -not $State.closure -or $CandidateWindow -eq 0 -or
        $CandidateWindow -ne $State.focus.windowIdentity -or $null -eq $State.focus.since -or
        $CandidateSeconds -ne $State.focus.last -or $CandidateSeconds - $State.focus.since -lt 3) {
        return 'NOT RUN:foreground-return-recheck-unconfirmed'
    }
    try { $observed = & $ReadFinalObservation }
    catch { return 'NOT RUN:foreground-return-recheck-unavailable' }
    if ($observed -isnot [hashtable] -or $observed['Seconds'] -isnot [double] -or
        $observed['TopologyUnchanged'] -isnot [bool] -or $observed['PlaynitePresent'] -isnot [bool] -or
        $observed['PaRuXIdentity'] -isnot [string] -or $observed['ForegroundBefore'] -isnot [long] -or
        $observed['ForegroundAfter'] -isnot [long]) { return 'NOT RUN:foreground-return-recheck-unavailable' }
    if ($observed.Seconds -lt $CandidateSeconds -or
        [double]::IsNaN($observed.Seconds) -or [double]::IsInfinity($observed.Seconds) -or
        $observed.Seconds - $CandidateSeconds -gt 1 -or $observed.Seconds -ge $TimeoutSeconds) {
        return 'NOT RUN:foreground-return-recheck-outside-observation-window'
    }
    if (!$observed.TopologyUnchanged) { return 'NOT RUN:target-display-topology-changed' }
    if ($observed.PlaynitePresent) { return 'NOT RUN:playnite-reappeared-at-foreground-return' }
    if ($observed.PaRuXIdentity -cne $State.parux -or $observed.ForegroundBefore -ne $CandidateWindow -or
        $observed.ForegroundAfter -ne $CandidateWindow) {
        return 'NOT RUN:foreground-return-recheck-unconfirmed'
    }
    return 'PASS:fullscreen-switch-target-and-parux-foreground-return-observed'
}

# A complete empty sample is positive evidence of absence; a failed name or
# session lookup is not. Buffer until every requested name has been observed.
function Get-PlayniteObservationProcesses {
    param([string[]]$Names, [int]$Session, [scriptblock]$ReadProcessesByName,
        [System.Collections.Generic.List[System.IDisposable]]$Lease)
    $ErrorActionPreference = 'Stop'
    $observed = [System.Collections.Generic.List[object]]::new()
    foreach ($name in $Names) {
        $sample = @(& $ReadProcessesByName $name)
        foreach ($process in $sample) {
            if ($null -ne $Lease -and $process -is [System.IDisposable]) { $Lease.Add($process) }
        }
        foreach ($process in $sample) {
            $currentSession = $process.SessionId
            if ($currentSession -isnot [int] -or $currentSession -lt 0) {
                throw [InvalidOperationException]::new('Process session observation unavailable.')
            }
            if ($currentSession -eq $Session) { $observed.Add($process) }
        }
    }
    return $observed.ToArray()
}

function Close-PlayniteObservationProcesses {
    param([System.Collections.Generic.List[System.IDisposable]]$Lease)
    foreach ($process in $Lease) { $process.Dispose() }
    $Lease.Clear()
}

function Update-PlayniteNonTargetHotPlugObservation {
    param(
        [hashtable]$State,
        [string[]]$Baseline,
        [string]$ExpectedAddedDisplay,
        [string]$ExcludedSelectedDisplay,
        [string[]]$Before,
        [string[]]$After,
        [bool]$SamePaRuX,
        [int]$PlayniteCount,
        [double]$Started,
        [double]$Completed,
        [double]$Deadline
    )

    if (-not $SamePaRuX) { return 'NOT RUN:parux-hotplug-identity-changed' }
    if ($Baseline.Count -eq 0 -or $ExpectedAddedDisplay -ieq $ExcludedSelectedDisplay -or
        $ExpectedAddedDisplay -in $Baseline -or $ExcludedSelectedDisplay -in $Baseline) {
        return 'NOT RUN:non-target-baseline-unavailable'
    }
    if (-not [double]::IsFinite($Started) -or -not [double]::IsFinite($Completed) -or
        $Started -lt 0 -or $Completed -lt $Started -or $Completed - $Started -gt 1 -or
        $Completed -ge $Deadline -or ($null -ne $State.last -and
            ($Started -lt $State.last -or $Completed -le $State.last -or $Completed - $State.last -gt 1))) {
        return 'NOT RUN:non-target-continuous-sampling-unavailable'
    }

    if ($ExcludedSelectedDisplay -in $Before -or $ExcludedSelectedDisplay -in $After) {
        return 'NOT RUN:reviewed-excluded-alias-appeared'
    }
    if (@(Compare-Object $Baseline $Before).Count -ne 0 -or @(Compare-Object $Baseline $After).Count -ne 0) {
        $allowed = @($Baseline) + $ExpectedAddedDisplay
        if (@(Compare-Object $allowed $Before).Count -ne 0 -or @(Compare-Object $allowed $After).Count -ne 0) {
            # A change in flight before any qualifying observation may be the correctly
            # added display. Do not credit it or use its process list for attribution.
            if ($null -eq $State.since -and $PlayniteCount -eq 0 -and
                @(Compare-Object $Baseline $Before).Count -eq 0 -and
                @(Compare-Object $allowed $After).Count -eq 0) {
                $State.last = $Completed
                return
            }
            return 'NOT RUN:non-target-topology-unconfirmed-or-changed'
        }
        $State.addedObserved = $true
        if ($PlayniteCount -gt 0) { return 'FAIL:playnite-observed-with-only-the-reviewed-non-target-added' }
        if ($null -eq $State.since) { $State.since = $Completed }
    } else {
        if ($null -ne $State.since) { return 'NOT RUN:non-target-topology-unconfirmed-or-changed' }
        if ($PlayniteCount -gt 0) { return 'NOT RUN:playnite-observed-before-non-target-addition' }
    }
    $State.last = $Completed
    if ($null -ne $State.since -and $Completed - $State.since -ge 15) {
        return 'PASS:no-playnite-observed-in-bounded-non-target-dwell'
    }
}
