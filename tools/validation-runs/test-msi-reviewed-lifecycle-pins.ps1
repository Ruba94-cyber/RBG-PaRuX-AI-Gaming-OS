$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'scripts/test-msi.ps1'
. (Join-Path $PSScriptRoot 'corporate-local-package-path.ps1')
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'The MSI lifecycle parser rejected the MSI harness.' }
$helpers = @('Read-MsiInspectionPin', 'Resolve-MsiLifecyclePins', 'Get-PlainMsiInspectionFile',
    'Get-MsiHeldInputEvidence', 'Get-MsiInputEvidence', 'Assert-MsiMeasuredInput', 'Assert-MsiInputEvidence', 'Invoke-CheckedMsi',
    'Assert-MsiUpgradePair', 'ConvertTo-MsiProductVersion', 'Assert-MsiInspectionInputsUnchanged',
    'Invoke-MsiPinnedPairInspection', 'Read-MsiLifecyclePreflight')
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
$preflight = ($commands | Where-Object { $_.GetCommandName() -ceq 'Read-MsiLifecyclePreflight' } | Select-Object -First 1)
$mutation = ($commands | Where-Object { $_.GetCommandName() -ceq 'New-Item' } | Select-Object -First 1)
Check ($resolve.Extent.EndOffset -lt $nativeGuard.Extent.StartOffset) 'Validate reviewed option scope before any native work.'
Check ($preflight.Extent.Text.Contains('$lifecyclePins') -and $preflight.Extent.EndOffset -lt $mutation.Extent.StartOffset) 'Use derived pins before any test-state or lifecycle mutation.'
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

    $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
    $family = '{F69DACAC-90BA-435D-9990-872ACE68B543}'
    $script:propertyVisits = 0
    $reader = {
        param($path)
        $script:propertyVisits++
        foreach ($fixture in @($msi, $baseline)) {
            $available = $null
            try {
                # Write intent without changing contents: a completed
                # candidate must keep BOTH read leases through both queries.
                $available = [IO.File]::Open($fixture, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]::None)
            } catch [IO.IOException] { }
            finally {
                if ($null -ne $available) { $available.Dispose() }
            }
            Check ($null -eq $available) 'A pinned input lease was released before property inspection finished.'
        }
        if ($path -ceq $msi) { @('5.1.0', $family) }
        elseif ($path -ceq $baseline) { @('5.0.0', $family) }
        else { throw 'Unexpected property input.' }
    }
    $preflight = Read-MsiLifecyclePreflight $msi $baseline $upgrade $windows $reader
    Check ($script:propertyVisits -eq 2) 'The exact current and previous properties were not observed.'
    Check ($preflight.current.sha256 -ceq $observed.sha256 -and $preflight.previous.sha256 -ceq $old.sha256 -and
        $preflight.upgradePair.currentProductVersion -ceq '5.1.0' -and
        $preflight.upgradePair.previousProductVersion -ceq '5.0.0' -and
        $preflight.upgradePair.upgradeCode -ceq $family.ToLowerInvariant()) 'The exact held pair was not preserved as lifecycle metadata.'
    Check (@($preflight.current.Keys | Where-Object { $_ -notin @('sizeBytes', 'sha256') }).Count -eq 0) 'Internal path restrictions leaked into lifecycle artifact identity.'

    $cleanPreflight = Read-MsiLifecyclePreflight $msi '' $clean $windows { throw 'A clean lane cannot read upgrade metadata.' }
    Check ($cleanPreflight.current.sha256 -ceq $observed.sha256 -and $null -eq $cleanPreflight.previous -and $null -eq $cleanPreflight.upgradePair) 'A clean lane cannot bind an upgrade pair.'
    $legacyPreflight = Read-MsiLifecyclePreflight $msi $baseline $null $windows {
        param($path)
        if ($path -ceq $msi) { @('5.1.0', $family) } else { @('5.0.0', $family) }
    }
    Check ($legacyPreflight.current.sha256 -ceq $observed.sha256 -and $legacyPreflight.upgradePair.currentProductVersion -ceq '5.1.0') 'Unpinned upgrade diagnostic behaviour changed.'

    $badPair = @{ current = $upgrade.current; previous = @{ sizeBytes = $old.sizeBytes; sha256 = 'f' * 64 } }
    $script:propertyVisits = 0
    $mismatch = $false
    try { Read-MsiLifecyclePreflight $msi $baseline $badPair $windows $reader | Out-Null }
    catch { $mismatch = $_.Exception.Message -like '*Pinned MSI bytes do not match*' }
    Check ($mismatch -and $script:propertyVisits -eq 0) 'A wrong baseline pin reached the property probe.'
    if (-not $windows) {
        $stamp = [IO.File]::GetLastWriteTimeUtc($baseline)
        $drift = $false
        try {
            Read-MsiLifecyclePreflight $msi $baseline $upgrade $windows {
                param($path)
                if ($path -ceq $msi) {
                    [IO.File]::SetLastWriteTimeUtc($baseline, $stamp.AddHours(-1))
                    @('5.1.0', $family)
                } else { @('5.0.0', $family) }
            } | Out-Null
        } catch { $drift = $_.Exception.Message -like '*changed during inspection*' }
        finally { [IO.File]::SetLastWriteTimeUtc($baseline, $stamp) }
        Check $drift 'A changed held observation was credited as lifecycle metadata.'
    }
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
