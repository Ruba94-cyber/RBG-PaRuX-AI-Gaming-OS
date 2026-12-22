# This fixture never calls native Windows Installer APIs or the lifecycle harness.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'scripts/test-msi.ps1'
. (Join-Path $PSScriptRoot 'corporate-local-package-path.ps1')
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'MSI registration fixture could not parse the lifecycle harness.' }
$helpers = @('Read-MsiLifecyclePreflight', 'Invoke-MsiPinnedPairInspection', 'Get-MsiLifecycleProductCodes',
    'Read-MsiLifecycleArtifactMetadata', 'Assert-MsiRegistrationStage', 'Get-MsiHeldInputEvidence',
    'Get-MsiInputEvidence', 'Assert-MsiMeasuredInput', 'Get-PlainMsiInspectionFile',
    'Assert-MsiInspectionInputsUnchanged', 'Assert-MsiUpgradePair', 'ConvertTo-MsiProductVersion',
    'Test-MsiAvailablePayloadMetadata')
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

$nativeSource = Join-Path $PSScriptRoot 'msi-readonly-properties.cs'
# Validate the actual interop declaration in the compiler; do not invoke it.
if (-not ('PaRuX.Validation.MsiReadOnlyProperties' -as [type])) { Add-Type -Path $nativeSource }
Check ($null -ne [PaRuX.Validation.MsiReadOnlyProperties].GetMethod('QueryProductState') -and
    (Get-Content -LiteralPath $nativeSource -Raw).Contains('MsiQueryProductStateW(code.ToString("B").ToUpperInvariant())')) 'Unexpected native product-state reader.'

$source = $ast.Extent.Text
$inspection = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.IfStatementAst] -and
        $node.Clauses[0].Item1.Extent.Text -ceq '$InspectUpgradePair'
}, $true)
Check ($null -ne $inspection -and $inspection.Extent.Text -cnotmatch 'QueryProductState|IncludeProductCode|VerifyProductRegistration') 'Inspection cannot observe installed registration.'
$initial = $source.IndexOf("'initial' " + '$readProductState', [StringComparison]::Ordinal)
$mutation = $source.IndexOf('New-Item -ItemType Directory -Path $logRoot', [StringComparison]::Ordinal)
Check ($initial -ge 0 -and $initial -lt $mutation) 'Installation must not begin before initial registration is observed.'
foreach ($stage in @('previousInstall', 'cleanInstall', 'upgrade', 'downgradeGuard', 'uninstall')) {
    $probe = $source.IndexOf(("'{0}' " -f $stage) + '$readProductState', [StringComparison]::Ordinal)
    $positive = $source.IndexOf(('$msiResult.' + $stage + " = 'PASS'"), [StringComparison]::Ordinal)
    Check ($probe -gt $initial -and $positive -gt $probe) "Registration was not checked before the $stage pass."
}
Check ($source.IndexOf("'repair' " + '$readProductState', [StringComparison]::Ordinal) -gt
    $source.IndexOf('$repair = Invoke-MsiMissingCliRepair', [StringComparison]::Ordinal)) 'Opt-in repair bypassed registration review.'

$current = '{d05c96bf-92c8-46a1-a268-c5125a043814}'
$previous = '{80f62c90-bc73-4f3d-b289-f6536f90a0bc}'
$family = '{18af946a-abf7-4401-8962-564070f8a617}'
$pair = Get-MsiLifecycleProductCodes @('5.1.0', $family, $current.ToUpperInvariant()) @('5.0.0', $family, $previous)
$clean = Get-MsiLifecycleProductCodes @('5.1.0', $family, $current)
Check ($pair.current -ceq $current -and $pair.previous -ceq $previous) 'Exact distinct codes were not normalized.'
Check ($clean.current -ceq $current -and $null -eq $clean.previous) 'Clean case cannot name a prior product.'
foreach ($bad in @('', $current.Trim('{}'), '{00000000-0000-0000-0000-000000000000}', " $current")) {
    $failed = $false
    try { Get-MsiLifecycleProductCodes @('5.1.0', $family, $bad) | Out-Null } catch { $failed = $true }
    Check $failed 'Invalid or missing ProductCode was accepted.'
}
$failed = $false
try { Get-MsiLifecycleProductCodes @('5.1.0', $family, $current) @('5.0.0', $family, $current.ToUpperInvariant()) | Out-Null } catch { $failed = $true }
Check $failed 'An upgrade must have distinct ProductCode registrations.'

$script:calls = [Collections.Generic.List[string]]::new()
$script:states = @{}
$reader = {
    param([string]$code)
    if (-not $script:states.ContainsKey($code)) { throw 'An unrelated product was requested.' }
    $script:calls.Add($code)
    $script:states[$code]
}
$evidence = @{ stages = @{} }
foreach ($fixture in @(
    @{ stage = 'initial'; candidate = -1; baseline = -1 },
    @{ stage = 'previousInstall'; candidate = -1; baseline = 5 },
    @{ stage = 'upgrade'; candidate = 5; baseline = -1 },
    @{ stage = 'downgradeGuard'; candidate = 5; baseline = -1 },
    @{ stage = 'repair'; candidate = 5; baseline = -1 },
    @{ stage = 'uninstall'; candidate = -1; baseline = -1 })) {
    $script:states = @{ $current = $fixture.candidate; $previous = $fixture.baseline }
    $script:calls.Clear()
    Assert-MsiRegistrationStage $evidence $pair $fixture.stage $reader
    Check ($evidence.stages[$fixture.stage] -ceq 'PASS' -and ($script:calls -join ',') -ceq "$current,$previous") "The $($fixture.stage) stage must see only its exact reviewed products."
}
$script:states = @{ $current = 5 }
$script:calls.Clear()
Assert-MsiRegistrationStage $evidence $clean 'cleanInstall' $reader
Check ($script:calls.Count -eq 1 -and $script:calls[0] -ceq $current) 'Clean installation queried an unrelated product.'

