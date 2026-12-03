# Portable parse-only check. Never invokes the Windows runner or any native probe.
$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot 'verify-main-local.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw "Runner parse errors: $errors" }

$assignments = @($ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.AssignmentStatementAst]
}, $true))
$initializer = @($assignments | Where-Object { $_.Left.Extent.Text -ceq '$results' })
if ($initializer.Count -ne 1) { throw 'Expected one result initializer.' }
$tables = @($initializer[0].Right.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.HashtableAst]
}, $true))
$entry = @($tables[0].KeyValuePairs | Where-Object { $_.Item1.Value -ceq 'gamingReturnToAiNative' })
if ($entry.Count -ne 1 -or $entry[0].Item2.Extent.Text -cne "'NOT RUN'") {
    throw 'The native gate must have an explicit NOT RUN result.'
}
$nativeOccurrences = @($tokens | Where-Object { $_.Text -match '(?i)gamingReturnToAiNative' })
if ($nativeOccurrences.Count -ne 1) { throw 'This runner must not override the native result.' }

$focused = @($assignments | Where-Object { $_.Left.Extent.Text -ceq '$focusedClasses' })
if ($focused.Count -ne 1) { throw 'Expected one focused suite initializer.' }
$cases = @($focused[0].Right.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
        $node.Value -ceq 'GamingRestoreConfirmationTests'
}, $true))
if ($cases.Count -ne 1) { throw 'The managed Gaming restore tests must be in the focused suite.' }
Write-Host 'Gaming Return to AI evidence contract verified (parse-only; native acceptance NOT RUN).'
