param([string]$Harness = (Join-Path $PSScriptRoot 'measure-corporate-lite.ps1'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Load actual functions against fixtures only. Registry and file enumeration
# are fully replaced below; never run the harness or a native observation.
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Harness, [ref]$null, [ref]$errors)
if ($errors.Count -gt 0) { throw 'Corporate acceptance harness failed syntax parsing.' }
foreach ($name in @('Get-OutsideFootprint', 'Compare-OutsideFootprint', 'Get-OutsideFootprintEvidenceFailure')) {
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
    $result = Get-OutsideFootprintEvidenceFailure @{ coverage_complete = $true; new_or_changed = $delta.NewOrChanged.Count; removed = $delta.Removed }
    Check (($null -ne $result) -eq ($case.changed -gt 0 -or $case.removed -gt 0)) "strict gate: $($case.name)"
    Check ("$result" -notlike '*private-fixture*') "no private entry in outcome: $($case.name)"
}
foreach ($case in @(
    @{ name = 'missing report'; report = $null },
    @{ name = 'legacy missing removals'; report = @{ coverage_complete = $true; new_or_changed = 0 } },
    @{ name = 'missing changes'; report = @{ coverage_complete = $true; removed = 0 } },
    @{ name = 'negative'; report = @{ coverage_complete = $true; new_or_changed = 0; removed = -1 } },
    @{ name = 'string'; report = @{ coverage_complete = $true; new_or_changed = '0'; removed = 0 } },
    @{ name = 'boolean'; report = @{ coverage_complete = $true; new_or_changed = 0; removed = $false } },
    @{ name = 'array'; report = @{ coverage_complete = $true; new_or_changed = @(0, 0); removed = 0 } }
)) {
    $rejected = $false
    try { $rejected = $null -ne (Get-OutsideFootprintEvidenceFailure $case.report) }
    catch { $rejected = $true }
    Check $rejected "unconfirmed: $($case.name)"
}
Check ($null -eq (Get-OutsideFootprintEvidenceFailure @{ coverage_complete = $true; new_or_changed = [long]0; removed = 0 })) 'valid zero counts'
Check ($null -ne (Get-OutsideFootprintEvidenceFailure @{ new_or_changed = 0; removed = 0 })) 'legacy empty snapshots are not full coverage'
foreach ($coverage in @($false, 'true', 1)) {
    Check ($null -ne (Get-OutsideFootprintEvidenceFailure @{ coverage_complete = $coverage; new_or_changed = 0; removed = 0 })) 'coverage must be typed true'
}

function Get-ChildItem {
    param([string]$Path, [string]$LiteralPath, [switch]$Recurse, [int]$Depth,
        [switch]$File, [switch]$Force, [string]$Filter, [string]$ErrorAction)
    if ($ErrorAction -cne 'Stop') { throw 'Synthetic enumeration did not request mandatory error handling.' }
    if ($script:scanFault -eq 'file' -and $LiteralPath -eq 'fixture-temp') { throw 'Synthetic private file error' }
    if ($script:scanFault -eq 'registry' -and $Path) { throw 'Synthetic private registry error' }
    if ($script:scanFault -eq 'registry-value' -and $Path) {
        $key = [pscustomobject]@{ Name = 'PaRuX fixture'; SubKeyCount = 0 }
        $key | Add-Member -MemberType ScriptMethod -Name GetValueNames -Value { throw 'Synthetic private value error' }
        $key
    }
}
$savedRoots = @($env:LOCALAPPDATA, $env:APPDATA, $env:TEMP)
try {
    $env:LOCALAPPDATA = 'fixture-local'; $env:APPDATA = 'fixture-roaming'; $env:TEMP = 'fixture-temp'
    foreach ($script:scanFault in @('none', 'file', 'registry', 'registry-value', 'missing-root')) {
        if ($script:scanFault -eq 'missing-root') { Remove-Item Env:TEMP }
        $snapshot = Get-OutsideFootprint
        Check ($snapshot.Complete -is [bool] -and $snapshot.Complete -eq ($script:scanFault -eq 'none')) "capture coverage: $script:scanFault"
        Check (($snapshot | ConvertTo-Json -Compress) -notmatch 'Synthetic private') "no private scan error: $script:scanFault"
    }
} finally {
    $env:LOCALAPPDATA, $env:APPDATA, $env:TEMP = $savedRoots
}
$production = $ast.Extent.Text
Check ($production.Contains('$outsideDelta = Compare-OutsideFootprint $outsideBefore $outsideAfter')) 'actual measurement uses the symmetric comparison'
Check ($production.Contains('coverage_complete = $outsideBefore.Complete -and $outsideAfter.Complete')) 'actual measurement requires complete coverage twice'
Check ($production.Contains('removed = $outsideDelta.Removed')) 'actual report includes the removed count'
Check ($production.Contains('$outsideFailure = Get-OutsideFootprintEvidenceFailure $R.outside_portable_writes')) 'actual strict gate consumes the count'
foreach ($failure in $failures) { Write-Output "FAIL: $failure" }
Write-Output "Corporate outside-footprint fixtures: $($count - $failures.Count)/$count."
if ($failures.Count) { throw 'One or more outside-footprint cases failed.' }
