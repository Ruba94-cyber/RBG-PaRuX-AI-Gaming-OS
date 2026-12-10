# Synthetic-testable observer state. Inputs are observations, never launch or settings commands.
function New-PlayniteTvStartupObservation {
    @{
        paruxIdentity = $null
        fullscreenIdentity = $null
        placementSince = $null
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
    $State.visibleOnTarget = $WindowOnTarget
    if ($WindowOnTarget) {
        if ($null -eq $State.placementSince) { $State.placementSince = $Seconds }
        if ($Seconds - $State.placementSince -ge 3) { return 'PASS:one-fullscreen-window-on-target-after-parux-startup' }
    }
    else { $State.placementSince = $null }
    if ($Deadline) { return 'FAIL:fullscreen-placement-not-confirmed-after-parux-startup' }
}
