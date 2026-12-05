$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script = Join-Path $root 'scripts/test-msi.ps1'
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$null, [ref]$errors)
if ($errors.Count) { throw "MSI harness failed the parser: $errors" }
foreach ($name in @('New-MsiAcceptanceResult', 'Test-MsiDowngradeEvidence', 'Get-MsiInputEvidence', 'Assert-MsiInputEvidence', 'Invoke-Msi', 'Invoke-CheckedMsi')) {
    $function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if (-not $function) { throw "Expected evidence function not found: $name" }
    Invoke-Expression $function.Extent.Text
}

# Inspect the actual dispatch graph without running the native host checks.
$dispatches = @($ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -in @('Invoke-Msi', 'Invoke-CheckedMsi')
}, $true))
$native = @($dispatches | Where-Object { $_.GetCommandName() -eq 'Invoke-Msi' })
$checked = @($dispatches | Where-Object { $_.GetCommandName() -eq 'Invoke-CheckedMsi' })
if ($native.Count -ne 1 -or $checked.Count -ne 5 -or $native[0].Extent.Text -notlike '*$Operation*') {
    throw 'The acceptance lifecycle no longer dispatches every MSI operation through the input check.'
}

$result = New-MsiAcceptanceResult
if (@($result.Values | Where-Object { $_ -cne 'NOT RUN' }).Count -ne 0) {
    throw 'A fresh MSI summary cannot claim installation or upgrade.'
}
# Exercise the extracted production command without invoking Windows Installer.
$logRoot = [IO.Path]::GetTempPath()
function Start-Process {
    param([string]$FilePath, [string]$ArgumentList, [switch]$Wait, [switch]$PassThru)
    if ($FilePath -cne 'msiexec.exe' -or -not $Wait -or -not $PassThru -or $ArgumentList -notlike '* /norestart *') {
        throw 'Unexpected installer invocation.'
    }
    [pscustomobject]@{ ExitCode = $script:simulatedExitCode }
}
$msiResult = New-MsiAcceptanceResult
foreach ($expectSuccess in @($true, $false)) {
    foreach ($script:simulatedExitCode in @(3010, 1641)) {
        $msiResult.rebootCheck = 'NOT RUN'
        $rejected = $false
        try { Invoke-Msi '/shadow-fixture' 'inert' $expectSuccess | Out-Null }
        catch { $rejected = $_.Exception.Message -like '*indicating a restart*' }
        if (-not $rejected -or $msiResult.rebootCheck -cne 'FAIL') {
            throw "MSI restart code $script:simulatedExitCode could advance a run."
        }
    }
}
$msiResult.rebootCheck = 'NOT RUN'
$script:simulatedExitCode = 0
if ((Invoke-Msi '/shadow-fixture' 'inert') -ne 0) { throw 'Zero exit code was rejected.' }
$script:simulatedExitCode = 1603
if ((Invoke-Msi '/shadow-fixture' 'inert' $false) -ne 1603 -or $msiResult.rebootCheck -cne 'NOT RUN') {
    throw 'Downgrade failure must still proceed to the WiX message check.'
}
Remove-Item Function:Start-Process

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
$fixtureMsi = Join-Path ([IO.Path]::GetTempPath()) ('parux-msi-bytes-' + [Guid]::NewGuid().ToString('N') + '.msi')
try {
    [IO.File]::WriteAllBytes($fixtureMsi, [byte[]](97, 98, 99)) # inert bytes, never executed
    $baseline = Get-MsiInputEvidence $fixtureMsi
    if ($baseline.sizeBytes -ne 3 -or $baseline.sha256 -cne 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad') {
        throw 'MSI evidence did not record the exact input length and SHA-256.'
    }
    Assert-MsiInputEvidence $fixtureMsi $baseline
    [IO.File]::WriteAllBytes($fixtureMsi, [byte[]](97, 98, 100))
    $rejected = $false
    try { Assert-MsiInputEvidence $fixtureMsi $baseline }
    catch { $rejected = $_.Exception.Message -like 'An MSI input changed*' }
    if (-not $rejected) { throw 'A same-length change to MSI input was accepted.' }
    $script:launches = 0
    function Start-Process {
        param([string]$FilePath, [string]$ArgumentList, [switch]$Wait, [switch]$PassThru)
        $script:launches++
        if ($ArgumentList -notlike '* /norestart *' -or
            ($ArgumentList -notlike '/i *' -and $ArgumentList -notlike '/x *')) {
            throw 'Unexpected installer arguments.'
        }
        [pscustomobject]@{ ExitCode = $script:simulatedExitCode }
    }
    foreach ($operation in @('/i', '/x')) {
        $rejected = $false
        try { Invoke-CheckedMsi $fixtureMsi $baseline $operation 'inert' | Out-Null }
        catch { $rejected = $_.Exception.Message -like 'An MSI input changed*' }
        if (-not $rejected -or $script:launches -ne 0) { throw 'Changed package was not stopped before invocation.' }
    }
    [IO.File]::WriteAllBytes($fixtureMsi, [byte[]](97, 98, 99))
    $script:simulatedExitCode = 0
    if ((Invoke-CheckedMsi $fixtureMsi $baseline '/x' 'inert') -ne 0) { throw 'Matching uninstall input was rejected.' }
    $script:simulatedExitCode = 1638
    if ((Invoke-CheckedMsi $fixtureMsi $baseline '/i' 'inert' $false) -ne 1638 -or $script:launches -ne 2) {
        throw 'Matching downgrade input or its exit code was rejected.'
    }
    Remove-Item Function:Start-Process
} finally {
    Remove-Item -LiteralPath $fixtureMsi -Force -ErrorAction SilentlyContinue
}
Write-Host 'MSI evidence regression passed; no native installation was executed.'
