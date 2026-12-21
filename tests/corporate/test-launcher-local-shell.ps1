# Static wrapper/ZIP-policy fixtures. Never invoke cmd.exe or the application.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scripts = Join-Path $PSScriptRoot '../../scripts'
. (Join-Path $scripts 'portable-layout.ps1')

$tokens = $null
$issues = $null
$build = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $scripts 'build-corporate-lite.ps1'), [ref]$tokens, [ref]$issues)
if ($issues.Count) { throw 'Corporate packaging script did not parse.' }
$templatePath = Join-Path $scripts 'corporate-entrypoint-text.ps1'
$template = [System.Management.Automation.Language.Parser]::ParseFile($templatePath, [ref]$tokens, [ref]$issues)
if ($issues.Count) { throw 'Corporate entrypoint template did not parse.' }
. $templatePath
$wrappers = @($template.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
        $node.Value.StartsWith('@echo off', [StringComparison]::Ordinal) -and
        $node.Value.Contains('%PARUX_PACKAGE%\PaRuX.exe')
}, $true))
if ($wrappers.Count -ne 3) { throw 'Expected the offline, download and CPU-only wrappers.' }

$calls = @($build.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -ceq 'Write-PaRuXCorporateEntryPointText'
}, $true))
if ($calls.Count -ne 4 -or -not $build.Extent.Text.Contains('. (Join-Path $PSScriptRoot "corporate-entrypoint-text.ps1")')) {
    throw 'The real package producer does not wire all four template writes.'
}
$stage = [IO.Directory]::CreateTempSubdirectory('parux-entrypoint-producer-fixture-')
try {
    $appStage = [IO.Directory]::CreateDirectory((Join-Path $stage.FullName 'app')).FullName
    $launchersStage = [IO.Directory]::CreateDirectory((Join-Path $stage.FullName 'launchers')).FullName
    $entryPointText = Get-PaRuXCorporateEntryPointText
    foreach ($call in $calls) { & ([scriptblock]::Create($call.Extent.Text)) }
    $expectedNames = @('app/parux.corporate', 'launchers/Start PaRuX Corporate Lite.cmd',
        'launchers/Start PaRuX Corporate Model Downloads.cmd', 'launchers/Start PaRuX Corporate Lite (CPU only).cmd')
    $actual = @(Get-ChildItem -LiteralPath $stage.FullName -Recurse -File)
    if ($actual.Count -ne $expectedNames.Count -or ($entryPointText.Keys -join '|') -cne ($expectedNames -join '|')) {
        throw 'Producer did not write the exact four file names.'
    }
    foreach ($name in $expectedNames) {
        $contents = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes((Join-Path $stage.FullName $name)))
        $expected = $entryPointText[$name].Replace("`r`n", "`n").Replace("`n", "`r`n") + "`r`n"
        if ($contents -cne $expected -or $contents -cmatch '[^\x20-\x7e\r\n]') {
            throw 'Producer did not write exact ASCII/CRLF template bytes.'
        }
    }
    Write-Output 'PASS: actual producer call sites stage four exact stable ASCII/CRLF members'
} finally { $stage.Delete($true) }

function Assert-WrapperRefused([string]$Name, [string]$Text) {
    $rejected = $false
    try { Assert-PaRuXCorporateLauncherLocalShell $Text }
    catch {
        if ($_.Exception.Message -notlike '*disable delayed expansion locally*') { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw ('Invalid launcher passed: ' + $Name) }
    Write-Output ('PASS: ' + $Name)
}
foreach ($wrapper in $wrappers) {
    Assert-PaRuXCorporateLauncherLocalShell $wrapper.Value
    if (-not $wrapper.Value.Contains('set "PARUX_DATA_ROOT=%PARUX_PACKAGE%\PaRuXData"') -or
        -not $wrapper.Value.Contains('set "PARUX_LOCALAI_STATE_DIR=%PARUX_PACKAGE%\PaRuXData"') -or
        -not $wrapper.Value.Contains('start "" "%PARUX_PACKAGE%\PaRuX.exe"')) { throw 'Wrapper path settings changed.' }
    Write-Output 'PASS: generated wrapper has local mode before exact path resolution'
}

$valid = $wrappers[0].Value
$guard = 'setlocal DisableDelayedExpansion'
$root = 'for %%I in ("%~dp0..") do set "PARUX_PACKAGE=%%~fI"'
Assert-PaRuXCorporateLauncherLocalShell ($valid -replace '\r?\n', "`r`n")
Write-Output 'PASS: Windows line endings preserve the scope'
Assert-WrapperRefused 'plain setlocal inherits delayed expansion' ($valid.Replace($guard, 'setlocal'))
Assert-WrapperRefused 'delayed expansion cannot be explicitly enabled' ($valid.Replace($guard, 'setlocal EnableDelayedExpansion'))
Assert-WrapperRefused 'a comment does not set cmd mode' ($valid.Replace($guard, 'rem ' + $guard))
Assert-WrapperRefused 'scope cannot start after package path resolution' (
    $valid.Replace($guard, $root).Replace($root + "`n" + $root, $root + "`n" + $guard).
        Replace($root + "`r`n" + $root, $root + "`r`n" + $guard))
Assert-WrapperRefused 'later endlocal cannot restore inherited mode' ($valid + "`r`nendlocal")
Assert-WrapperRefused 'later nested scope cannot enable delayed expansion' ($valid + "`r`n@setlocal EnableDelayedExpansion")

$zipValidation = $build.Find({
    param($node)
    $node -is [System.Management.Automation.Language.ForEachStatementAst] -and
        $node.Condition.Extent.Text.Trim() -ceq '@($cpuOnlyText, $offlineText, $onlineText)'
}, $true)
if ($null -eq $zipValidation -or -not $zipValidation.Body.Extent.Text.Contains(
    'Assert-PaRuXCorporateLauncherLocalShell -Text $cmdText')) { throw 'Finished ZIP wrapper guard is not wired.' }
Write-Output 'PASS: finished ZIP guards all three wrapper variants'
