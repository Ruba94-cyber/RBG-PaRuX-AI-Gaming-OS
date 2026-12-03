# AST-loaded production helpers with synthetic replies. Never runs the benchmark or a hardware probe.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$file = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'scripts/benchmark-gpu.ps1'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($file, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "GPU benchmark syntax error: $errors" }
foreach ($name in @('New-PhaseResult','Get-RunTeardownPlan','Get-GameModePhasePlan','Confirm-OwnedGameStop','Invoke-RunTeardown','Invoke-GameModePhase')) {
    $definition = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if (-not $definition) { throw "Missing production helper $name" }
    . ([scriptblock]::Create($definition.Extent.Text))
}
$count = 0
function Check($Expected, $Actual) {
    if ($Expected -cne $Actual) { throw "Expected '$Expected'; got '$Actual'." }
    $script:count++
}
function Invoke-RuntimeAction([string]$Action) {
    $script:actions.Add($Action)
    if ($Action -eq 'GameStop') {
        if ($script:throwStop) { throw 'synthetic timeout' }
        return $script:stopReply
    }
    [pscustomobject]@{success = $Action -eq 'GameStart'; message = 'synthetic result'}
}
function Get-RuntimeStatus {
    if ($script:readUncertain) { throw 'synthetic state unavailable' }
    [pscustomobject]@{ gamingActive = $script:gamingObserved; backends = @() }
}
function Get-NvidiaSmi {
    $script:reads++
    if ($script:reads -eq 1) { return [pscustomobject]@{VramUsedMib = 200} }
    if ($script:hasDuringSample) { return [pscustomobject]@{VramUsedMib = 150} }
}
function Start-Sleep([int]$Seconds) { Check 4 $Seconds } # No real delay or process.
$script:RunLabel = 'inert fixture'
$script:GamingWasActive = $false
$script:HasGpu = $false
$script:gamingObserved = $false
$script:readUncertain = $false
$script:hasDuringSample = $false
foreach ($case in @('true','false','missing','null','string','number','exception','array')) {
    $script:SentGameStart = $false
    $script:actions = [Collections.Generic.List[string]]::new()
    $script:throwStop = $case -eq 'exception'
    $script:stopReply = switch ($case) {
        true { [pscustomobject]@{success = $true} }
        false { [pscustomobject]@{success = $false} }
        missing { [pscustomobject]@{message = 'no acknowledgement'} }
        string { [pscustomobject]@{success = 'true'} }
        number { [pscustomobject]@{success = 1} }
        array { ,@([pscustomobject]@{success = $true}, [pscustomobject]@{success = $true}) }
    }
    $phase = Invoke-GameModePhase
    $yes = $case -eq 'true'
    Check $(if ($yes) { 'measured' } else { 'error' }) $phase.status
    Check $yes $phase.metrics['gameMode.stopConfirmed']
    Check (-not $yes) $script:SentGameStart
    Check 'GameStart,Uncensored,GameStop' ($script:actions -join ',')
}
$script:actions.Clear()
$script:SentGameStart = $true
$script:stopReply = [pscustomobject]@{success = $false}
Invoke-RunTeardown -StartingProfile 'Standard' 3>$null
Check 'GameStop' ($script:actions -join ',')
Check $true $script:SentGameStart
$script:actions.Clear()
$script:stopReply = [pscustomobject]@{success = $true}
Invoke-RunTeardown -StartingProfile 'Standard'
Check 'GameStop,Standard' ($script:actions -join ',')
Check $false $script:SentGameStart

$script:actions.Clear()
$script:SentGameStart = $false
$script:readUncertain = $true
Invoke-RunTeardown -StartingProfile 'Standard'
Check 0 $script:actions.Count
$script:readUncertain = $false
$script:gamingObserved = $true
Invoke-RunTeardown -StartingProfile 'Standard'
Check 0 $script:actions.Count

$script:gamingObserved = $false
$script:HasGpu = $true
$script:reads = 0
$phase = Invoke-GameModePhase
Check 200 $phase.metrics['gameMode.vramBeforeMib']
Check $null $phase.metrics['gameMode.vramDuringMib']
Check $null $phase.metrics['gameMode.vramReleasedMib']
$script:hasDuringSample = $true
$script:reads = 0
$phase = Invoke-GameModePhase
Check 150 $phase.metrics['gameMode.vramDuringMib']
Check 50 $phase.metrics['gameMode.vramReleasedMib']
Write-Host "Owned GameStop diagnostic: $count inert assertions PASS; native GPU and Return to AI NOT RUN."
