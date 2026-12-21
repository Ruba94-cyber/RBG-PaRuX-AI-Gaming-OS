$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'scripts/test-msi.ps1'
. (Join-Path $PSScriptRoot 'corporate-local-package-path.ps1')
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'The MSI lifecycle parser rejected the MSI harness.' }
$helpers = @('Read-MsiInspectionPin', 'Resolve-MsiLifecyclePins', 'Get-PlainMsiInspectionFile',
    'Get-MsiHeldInputEvidence', 'Get-MsiInputEvidence', 'Assert-MsiMeasuredInput', 'Assert-MsiInputEvidence', 'Invoke-CheckedMsi')
foreach ($name in $helpers) {
    $function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if ($null -eq $function) { throw "Required production helper was not found: $name." }
    Invoke-Expression $function.Extent.Text
}

$count = 0
function Check($Condition, [string]$Failure) {
    if (-not $Condition) { throw $Failure }
    $script:count++
}

# Observe the real source ordering, not a second fake invocation planner.
$commands = @($ast.FindAll({
    param($n)
    $n -is [System.Management.Automation.Language.CommandAst]
}, $true))
$nativeGuard = ($commands | Where-Object { $_.GetCommandName() -ceq 'Assert-PaRuXNativeWindowsAmd64' } | Select-Object -Last 1)
$resolve = ($commands | Where-Object { $_.GetCommandName() -ceq 'Resolve-MsiLifecyclePins' } | Select-Object -First 1)
$current = ($commands | Where-Object { $_.Extent.Text -ceq 'Assert-MsiMeasuredInput $currentInput $lifecyclePins.current' } | Select-Object -First 1)
$previous = ($commands | Where-Object { $_.Extent.Text -ceq 'Assert-MsiMeasuredInput $previousInput $lifecyclePins.previous' } | Select-Object -First 1)
$properties = ($commands | Where-Object { $_.Extent.Text -like 'Assert-MsiUpgradePair (*::Read($CurrentMsi))*' } | Select-Object -First 1)
$mutation = ($commands | Where-Object { $_.GetCommandName() -ceq 'New-Item' } | Select-Object -First 1)
Check ($resolve.Extent.EndOffset -lt $nativeGuard.Extent.StartOffset) 'Validate reviewed option scope before any native work.'
Check ($current.Extent.EndOffset -lt $properties.Extent.StartOffset -and
    $previous.Extent.EndOffset -lt $properties.Extent.StartOffset -and
    $properties.Extent.EndOffset -lt $mutation.Extent.StartOffset) 'Require both package pins before metadata or mutation.'