foreach ($case in @(
    @{ stage = 'upgrade'; candidate = 5; baseline = 5; evidence = 'FAIL' },
    @{ stage = 'downgradeGuard'; candidate = -1; baseline = 5; evidence = 'FAIL' },
    @{ stage = 'uninstall'; candidate = -1; baseline = 5; evidence = 'FAIL' },
    @{ stage = 'uninstall'; candidate = 5; baseline = -1; evidence = 'FAIL' },
    @{ stage = 'uninstall'; candidate = -1; baseline = 2; evidence = 'UNCONFIRMED' },
    @{ stage = 'uninstall'; candidate = -1; baseline = 1; evidence = 'UNCONFIRMED' },
    @{ stage = 'uninstall'; candidate = -1; baseline = -2; evidence = 'UNCONFIRMED' },
    @{ stage = 'uninstall'; candidate = -1; baseline = $null; evidence = 'UNCONFIRMED' },
    @{ stage = 'uninstall'; candidate = '-1'; baseline = -1; evidence = 'UNCONFIRMED' })) {
    $script:states = @{ $current = $case.candidate; $previous = $case.baseline }
    $failed = $false
    try { Assert-MsiRegistrationStage $evidence $pair $case.stage $reader } catch { $failed = $true }
    Check ($failed -and $evidence.stages[$case.stage] -ceq $case.evidence) 'Stale product, wrong context or ambiguous registration evidence counted as pass.'
}
$failed = $false
try { Assert-MsiRegistrationStage $evidence $pair 'uninstall' { throw 'Synthetic unavailable' } } catch { $failed = $true }
Check ($failed -and $evidence.stages.uninstall -ceq 'UNCONFIRMED') 'An unavailable native observer was treated as absence.'

$root = [IO.Directory]::CreateTempSubdirectory('parux-msi-product-registration-fixture-')
$msi = Join-Path $root.FullName 'candidate.msi'
$baseline = Join-Path $root.FullName 'baseline.msi'
try {
    [IO.File]::WriteAllText($msi, 'inert candidate')
    [IO.File]::WriteAllText($baseline, 'inert baseline')
    $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
    $pins = @{ current = (Get-MsiInputEvidence $msi -RequireExactLocal)
        previous = (Get-MsiInputEvidence $baseline -RequireExactLocal) }
    $script:observed = [Collections.Generic.List[string]]::new()
    $script:fixtureCandidatePath = $msi
    $script:fixtureBaselinePath = $baseline
    $script:fixtureCurrentCode = $current
    $script:fixturePreviousCode = $previous
    $script:fixtureFamily = $family
    $properties = {
        param($path)
        $script:observed.Add($path)
        if ($path -ceq $script:fixtureCandidatePath) { @('5.1.0', $script:fixtureFamily, $script:fixtureCurrentCode) }
        elseif ($path -ceq $script:fixtureBaselinePath) { @('5.0.0', $script:fixtureFamily, $script:fixturePreviousCode) }
        else { throw 'Unreviewed MSI input reached Property table read.' }
    }
    $b = Read-MsiLifecyclePreflight $msi $baseline $pins $windows $properties -VerifyProductRegistration
    Check ($b.current.sha256 -ceq $pins.current.sha256 -and $b.previous.sha256 -ceq $pins.previous.sha256 -and
        $b.productCodes.current -ceq $current -and $b.productCodes.previous -ceq $previous -and
        $script:observed.Count -eq 2) 'Pinned inputs did not carry exact ProductCodes from their original metadata reads.'
    $script:observed.Clear()
    $a = Read-MsiLifecyclePreflight $msi '' @{ current = $pins.current } $windows $properties -VerifyProductRegistration
    Check ($a.current.sha256 -ceq $pins.current.sha256 -and $a.productCodes.current -ceq $current -and
        $null -eq $a.productCodes.previous -and $script:observed.Count -eq 1) 'Clean preflight did not preserve the exact candidate.'
    $legacy = Read-MsiLifecyclePreflight $msi $baseline $null $windows $properties -VerifyProductRegistration
    Check ($legacy.current.sha256 -ceq $pins.current.sha256 -and $legacy.previous.sha256 -ceq $pins.previous.sha256 -and
        $legacy.productCodes.previous -ceq $previous -and $legacy.upgradePair.currentProductVersion -ceq '5.1.0') 'Unpinned reporting must still bind the ProductCodes to its exact held input digests.'
    $script:observed.Clear()
    $failed = $false
    try {
        $wrong = @{ current = @{ sha256 = 'f' * 64; sizeBytes = $pins.current.sizeBytes } }
        Read-MsiLifecyclePreflight $msi '' $wrong $windows $properties -VerifyProductRegistration | Out-Null
    } catch { $failed = $true }
    Check ($failed -and $script:observed.Count -eq 0) 'A mismatched pin reached the ProductCode reader.'
}
finally {
    [IO.File]::Delete($msi)
    [IO.File]::Delete($baseline)
    $root.Delete($false)
}
"PASS: MSI installed-product evidence fixtures ($count checks; no native Installer calls)."
