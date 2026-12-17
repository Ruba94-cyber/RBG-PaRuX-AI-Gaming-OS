#requires -Version 7.0

[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script = Join-Path $PSScriptRoot 'prepare-packet-capture.ps1'
$passed = 0

function Assert-True([bool] $Condition, [string] $Reason) {
    if (-not $Condition) { throw $Reason }
}

function Assert-Rejected([scriptblock] $Invocation, [string] $Reason) {
    try { & $Invocation | Out-Null }
    catch { return }
    throw $Reason
}

$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref] $tokens, [ref] $errors)
Assert-True ($errors.Count -eq 0) 'Generator syntax must parse.'
$commands = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true))
$commandNames = @($commands | ForEach-Object { $_.GetCommandName() })
Assert-True (($commandNames -join ',') -ceq 'Set-StrictMode,ConvertTo-Json') 'Generator must do no executable work beyond setting strict mode and serializing its output.'
$passed++

$default = & $script | ConvertFrom-Json -AsHashtable
Assert-True ($default.CaptureOutcome -ceq 'NOT RUN' -and $default.PositiveControl -ceq 'NOT RUN') 'Default must not claim observations.'
Assert-True ($default.Operation -ceq 'PlanOnly' -and $null -eq $default.ComponentId -and -not $default.Contains('OwnerCommands')) 'Default must be a preflight only.'
$passed++

$prepared = & $script -PrepareOwnerCommands -ComponentId 17 -WindowSeconds 5 | ConvertFrom-Json -AsHashtable
$both = @($prepared.OwnerCommands.PositiveControlStart, $prepared.OwnerCommands.PaRuXObservationStart)
Assert-True ($prepared.ComponentId -eq 17 -and $prepared.MaximumWindowSeconds -eq 5) 'Explicit plan must keep the requested scope and duration.'
foreach ($line in $both) {
    Assert-True ($line -match '^pktmon start --capture --comp 17 --flags 0x006 --file-name [a-z-]+\.etl --file-size 16 --log-mode circular$') 'Capture commands must restrict scope/storage and omit all payload and additional trace flags.'
}
Assert-True ($both[0] -cne $both[1]) 'Positive control and observation must use separate files.'
Assert-True ($prepared.CaptureOutcome -ceq 'NOT RUN' -and $prepared.PositiveControl -ceq 'NOT RUN') 'Explicit plan must not claim execution.'
$passed++

$loopback = & $script -Observation LoopbackControl | ConvertFrom-Json -AsHashtable
Assert-True ($loopback.CoverageLimit.Contains('does not cover egress')) 'Loopback cannot establish egress coverage.'
$passed++

foreach ($case in @(
    @{ input = 'eGrEsS'; canonical = 'Egress'; outbound = $true },
    @{ input = 'loopbackcontrol'; canonical = 'LoopbackControl'; outbound = $false }
)) {
    $observed = & $script -Observation $case.input | ConvertFrom-Json -AsHashtable
    Assert-True ($observed.Observation -ceq $case.canonical) 'Plan must emit the canonical label consumed by the assessor.'
    Assert-True ((($observed.OwnerProcedure -join ' ') -clike '*seen outbound*') -eq $case.outbound) 'Only egress should require an outbound positive control.'
    Assert-True (($observed.OwnerProcedure -join ' ') -clike '*no shared boundary second*') 'Plan must match the assessor whole-second separation rules.'
    Assert-True (-not $observed.Contains('OwnerCommands')) 'Observation canonicalization does not prepare commands.'
    $passed++
}

Assert-Rejected { & $script -ComponentId 17 } 'An ID without explicit preparation must be rejected.'
Assert-Rejected { & $script -PrepareOwnerCommands } 'Explicit preparation without an ID must be rejected.'
Assert-Rejected { & $script -PrepareOwnerCommands -ComponentId 0 } 'Zero cannot select a component.'
Assert-Rejected { & $script -WindowSeconds 61 } 'Out-of-range capture duration must be rejected.'
Assert-Rejected { & $script -Observation All } 'An unknown observation mode must be rejected.'
$passed++

"PASS: $passed packet capture plan-only checks."
