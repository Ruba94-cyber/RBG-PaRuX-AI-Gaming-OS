# Test only the release verifier's package parser and wiring. No APK, SDK tool, installer or signer is needed.
[CmdletBinding()]
param([string]$Verifier = (Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'scripts/verify-release-assets.ps1'))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$tokens = $null; $diagnostics = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Verifier, [ref]$tokens, [ref]$diagnostics)
if ($diagnostics.Count -ne 0) { throw 'Release verifier did not parse.' }
$helpers = @($ast.EndBlock.Statements | Where-Object {
    $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
    $_.Name -ceq 'Assert-AndroidReleasePackageBadging'
})
if ($helpers.Count -ne 1) { throw 'Expected one Android package badging verifier.' }
. ([scriptblock]::Create($helpers[0].Extent.Text))

$good = "package: name='com.parux.android' versionCode='7' versionName='1.9.4'"
$cases = @(
    @{ label = 'exact release package'; text = $good; code = 0; reason = '' }
    @{ label = 'other normal badging fields'; text = "$good platformBuildVersionName='Android 15' compileSdkVersion='35'`r`napplication-label:'PaRuX'"; code = 0; reason = '' }
    @{ label = 'repeated identity name'; text = "$good compileSdkVersion='35' name='com.example.fixture'"; code = 0; reason = 'repeats a package identity field' }
    @{ label = 'case-aliased identity code'; text = "$good VersionCode='8'"; code = 0; reason = 'repeats a package identity field' }
    @{ label = 'repeated identity version name'; text = "$good versionName='1.9.3'"; code = 0; reason = 'repeats a package identity field' }
    @{ label = 'debug package'; text = $good.Replace('com.parux.android', 'com.parux.android.debug'); code = 0; reason = 'package name' }
    @{ label = 'different package'; text = $good.Replace('com.parux.android', 'com.example.fixture'); code = 0; reason = 'package name' }
    @{ label = 'case alias'; text = $good.Replace('com.parux.android', 'com.PaRuX.android'); code = 0; reason = 'package name' }
    @{ label = 'failed tool with otherwise valid output'; text = $good; code = 1; reason = 'aapt2 could not read' }
    @{ label = 'matching versions outside package declaration'; text = $good.Replace('package:', 'application:'); code = 0; reason = 'exactly one' }
    @{ label = 'repeated packages'; text = "$good`n$good"; code = 0; reason = 'exactly one' }
    @{ label = 'ambiguous case variant package row'; text = "$good`nPackage: ignored"; code = 0; reason = 'exactly one' }
    @{ label = 'wrong version'; text = $good.Replace('1.9.4', '1.9.3'); code = 0; reason = 'versionName' }
    @{ label = 'wrong code'; text = $good.Replace("'7'", "'8'"); code = 0; reason = 'versionCode' }
    @{ label = 'overflowed code'; text = $good.Replace("'7'", "'9999999999'"); code = 0; reason = 'versionCode' }
    @{ label = 'malformed code'; text = $good.Replace("'7'", "'07'"); code = 0; reason = 'exact APK package declaration' }
)
foreach ($case in $cases) {
    $observed = ''
    try { Assert-AndroidReleasePackageBadging $case.text $case.code '1.9.4' 7 }
    catch { $observed = $_.Exception.Message }
    if (($case.reason.Length -eq 0 -and $observed.Length -ne 0) -or
        ($case.reason.Length -ne 0 -and -not $observed.Contains($case.reason))) {
        throw "$($case.label): unexpected result '$observed'."
    }
}

# Bind the successful command invocation's saved status and output to this exact parser,
# before the signed APK is included in the manifest.
$invocation = '$badging = @(& $aapt2Path dump badging $apk 2>&1) -join "`n"'
$required = '\s+\$aapt2ExitCode = \$LASTEXITCODE\s+Assert-AndroidReleasePackageBadging \$badging \$aapt2ExitCode \$Version \$gradle\.Code'
if ($ast.Extent.Text -cnotmatch ([regex]::Escape($invocation) + $required)) {
    throw 'The Android release lane must validate the exact aapt2 invocation output and exit status.'
}
'17 signed-Android manifest parser and caller wiring checks PASS.'
