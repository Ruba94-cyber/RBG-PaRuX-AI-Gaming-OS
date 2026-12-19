# Verify the real entry point with inert Windows/Session observers; never start a UI, restore, or build.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$policy = Join-Path $PSScriptRoot 'require-ui-smoke-session.ps1'
. $policy
foreach ($sample in @(
    @{ Interactive = $true; Session = 1; Expected = $true },
    @{ Interactive = $false; Session = 1; Expected = $false },
    @{ Interactive = $true; Session = 0; Expected = $false },
    @{ Interactive = $true; Session = -1; Expected = $false }
)) {
    if ((Test-PaRuXUiSmokeSessionSignal -UserInteractive $sample.Interactive -SessionId $sample.Session) -ne $sample.Expected) {
        throw 'Unexpected UI smoke session admission.'
    }
}

$temp = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('parux-ui-preflight-' + [Guid]::NewGuid().ToString('N')))).FullName
try {
    $fixture = Join-Path $temp 'verify-main-local.ps1'
    $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'verify-main-local.ps1'))
    # Terminate before root/path access in the accepted case. The real preflight remains unchanged.
    $boundary = '$root = (Resolve-Path'
    if ($source.Split([string[]]@($boundary), [StringSplitOptions]::None).Length -ne 2) { throw 'Fixture boundary moved.' }
    $source = $source.Replace($boundary, "throw 'fixture reached source resolution'; $boundary")
    [IO.File]::WriteAllText($fixture, $source)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'assert-unified-local-pilot-inputs.ps1') -Destination $temp
    [IO.File]::WriteAllText((Join-Path $temp 'require-native-windows-amd64.ps1'), 'function Assert-PaRuXNativeWindowsAmd64 {}')
    $sessionHelper = Join-Path $temp 'require-ui-smoke-session.ps1'
    $observer = [IO.File]::ReadAllText($policy)
    $receiptRoot = Join-Path $temp 'unexpected-receipts'

    function Assert-FixtureExit([bool]$UiSmoke, [string]$ExpectedPrefix) {
        try {
            & $fixture -ResultsDirectory $receiptRoot -UiSmoke:$UiSmoke
        } catch {
            if ($_.Exception.Message.StartsWith($ExpectedPrefix, [StringComparison]::Ordinal) -and
                -not (Test-Path -LiteralPath $receiptRoot)) { return }
            throw
        }
        throw 'The combined runner unexpectedly continued.'
    }

    foreach ($signal in 'NOT INTERACTIVE', 'NOT VERIFIED') {
        [IO.File]::WriteAllText($sessionHelper, $observer + "`nfunction Get-PaRuXUiSmokeSessionSignal { return '$signal' }")
        Assert-FixtureExit $true 'PaRuX UI smoke requires a logged-in interactive Windows desktop.'
        Assert-FixtureExit $false 'fixture reached source resolution'
    }
    [IO.File]::WriteAllText($sessionHelper, $observer + "`nfunction Get-PaRuXUiSmokeSessionSignal { return 'OBSERVED INTERACTIVE SESSION SIGNALS' }")
    Assert-FixtureExit $true 'fixture reached source resolution'
} finally {
    Remove-Item -LiteralPath $temp -Force -Recurse
}
Write-Host 'UI smoke session preflight: four policy cases, five inert runner cases. Native Windows and FlaUI NOT RUN.'
