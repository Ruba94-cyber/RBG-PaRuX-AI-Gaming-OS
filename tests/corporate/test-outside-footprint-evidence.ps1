param([string]$Harness = (Join-Path $PSScriptRoot 'measure-corporate-lite.ps1'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Only load arithmetic over synthetic snapshots. Never invoke the harness,
# Get-OutsideFootprint, registry access, a process, or report collection.
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Harness, [ref]$null, [ref]$errors)
if ($errors.Count -gt 0) { throw 'Corporate acceptance harness failed syntax parsing.' }
foreach ($name in @('Compare-OutsideFootprint', 'Get-OutsideFootprintEvidenceFailure')) {
    $definition = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if (-not $definition) { throw "Missing production evidence function: $name" }
    Invoke-Expression $definition.Extent.Text
}

$failures = [Collections.Generic.List[string]]::new()
$count = 0
function Check([bool]$Condition, [string]$Label) {
    $script:count++
    if (-not $Condition) { $script:failures.Add($Label) }
}
function Snapshot([hashtable]$Files, [hashtable]$Regs) { [pscustomobject]@{ Files = $Files; Regs = $Regs } }

$before = Snapshot @{ 'private-fixture-a' = '1|11'; 'private-fixture-b' = '2|22' } @{ 'private-fixture-r' = '1|2' }
foreach ($case in @(
    @{ name = 'same'; after = $before; changed = 0; removed = 0 },
    @{ name = 'empty'; prior = (Snapshot @{} @{}); after = (Snapshot @{} @{}); changed = 0; removed = 0 },
    @{ name = 'file removed'; after = (Snapshot @{ 'private-fixture-a' = '1|11' } $before.Regs); changed = 0; removed = 1 },
    @{ name = 'registry removed'; after = (Snapshot $before.Files @{}); changed = 0; removed = 1 },
    @{ name = 'both removed'; after = (Snapshot @{} @{}); changed = 0; removed = 3 },
    @{ name = 'file added'; after = (Snapshot @{ 'private-fixture-a' = '1|11'; 'private-fixture-b' = '2|22'; 'private-added' = '3|33' } $before.Regs); changed = 1; removed = 0 },
    @{ name = 'registry updated'; after = (Snapshot $before.Files @{ 'private-fixture-r' = '1|3' }); changed = 1; removed = 0 },
    @{ name = 'same counts replaced'; after = (Snapshot @{ 'private-fixture-a' = '1|11'; 'different' = '2|22' } $before.Regs); changed = 1; removed = 1 },
    @{ name = 'changed and removed'; after = (Snapshot @{ 'private-fixture-a' = '2|11' } @{}); changed = 1; removed = 2 }
)) {
    $prior = if ($case.ContainsKey('prior')) { $case.prior } else { $before }
    $delta = Compare-OutsideFootprint $prior $case.after
    Check ($delta.NewOrChanged.Count -eq $case.changed -and $delta.Removed -eq $case.removed) "delta: $($case.name)"
    $result = Get-OutsideFootprintEvidenceFailure @{ new_or_changed = $delta.NewOrChanged.Count; removed = $delta.Removed }
    Check (($null -ne $result) -eq ($case.changed -gt 0 -or $case.removed -gt 0)) "strict gate: $($case.name)"
    Check ("$result" -notlike '*private-fixture*') "no private entry in outcome: $($case.name)"
}
foreach ($case in @(
    @{ name = 'missing report'; report = $null },
    @{ name = 'legacy missing removals'; report = @{ new_or_changed = 0 } },
    @{ name = 'missing changes'; report = @{ removed = 0 } },
    @{ name = 'negative'; report = @{ new_or_changed = 0; removed = -1 } },
    @{ name = 'string'; report = @{ new_or_changed = '0'; removed = 0 } },
    @{ name = 'boolean'; report = @{ new_or_changed = 0; removed = $false } },
    @{ name = 'array'; report = @{ new_or_changed = @(0, 0); removed = 0 } }
)) {
    $rejected = $false
    try { $rejected = $null -ne (Get-OutsideFootprintEvidenceFailure $case.report) }
    catch { $rejected = $true }
    Check $rejected "unconfirmed: $($case.name)"
}
Check ($null -eq (Get-OutsideFootprintEvidenceFailure @{ new_or_changed = [long]0; removed = 0 })) 'valid zero counts'
$production = $ast.Extent.Text
Check ($production.Contains('$outsideDelta = Compare-OutsideFootprint $outsideBefore $outsideAfter')) 'actual measurement uses the symmetric comparison'
Check ($production.Contains('removed = $outsideDelta.Removed')) 'actual report includes the removed count'
Check ($production.Contains('$outsideFailure = Get-OutsideFootprintEvidenceFailure $R.outside_portable_writes')) 'actual strict gate consumes the count'
foreach ($failure in $failures) { Write-Output "FAIL: $failure" }
Write-Output "Corporate outside-footprint fixtures: $($count - $failures.Count)/$count."
if ($failures.Count) { throw 'One or more outside-footprint cases failed.' }
