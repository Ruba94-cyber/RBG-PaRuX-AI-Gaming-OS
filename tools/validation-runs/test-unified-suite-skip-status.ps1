# Evaluate exact status code with inert ports; never invoke a native test runner.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'verify-main-local.ps1'), [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count) { throw 'Invalid unified runner syntax.' }
$stage = $ast.Find({
    param($n)
    $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-VerifiedSuite'
}, $true)
$final = $ast.Find({
    param($n)
    $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and
        $n.Left.Extent.Text -ceq '$results.status' -and
        $n.Right.Extent.Text.Contains('PASS_WITH_SKIPS')
}, $true)
if (-not $stage -or -not $final) { throw 'Expected unified status logic was not found.' }
. ([scriptblock]::Create($stage.Extent.Text))
$overall = [scriptblock]::Create($final.Extent.Text)
function Invoke-Checked([string]$Name, [string[]]$Arguments) {}
function Resolve-PaRuXLocalValidationOutput([string]$Path) { $Path }
function Read-PaRuXTrxEvidence([string]$Path, [string[]]$RequiredClasses, [string[]]$RequiredTests) { $script:proof }

$ResultsDirectory = 'inert'
$cases = @(
    @{ Skips = 2; Status = 'PASS'; FullStatus = 'NOT RUN'; Expected = 'PASS_WITH_SKIPS' }
    @{ Skips = 0; Status = 'PASS'; FullStatus = 'PASS_WITH_SKIPS'; Expected = 'PASS_WITH_SKIPS' }
    @{ Skips = 1; Status = 'PASS'; FullStatus = 'PASS'; Expected = 'PASS_WITH_SKIPS' }
    @{ Skips = 0; Status = 'PASS'; FullStatus = 'NOT RUN'; Expected = 'PASS' }
    @{ Skips = 0; Status = 'FAIL'; FullStatus = 'NOT RUN'; Expected = 'FAIL' }
)
foreach ($case in $cases) {
    $script:proof = @{ status = $case.Status; notExecuted = $case.Skips }
    $FullSuite = $case.FullStatus -ne 'NOT RUN'
    $results = @{ status = 'FAIL'; suites = @{ focused = 'NOT RUN'; serverFull = @{ status = $case.FullStatus } } }
    $rejected = $false
    try { Invoke-VerifiedSuite 'Focused' 'focused' 'inert.trx' @() } catch { $rejected = $true }
    if ($case.Status -eq 'FAIL') {
        if (-not $rejected -or $results.suites.focused.status -ne 'FAIL') { throw 'Failed proof was not rejected.' }
        continue
    }
    if ($rejected) { throw 'Coherent diagnostic evidence was rejected.' }
    $expectedFocused = if ($case.Skips -gt 0) { 'PASS_WITH_SKIPS' } else { 'PASS' }
    & $overall
    if ($results.suites.focused.status -cne $expectedFocused -or $results.status -cne $case.Expected) {
        throw 'Skipped focused evidence must propagate without upgrading the requested run to PASS.'
    }
}
$script:proof = @{ status = 'PASS'; notExecuted = 1 }
$rejected = $false
try { Invoke-VerifiedSuite 'Strict' 'sandbox' 'inert.trx' @() -RequireAllExecuted } catch { $rejected = $true }
if (-not $rejected -or $results.suites.sandbox.status -ne 'FAIL') { throw 'Strict smoke must continue rejecting skipped proof.' }
'PASS: unified status distinguishes skipped diagnostics, fully run diagnostics, failure and strict smoke.'
