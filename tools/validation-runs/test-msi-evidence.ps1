$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script = Join-Path $root 'scripts/test-msi.ps1'
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$null, [ref]$errors)
if ($errors.Count) { throw "MSI harness failed the parser: $errors" }
foreach ($name in @('New-MsiAcceptanceResult', 'Test-MsiDowngradeEvidence')) {
    $function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if (-not $function) { throw "Expected evidence function not found: $name" }
    Invoke-Expression $function.Extent.Text
}

$result = New-MsiAcceptanceResult
if (@($result.Values | Where-Object { $_ -cne 'NOT RUN' }).Count -ne 0) {
    throw 'A fresh MSI summary cannot claim installation or upgrade.'
}
$log = Join-Path ([IO.Path]::GetTempPath()) ('parux-msi-fixture-' + [Guid]::NewGuid().ToString('N') + '.log')
try {
    if (Test-MsiDowngradeEvidence 1603 $log) { throw 'No log incorrectly passed.' }
    Set-Content -LiteralPath $log -Value 'MSI installation ended prematurely.'
    if (Test-MsiDowngradeEvidence 1603 $log) { throw 'Unrelated failure incorrectly passed.' }
    Set-Content -LiteralPath $log -Value 'LaunchConditions: A newer version of PaRuX is already installed.'
    if (Test-MsiDowngradeEvidence 0 $log) { throw 'Successful downgrade incorrectly passed.' }
    if (Test-MsiDowngradeEvidence 1618 $log) { throw 'Concurrent installation incorrectly passed.' }
    if (-not (Test-MsiDowngradeEvidence 1603 $log)) { throw 'Authored downgrade guard evidence was rejected.' }
} finally {
    Remove-Item -LiteralPath $log -Force -ErrorAction SilentlyContinue
}
Write-Host 'MSI evidence regression passed; no native installation was executed.'
