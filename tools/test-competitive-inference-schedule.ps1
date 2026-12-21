#requires -Version 7.3
[CmdletBinding()]
param([string]$Source = (Join-Path $PSScriptRoot '../scripts/benchmark-competitive-inference.ps1'))
$ErrorActionPreference = 'Stop'
# Test the selected producer's exact workload definitions. An older
# comparator may still define them inline.
$workloadSource = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($Source))) 'competitive-inference-workload.ps1'
if (Test-Path -LiteralPath $workloadSource -PathType Leaf) { . $workloadSource }
Set-StrictMode -Version Latest

$checked = 0
function Confirm([bool]$condition, [string]$description) {
    if (-not $condition) { throw $description }
    $script:checked++
}

# Turn all ambient effects into test failures. Execute the full script,
# not a copied schedule-only branch. A transport invocation is never permitted.
function Add-Type { throw 'Preview attempted to compile transport.' }
function New-Item { throw 'Preview attempted to prepare an artifact.' }
function Read-Host { throw 'Preview attempted to wait for an operator.' }
function Invoke-WebRequest { throw 'Preview attempted HTTP.' }
function Invoke-RestMethod { throw 'Preview attempted HTTP.' }

$sourceArguments = @{
    PaRuXEndpoint='http://127.0.0.1:9411/private-fixture'
    CompetitorEndpoint='http://localhost:9412/private-fixture'
    PaRuXModel='private-left-model'
    CompetitorModel='private-right-model'
    PaRuXToken='private-left-token'
    CompetitorToken='private-right-token'
    PaRuXAuthHeader='private-left-header'
    CompetitorAuthHeader='private-right-header'
    OutputDirectory='private-fixture-artifact'
}
$normal = & $Source @sourceArguments -ScheduleOnly -FailIfPaRuXLosesMandatoryCell
$report = $normal | ConvertFrom-Json
Confirm ($report.evidenceStatus -ceq 'NOT RUN' -and $report.kind -ceq 'planned_competitive_inference_schedule') 'Preview must be distinguished from evidence.'
Confirm ($normal -cnotmatch 'private-|9411|9412|bestInClassRuntimeGatePassed') 'Preview disclosed provider-specific inputs or a result.'
Confirm ($report.totalPlannedRequests -eq 600 -and $report.cellsPerStack -eq 20) 'Default campaign count changed.'
Confirm ($report.phases[0].requestsAllStacks -eq 150 -and $report.phases[1].requestsAllStacks -eq 450) 'Warmup and measurement must remain separate.'
Confirm ($report.endpointPairingCode -ceq 'distinct_endpoints_not_runtime_attestation') 'Distinct targets must not claim physical identity.'
Confirm (-not (Test-Path -LiteralPath 'private-fixture-artifact')) 'Preview created an artifact.'

foreach ($target in @(
    @{value='http://localhost:9411/private-fixture/v1/CHAT/COMPLETIONS/'; code='same_endpoint'}
    @{value='http://localhost:9411/PRIVATE-FIXTURE/v1/chat/completions'; code='same_endpoint'}
    @{value='https://localhost.:9411/private-fixture-alt/v1/chat/completions'; code='same_endpoint'}
    @{value='http://localhost:9412/private-fixture/v1/chat/completions'; code='distinct_endpoints_not_runtime_attestation'}
    @{value='https://invalid.invalid/path?secret=private-query'; code='endpoint_identity_unverified'}
    @{value='not-a-url-private'; code='endpoint_identity_unverified'}
)) {
    $sourceArguments.CompetitorEndpoint = $target.value
    $raw = & $Source @sourceArguments -ScheduleOnly -ContextTargets 8192 -Concurrency 3 -WarmupRuns 0 -RunsPerCell 2
    $result = $raw | ConvertFrom-Json
    Confirm ($result.endpointPairingCode -ceq $target.code -and $raw -cnotmatch 'private-') 'Target classification leaked an input or diverged.'
    Confirm ($result.totalPlannedRequests -eq 12 -and $result.phases[0].requestsAllStacks -eq 0) 'Zero warmups or singleton axes were not handled.'
    Confirm ($result.approximateContextSchedule -is [array] -and $result.concurrency -is [array]) 'Singleton axes must be explicit arrays in JSON.'
}