foreach ($command in @($commands | Where-Object {
    $_.GetCommandName() -in @('Invoke-CheckedMsi', 'Invoke-MsiMissingCliRepair', 'Assert-MsiInputEvidence') -and
    $_.Extent.Text -match '\$(CurrentMsi|PreviousMsi)'
})) {
    $expectedVariable = if ($command.Extent.Text.Contains('$PreviousMsi')) { '$previousBound' } else { '$currentBound' }
    Check ($command.Extent.Text.Contains($expectedVariable)) 'A real lifecycle branch lost its original reviewed pin.'
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('parux-reviewed-msi-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $msi = Join-Path $root 'candidate.msi'
    $baseline = Join-Path $root 'baseline.msi'
    [IO.File]::WriteAllText($msi, 'inert candidate')
    [IO.File]::WriteAllText($baseline, 'inert baseline')
    $observed = Get-MsiInputEvidence $msi -RequireExactLocal
    $old = Get-MsiInputEvidence $baseline -RequireExactLocal
    Check ($observed.sizeBytes -gt 0 -and $observed.sha256 -cne $old.sha256) 'Use distinct inert payloads.'
    $candidateFlags = @{
        ExpectedCurrentSha256 = $observed.sha256
        ExpectedCurrentSizeBytes = [string]$observed.sizeBytes
    }
    $pair = $candidateFlags + @{
        ExpectedPreviousSha256 = $old.sha256
        ExpectedPreviousSizeBytes = [string]$old.sizeBytes
    }
    $clean = Resolve-MsiLifecyclePins $true $false $false $candidateFlags
    $upgrade = Resolve-MsiLifecyclePins $true $true $false $pair
    Check ($clean.current.requireExactLocal -and $null -eq $clean.previous) 'Clean lifecycle admitted the wrong scope.'
    Check ($upgrade.current.requireExactLocal -and $upgrade.previous.requireExactLocal) 'Upgrade did not retain both path restrictions.'
    Check ($null -eq (Resolve-MsiLifecyclePins $false $false $false @{})) 'Legacy input controls changed.'
    Assert-MsiMeasuredInput $observed $clean.current
    Assert-MsiMeasuredInput $old $upgrade.previous
    foreach ($case in @(
        @{ Use = $false; Pair = $false; Only = $false; Flags = $candidateFlags },
        @{ Use = $true; Pair = $false; Only = $false; Flags = @{} },
        @{ Use = $true; Pair = $true; Only = $false; Flags = $candidateFlags },
        @{ Use = $true; Pair = $false; Only = $false; Flags = $pair },
        @{ Use = $true; Pair = $true; Only = $true; Flags = $pair },
        @{ Use = $true; Pair = $false; Only = $false; Flags = @{ ExpectedCurrentSha256 = $observed.sha256; ExpectedCurrentSizeBytes = '1.0' } },
        @{ Use = $true; Pair = $false; Only = $false; Flags = @{ ExpectedCurrentSha256 = $observed.sha256.ToUpperInvariant(); ExpectedCurrentSizeBytes = '15' } },
        @{ Use = $true; Pair = $true; Only = $false; Flags = ($candidateFlags + @{ ExpectedPreviousSha256 = $observed.sha256; ExpectedPreviousSizeBytes = '15' }) }
    )) {
        $blocked = $false
        try { Resolve-MsiLifecyclePins $case.Use $case.Pair $case.Only $case.Flags | Out-Null }
        catch { $blocked = $true }
        Check $blocked 'An incomplete, mixed, aliased or unauthorized pin set was accepted.'
    }

    $script:observedDispatches = 0
    function Invoke-Msi {
        param($Arguments, $Name, $ExpectSuccess)
        $script:observedDispatches++
        if ($Arguments -notmatch '^/(i|x|fp) ') { throw 'Unexpected inert dispatch.' }
        return 0
    }
    Check ((Invoke-CheckedMsi $msi $clean.current /i 'fixture') -eq 0) 'Exact inert clean launch preparation failed.'
    Check ((Invoke-CheckedMsi $baseline $upgrade.previous /i 'fixture') -eq 0) 'Exact inert baseline launch preparation failed.'
    [IO.File]::WriteAllText($msi, 'other candidate')
    $changed = Get-MsiInputEvidence $msi -RequireExactLocal
    Check ($changed.sizeBytes -eq $observed.sizeBytes) 'Changed fixture must match the reviewed length.'
    $wrongInitial = $false
    try { Assert-MsiMeasuredInput $changed $clean.current }
    catch { $wrongInitial = $_.Exception.Message -like '*did not match the reviewed pin*' }
    Check $wrongInitial 'The initial measurement accepted unreviewed same-size bytes.'
    foreach ($operation in @('/i', '/fp', '/x')) {
        $blocked = $false
        try { Invoke-CheckedMsi $msi $clean.current $operation 'fixture' | Out-Null }
        catch { $blocked = $_.Exception.Message -like '*did not match the reviewed pin*' }
        Check $blocked 'A replaced inert package reached the operation.'
    }
    $wrongBaseline = $false
    try { Assert-MsiMeasuredInput $observed $upgrade.previous }
    catch { $wrongBaseline = $_.Exception.Message -like '*did not match the reviewed pin*' }
    Check $wrongBaseline 'A separately reviewed previous MSI was not required.'
    Check ($script:observedDispatches -eq 2) 'A rejected pin caused a lifecycle dispatch.'

    # Parse real CLI guard refusals. No run below can pass the native/action
    # guard, even on a Windows machine, and no disposable-host flag supplied.
    $exe = if ($PSVersionTable.PSEdition -eq 'Desktop') { 'powershell.exe' } else { 'pwsh' }
    foreach ($options in @(
        @{ Args = @('-PinLifecycleInputs'); Text = '*reviewed current MSI*' },
        @{ Args = @('-ExpectedCurrentSizeBytes', '15'); Text = '*require explicit PinLifecycleInputs*' },
        @{ Args = @('-PinLifecycleInputs','-PinsOnly'); Text = '*requires the explicit read-only mode*' },
        @{ Args = @('-PinLifecycleInputs','-InspectUpgradePair','-PinsOnly'); Text = '*distinct_pinned_pair_required_without_runtime_options*' }
    )) {
        $argsForCase = $options.Args
        $result = & $exe -NoProfile -File $script -CurrentMsi $msi @argsForCase 2>&1
        Check ($LASTEXITCODE -ne 0 -and ($result -join " ") -like $options.Text) 'Mixed CLI flags did not stop in the expected read-only branch.'
    }
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
Write-Output "PASS: $count reviewed lifecycle pin and scope checks (no installer was invoked)."
