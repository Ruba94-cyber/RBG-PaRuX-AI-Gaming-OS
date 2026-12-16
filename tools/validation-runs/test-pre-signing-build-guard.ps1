[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$helper = Join-Path $root 'scripts/pre-signing-receipt.ps1'
. $helper

# Neither real builder is launched. Verify their actual lexical scope before
# using an inert child process to exercise the shared synchronization primitive.
foreach ($name in 'build-msi.ps1', 'build-corporate-lite.ps1') {
    $tokens = $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $root "scripts/$name"), [ref]$tokens, [ref]$errors)
    if (@($errors).Count -ne 0) { throw "Invalid builder script syntax: $name" }
    $guards = @($ast.EndBlock.Statements | Where-Object {
        $_ -is [System.Management.Automation.Language.TryStatementAst] -and
            $_.Body.Extent.Text.Contains('Enter-PaRuXCandidateBuild')
    })
    if ($guards.Count -ne 1 -or $null -eq $guards[0].Finally) {
        throw "$name must own one top-level guard with deterministic cleanup."
    }
    $body = $guards[0].Body.Extent.Text
    $entries = @($guards[0].Body.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -eq 'Enter-PaRuXCandidateBuild'
    }, $true))
    if ($entries.Count -ne 1 -or $entries[0].CommandElements.Count -ne 1) {
        throw "$name must use the shared default guard name."
    }
    $guardOffset = $body.IndexOf('$candidateBuildMutex = Enter-PaRuXCandidateBuild', [StringComparison]::Ordinal)
    $gateOffset = $body.IndexOf('Assert-PaRuXCandidateSource', [StringComparison]::Ordinal)
    $testOffset = $body.IndexOf('Test-Path', [StringComparison]::Ordinal)
    $receiptOffset = $body.IndexOf('Write-PaRuXPreSigningReceipt', [StringComparison]::Ordinal)
    $cleanup = $guards[0].Finally.Extent.Text
    if ($gateOffset -lt 0 -or $guardOffset -le $gateOffset -or $testOffset -le $guardOffset -or
        $receiptOffset -le $testOffset -or
        -not $cleanup.Contains('$candidateBuildMutex.ReleaseMutex()') -or
        -not $cleanup.Contains('$candidateBuildMutex.Dispose()')) {
        throw "$name must hold the guard from before output checks until after receipt publication."
    }
    Write-Host "PASS: $name guard scope"
}

$command = Get-Command Enter-PaRuXCandidateBuild -CommandType Function
$guardParameter = @($command.ScriptBlock.Ast.Body.ParamBlock.Parameters |
    Where-Object { $_.Name.VariablePath.UserPath -eq 'MutexName' })
if ($guardParameter.Count -ne 1 -or
    $guardParameter[0].DefaultValue.Value -cne 'Global\PaRuX.UnsignedWindowsCandidate.v1') {
    throw 'The production guard must cover Windows sessions with one fixed name.'
}
Write-Host 'PASS: both production entrypoints share one machine-wide name'

$fixture = Join-Path ([IO.Path]::GetTempPath()) ('parux-pre-sign-guard-' + [Guid]::NewGuid().ToString('N'))
$child = $null
$fixtureMutexName = 'Global\PaRuX.UnsignedWindowsCandidate.Test.' + [Guid]::NewGuid().ToString('N')
try {
    [IO.Directory]::CreateDirectory($fixture) | Out-Null
    $ready = Join-Path $fixture 'ready'
    $stop = Join-Path $fixture 'stop'
    $childScript = Join-Path $fixture 'child.ps1'
    @'
param([string]$Helper, [string]$Ready, [string]$Stop, [string]$FixtureMutexName)
$ErrorActionPreference = 'Stop'
. $Helper
$mutex = Enter-PaRuXCandidateBuild -MutexName $FixtureMutexName
try {
    [IO.File]::WriteAllText($Ready, 'owned')
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (-not [IO.File]::Exists($Stop)) {
        if ($deadline.Elapsed.TotalSeconds -ge 15) { throw 'Fixture owner timed out.' }
        Start-Sleep -Milliseconds 50
    }
} finally {
    try { $mutex.ReleaseMutex() }
    finally { $mutex.Dispose() }
}
'@ | Set-Content -LiteralPath $childScript
    $shellPath = (Get-Process -Id $PID).Path
    $arguments = '-NoProfile -NonInteractive -File "{0}" "{1}" "{2}" "{3}" "{4}"' -f $childScript, $helper, $ready, $stop, $fixtureMutexName
    $child = Start-Process -FilePath $shellPath -ArgumentList $arguments -PassThru
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (-not [IO.File]::Exists($ready)) {
        if ($child.HasExited -or $deadline.Elapsed.TotalSeconds -ge 10) {
            throw 'Fixture owner did not acquire the guard.'
        }
        Start-Sleep -Milliseconds 50
    }

    $contender = $null
    $refused = $false
    try {
        $contender = Enter-PaRuXCandidateBuild -MutexName $fixtureMutexName
    } catch {
        if ($_.Exception.Message -notlike '*candidate build is already active*') { throw }
        $refused = $true
    } finally {
        if ($null -ne $contender) {
            try { $contender.ReleaseMutex() }
            finally { $contender.Dispose() }
        }
    }
    if (-not $refused) { throw 'A second process entered while the child owned the guard.' }
    Write-Host 'PASS: independent contender is refused without waiting for the owner'

    [IO.File]::WriteAllText($stop, 'done')
    if (-not $child.WaitForExit(5000) -or $child.ExitCode -ne 0) { throw 'Fixture owner did not exit cleanly.' }
    $next = Enter-PaRuXCandidateBuild -MutexName $fixtureMutexName
    try { $next.ReleaseMutex() }
    finally { $next.Dispose() }
    Write-Host 'PASS: a new process can acquire after the previous owner releases'
} finally {
    if ($null -ne $child) {
        try {
            if (-not $child.HasExited) { $child.Kill(); $null = $child.WaitForExit(5000) }
        } finally { $child.Dispose() }
    }
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