foreach ($invalid in @(
    @{ContextTargets=@(8192,8192); Concurrency=@(1)},
    @{ContextTargets=@(1,2); Concurrency=@(1)},
    @{ContextTargets=@(8192); Concurrency=@(2,2)},
    @{ContextTargets=@(8192); Concurrency=@(65)},
    @{ContextTargets=@(1048577); Concurrency=@(1)}
)) {
    $refused = $false
    try { $null = & $Source @sourceArguments @invalid -ScheduleOnly }
    catch {
        if ($_.Exception.Message -match '^Duplicate |same exact workload|^Each (approximate context target|concurrency level)') { $refused = $true }
        else { throw }
    }
    Confirm $refused 'The preview must refuse a malformed or duplicate mandatory schedule.'
}

# Execute the actual scheduling and matrix loops with an inert recorder instead
# of the C# transport call. The preceding guard leaves no fallback to real HTTP.
$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($Source, [ref]$tokens, [ref]$errors)
Confirm ($errors.Count -eq 0) 'Production source must parse.'
$names = @('New-CompetitiveInvocationSchedule', 'Assert-CompetitiveWorkloadSchedule',
    'Get-FrozenPromptDigests', 'New-ContextPrompt', 'Get-ContextPromptShape', 'Get-ReferenceSequenceLength',
    'Get-ReferenceVisibleOutput', 'Normalize-Endpoint', 'New-RequestBody', 'Invoke-StackMatrix')
class PaRuXBenchmarkRequest {
    static [object] PrepareScheduled([string]$body, [string]$prompt, [string]$digest, [string]$model, [int]$limit) {
        $json = ConvertFrom-Json -InputObject $body
        $actual = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData(
            [Text.Encoding]::UTF8.GetBytes($prompt))).ToLowerInvariant()
        if ($json.model -cne $model -or $json.max_tokens -ne $limit -or $digest -cne $actual -or
            $json.messages[0].content -cne $prompt) { throw 'Prepared body must bind the exact dedicated model, workload, and output limit.' }
        return [pscustomobject]@{model=$model; digest=$actual; limit=$limit}
    }
}
foreach ($fn in $ast.FindAll({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in $names
}, $false)) {
    $definition = $fn.Extent.Text
    if ($fn.Name -ceq 'Invoke-StackMatrix') {
        $call = '[PaRuXCompetitiveHttpBench]::RunMany($endpoint,$authHeader,$token,$prepared,$c,$TimeoutSeconds,$context,$model,$expectedOutput)'
        Confirm (($definition.Split($call, [StringSplitOptions]::None)).Count -eq 2) 'Expected exactly one replaceable transport call.'
        $definition = $definition.Replace($call,
            '@(Add-InertBatch $name $endpoint $authHeader $token $prepared $c $TimeoutSeconds $context $model $expectedOutput $phase $run)')
    }
    . ([scriptblock]::Create($definition))
}
$script:observed = [Collections.Generic.List[object]]::new()
function Add-InertBatch($stack,$endpoint,$header,$token,$prepared,$parallel,$timeout,$context,$model,$output,$phase,$run) {
    $script:observed.Add([pscustomobject]@{stack=$stack; endpoint=$endpoint; header=$header; token=$token;
        body=$prepared; parallel=$parallel; timeout=$timeout; context=$context; model=$model;
        output=$output; phase=$phase; run=$run})
    # No transport rows to process; this checks dispatch, not evidence admission.
}

$orchestration = $ast.Find({
    param($node)
    $node -is [Management.Automation.Language.ForEachStatementAst] -and
        $node.Extent.Text.StartsWith('foreach ($stack in $stackOrder)', [StringComparison]::Ordinal)
}, $false)
Confirm ($null -ne $orchestration) 'Production stack dispatch must be present.'
function Write-Host { }
function Invoke-StackMatrixChecked($name,$endpoint,$header,$token,$model) {
    Invoke-StackMatrix $name $endpoint $header $token $model
}

