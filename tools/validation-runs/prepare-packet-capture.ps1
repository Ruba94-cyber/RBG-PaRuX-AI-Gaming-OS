#requires -Version 7.0

<#
.SYNOPSIS
    Print a dry-run, owner-executed Windows Packet Monitor observation plan.
.DESCRIPTION
    This script does not invoke Packet Monitor, resolve hosts, create files, send
    traffic, enroll a provider, or elevate. Its JSON strings are not a script to
    evaluate wholesale. The machine-wide Packet Monitor session is operated by
    the owner, one manually reviewed command at a time, on a disposable PC.
.EXAMPLE
    pwsh -NoProfile -File tools/validation-runs/prepare-packet-capture.ps1
.EXAMPLE
    pwsh -NoProfile -File tools/validation-runs/prepare-packet-capture.ps1 -PrepareOwnerCommands -ComponentId 17
.LINK
    https://learn.microsoft.com/windows-server/administration/windows-commands/pktmon-start
#>
[CmdletBinding()]
param(
    [ValidateSet('Egress', 'LoopbackControl')]
    [string] $Observation = 'Egress',

    [ValidateRange(5, 60)]
    [int] $WindowSeconds = 20,

    [ValidateRange(1, 2147483647)]
    [int] $ComponentId,

    [switch] $PrepareOwnerCommands
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($PrepareOwnerCommands.IsPresent -ne $PSBoundParameters.ContainsKey('ComponentId')) {
    throw 'To prepare owner commands, explicitly specify both -PrepareOwnerCommands and -ComponentId.'
}

# ValidateSet accepts case-insensitive input, but the JSON assessment
# consumes the exact observation labels used in the operator summary.
$canonicalObservation = if ($Observation -eq 'Egress') { 'Egress' } else { 'LoopbackControl' }

$plan = [ordered]@{
    Schema = 1
    Operation = 'PlanOnly'
    CaptureOutcome = 'NOT RUN'
    Target = 'Owner-operated disposable Windows session'
    Observation = $canonicalObservation
    ComponentId = $null
    MaximumWindowSeconds = $WindowSeconds
    PositiveControl = 'NOT RUN'
    NoPayload = 'Use documented capture flags 0x006 (component/counter/filter information and endpoint metadata; no raw-packet 0x010 flag and no additional ETW providers). The capture still contains private network metadata.'
    OwnerPreflight = @(
        'Use an already elevated Windows console only inside an authorized disposable test system; this tool does not request elevation. Keep other applications and packet captures off that system.'
        'Verify the built-in Packet Monitor binary and option support on this Windows build. Run the preflight commands individually; confirm no session is active, no filters are configured, and the intended component is present.'
        'Abort if any capture or filter already exists, or status, ownership, or scope is unclear. Never stop another session, reset counters, change filters, or unload the driver.'
        'Select one observed component ID. Packet Monitor components may cover an adapter or stack layer; do not infer coverage from the component name alone.'
        'Use a new empty local directory outside the repository and all shared/sync directories for each experiment. Verify both output filenames are unused. Do not copy raw metadata to chat, Git, or an external service.'
    )
    OwnerPreflightCommands = @(
        'pktmon status'
        'pktmon filter list'
        'pktmon list'
        'pktmon help'
    )
    OwnerProcedure = @(
        'For each window, recheck status and filters before starting. Start only in the empty private directory; continue only after a successful start that clearly belongs to you.'
        ('Set an independent timer and stop your own confirmed session within {0} seconds. If the start failed or ownership is uncertain, do not issue stop; inspect status and abort without modifying any session.' -f $WindowSeconds)
        'Use the first window only for an owner-generated benign positive control on the same component, path, address family and transport, using an authorized test endpoint. Do not move to the PaRuX window unless the metadata positively detects that control.'
        if ($canonicalObservation -ceq 'Egress') {
            'Before treating a zero count as an observation, confirm that the control was seen outbound. An incoming-only or unknown direction is inconclusive.'
        }
        'When recording whole-second bounds in the operator summary, use separate windows with no shared boundary second.'
        'For the second window, manually perform only the PaRuX activity under test. Do not generate the control concurrently. Retain the component, time window, activity and observed limits in a private record.'
        'Check for lost events, circular buffer wrap, unknown attribution and blind paths. Repeat on each relevant IPv4/IPv6, adapter, VPN and virtual path, or report these as not observed.'
        'Keep files private and review locally; record only non-sensitive observations. This plan cannot certify no outbound traffic or justify publishing evidence.'
    )
    CoverageLimit = if ($canonicalObservation -ceq 'LoopbackControl') {
        'Loopback is a visibility control only. It does not cover egress. If the positive control is not visible on the chosen layer, report NOT RUN.'
    } else {
        'Only the chosen path and interval are observed. Packet-owner attribution is not guaranteed. Missing data, unrelated traffic, loss, gaps, or an unseen positive control are not a pass.'
    }
}

if ($PrepareOwnerCommands) {
    $id = $ComponentId.ToString([Globalization.CultureInfo]::InvariantCulture)
    $plan.ComponentId = $ComponentId
    $plan.OwnerCommands = [ordered]@{
        PositiveControlStart = ('pktmon start --capture --comp {0} --flags 0x006 --file-name parux-positive-control.etl --file-size 16 --log-mode circular' -f $id)
        PaRuXObservationStart = ('pktmon start --capture --comp {0} --flags 0x006 --file-name parux-observation.etl --file-size 16 --log-mode circular' -f $id)
        StopOnlyWhenYouOwnActiveSession = 'pktmon stop'
        PositiveControlLocalReview = 'pktmon etl2txt parux-positive-control.etl --out parux-positive-control.txt --metadata'
        PaRuXObservationLocalReview = 'pktmon etl2txt parux-observation.etl --out parux-observation.txt --metadata'
    }
}

$plan | ConvertTo-Json -Depth 6
