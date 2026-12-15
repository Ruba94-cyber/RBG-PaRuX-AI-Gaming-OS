# Inert preflight and syntax tests; do not invoke the native runner.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'verify-main-local.ps1'), [ref]$null, [ref]$errors)
if ($errors.Count) { throw 'Invalid unified runner syntax.' }
$commands = @($ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst]
}, $true))
$guard = @($commands | Where-Object { $_.GetCommandName() -ceq 'Assert-PaRuXUnifiedLocalPilotInputs' })
$boundary = @($commands | Where-Object { $_.GetCommandName() -cin @('Assert-PaRuXNativeWindowsAmd64', 'New-Item', 'Invoke-Checked') })
if ($guard.Count -ne 1 -or $boundary.Count -lt 3 -or
    @($boundary | Where-Object { $_.Extent.StartOffset -lt $guard[0].Extent.StartOffset }).Count -ne 0) {
    throw 'Owner pilot inputs must be rejected before native or evidence work.'
}
. (Join-Path $PSScriptRoot 'assert-unified-local-pilot-inputs.ps1')

$fake = 'must-not-appear'
$cases = @('PARUX_LIVE_HF_SMOKE', 'PARUX_PLAYNITE_REAL', 'PARUX_PLAYNITE_LIBRARY',
    'PARUX_COMFY_REAL_ROOT', 'PARUX_REAL_INSTALLER', 'PARUX_REAL_GOAL_HOSTS', 'PARUX_UAI04_REAL_CHAT',
    'PARUX_BIC11_LLAMA_ENDPOINT', 'PARUX_BIC11_LOG', 'PARUX_LLAMA_SMOKE_PORT', 'PARUX_LLAMA_SMOKE_KEY_FILE')
foreach ($key in $cases) {
    $prior = [Environment]::GetEnvironmentVariable($key, 'Process')
    try {
        [Environment]::SetEnvironmentVariable($key, $fake, 'Process')
        $message = ''
        try { Assert-PaRuXUnifiedLocalPilotInputs } catch { $message = $_.Exception.Message }
        if (-not $message.Contains($key) -or $message.Contains($fake) -or
            [Environment]::GetEnvironmentVariable($key, 'Process') -cne $fake) {
            throw 'Unified preflight must reject and preserve each owner input without disclosing its value.'
        }
    } finally {
        [Environment]::SetEnvironmentVariable($key, $prior, 'Process')
    }
}
'PASS: unified guard order and eleven redacted, unmodified owner pilot inputs.'