$sourceArguments.CompetitorEndpoint = 'http://localhost:9412/private-fixture'
foreach ($reverse in @($false, $true)) {
    $scheduleArguments = @{ContextTargets=@(32768,8192); Concurrency=@(3,1,2); WarmupRuns=2;
        RunsPerCell=3; MaxOutputTokens=128; TimeoutSeconds=123; CompetitorFirst=$reverse; PauseBetweenStacks=$false}
    $preview = (& $Source @sourceArguments @scheduleArguments -ScheduleOnly) | ConvertFrom-Json
    $MaxOutputTokens=$scheduleArguments.MaxOutputTokens; $TimeoutSeconds=$scheduleArguments.TimeoutSeconds
    $invocationSchedule = New-CompetitiveInvocationSchedule $scheduleArguments.ContextTargets $scheduleArguments.Concurrency `
        $MaxOutputTokens $scheduleArguments.WarmupRuns $scheduleArguments.RunsPerCell $reverse
    $stackOrder=$invocationSchedule.stackOrder; $PauseBetweenStacks=$false
    $parux=Normalize-Endpoint $sourceArguments.PaRuXEndpoint
    $competitor=Normalize-Endpoint $sourceArguments.CompetitorEndpoint
    foreach ($key in @('PaRuXAuthHeader','CompetitorAuthHeader','PaRuXToken','CompetitorToken','PaRuXModel','CompetitorModel')) {
        Set-Variable -Name $key -Value $sourceArguments[$key]
    }
    $all=@()
    $script:observed.Clear()
    . ([scriptblock]::Create($orchestration.Extent.Text))
    $expectedOrder = if ($reverse) { @('Competitor','PaRuX') } else { @('PaRuX','Competitor') }
    $expected = @(foreach ($stack in $expectedOrder) {
        foreach ($ctx in @(32768,8192)) { foreach ($parallel in @(3,1,2)) {
            'warmup:1','warmup:2','measurement:1','measurement:2','measurement:3' | ForEach-Object {
                "${stack}:${ctx}:${parallel}:$_"
            }
        } }
    })
    $actual = @($observed | ForEach-Object {
        "$($_.stack):$($_.context):$($_.parallel):$($_.phase):$($_.run)"
    })
    Confirm (($actual -join '|') -ceq ($expected -join '|')) 'Dispatch changed original exact stack/cell/round order.'
    Confirm (($preview.stackOrder -join '|') -ceq ($expectedOrder -join '|')) 'Preview changed actual stack order.'
    foreach ($request in $observed) {
        $stack = $request.stack
        $ctx = @($preview.approximateContextSchedule | Where-Object { $_.contextTargetTokens -eq $request.context })
        Confirm ($ctx.Count -eq 1 -and $ctx[0].promptContentSha256 -ceq $request.body.digest -and
            $request.body.limit -eq $preview.maxOutputTokens -and $request.timeout -eq $preview.benchmarkTimeoutSeconds -and
            $request.endpoint -ceq (Normalize-Endpoint $sourceArguments[$stack + 'Endpoint']) -and
            $request.body.model -ceq $sourceArguments[$stack + 'Model'] -and $request.model -ceq $request.body.model -and
            $request.header -ceq $sourceArguments[$stack + 'AuthHeader'] -and $request.token -ceq $sourceArguments[$stack + 'Token']) 'Preview inputs or provider-specific actual request bindings diverged.'
    }
    foreach ($phase in $preview.phases) {
        $planned = ($observed | Where-Object { $_.phase -ceq $phase.phase } | Measure-Object -Property parallel -Sum).Sum
        Confirm ($planned -eq $phase.requestsAllStacks) 'Preview phase counts do not match scheduled slots.'
    }
    Confirm (($observed | Measure-Object -Property parallel -Sum).Sum -eq $preview.totalPlannedRequests) 'Preview total does not match scheduled slots.'
}
Microsoft.PowerShell.Utility\Write-Host "PASS $checked offline schedule checks. A provider was never contacted."
