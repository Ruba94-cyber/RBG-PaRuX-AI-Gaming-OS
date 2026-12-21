# Runs the exact read-only path syntax and ancestor walk without invoking the native runner.
#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'local-validation-output.ps1')
$base = Join-Path ([IO.Path]::GetTempPath()) ('parux-output-fixture-' + [Guid]::NewGuid().ToString('N'))
$script:passed = 0

function Refused([scriptblock]$Action, [string]$Expected) {
    try { & $Action; throw 'No refusal from the read-only output admission.' }
    catch {
        if (!$_.Exception.Message.Contains($Expected, [StringComparison]::Ordinal)) { throw }
    }
    $script:passed++
}

try {
    foreach ($path in @('C:\validation\private reports', 'D:/reports/2026-12', 'artifacts/local-validation', '.\local-output')) {
        Assert-PaRuXLocalValidationPathSyntax $path
        $passed++
    }
    foreach ($path in @('\\host\share\reports', '//host/share/reports', '\\?\C:\reports', '\\.\C:\reports',
            'file:\reports', 'Fake::C:\reports', 'R:relative', '\current-drive\reports', 'C:\reports:stream',
            'C:\reports*', 'C:\reports?', "C:\reports`nnew")) {
        Refused { Assert-PaRuXLocalValidationPathSyntax $path } 'literal local drive path'
    }
    foreach ($path in @('C:\reports\NUL.txt', 'C:\reports\COM¹', 'C:\reports\LPT2.part', 'C:\reports\file. ', 'out\ambiguous.\nested')) {
        Refused { Assert-PaRuXLocalValidationPathSyntax $path } 'ambiguous path components'
    }

    $ordinary = Join-Path $base 'ordinary [evidence]'
    $null = [IO.Directory]::CreateDirectory($ordinary)
    Assert-PaRuXOrdinaryValidationOutputTree $ordinary
    $passed++
    $uncreated = Join-Path $ordinary 'future/nested'
    Assert-PaRuXOrdinaryValidationOutputTree $uncreated -AllowMissing
    if ([IO.Directory]::Exists($uncreated)) { throw 'Read-only admission created a directory.' }
    $passed++
    Refused { Assert-PaRuXOrdinaryValidationOutputTree $uncreated } 'no longer exists'
    $bad = Join-Path $base 'ordinary-file'
    [IO.File]::WriteAllText($bad, 'fixture obstruction')
    Refused { Assert-PaRuXOrdinaryValidationOutputTree $bad -AllowMissing } 'non-directory path components'
    Refused { Assert-PaRuXOrdinaryValidationOutputTree (Join-Path $bad 'nested') -AllowMissing } 'non-directory path components'
    $link = Join-Path $base 'redirected'
    $type = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    $redirectTarget = Join-Path $base 'redirect-target'
    $null = [IO.Directory]::CreateDirectory($redirectTarget)
    $null = New-Item -ItemType $type -Path $link -Target $redirectTarget
    Refused { Assert-PaRuXOrdinaryValidationOutputTree $link } 'redirected, offline'
    Refused { Assert-PaRuXOrdinaryValidationOutputTree (Join-Path $link 'future') -AllowMissing } 'redirected, offline'
    if (@(Get-ChildItem -LiteralPath $ordinary).Count -gt 0 -or @(Get-ChildItem -LiteralPath $redirectTarget).Count -gt 0) { throw 'Read-only check changed the fixture destination.' }

    $runner = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'verify-main-local.ps1'))
    $preLease = $runner.IndexOf('$reviewedResultsRoot = Resolve-PaRuXLocalValidationOutput $ResultsDirectory -AllowMissing', [StringComparison]::Ordinal)
    $lease = $runner.IndexOf('$runGate = Enter-PaRuXThrottledRun', [StringComparison]::Ordinal)
    $recheck = $runner.IndexOf('Resolve-PaRuXLocalValidationOutput $reviewedResultsRoot -AllowMissing', [StringComparison]::Ordinal)
    $create = $runner.IndexOf('New-Item -ItemType Directory -Path $ResultsDirectory', [StringComparison]::Ordinal)
    $child = $runner.IndexOf('Resolve-PaRuXLocalValidationOutput $ResultsDirectory', $create, [StringComparison]::Ordinal)
    $handoff = $runner.IndexOf("Invoke-VerifiedSuite 'Focused integration regressions'", [StringComparison]::Ordinal)
    if ($preLease -lt 0 -or $preLease -ge $lease -or $lease -ge $recheck -or $recheck -ge $create -or
        $create -ge $child -or $child -ge $handoff) { throw 'Output review is not ordered before lease, creation and suite handoff.' }
    $passed++
    Write-Host "$passed passed; no native validation was invoked."
} finally {
    if (Test-Path -LiteralPath $base) { Remove-Item -LiteralPath $base -Recurse -Force }
}
