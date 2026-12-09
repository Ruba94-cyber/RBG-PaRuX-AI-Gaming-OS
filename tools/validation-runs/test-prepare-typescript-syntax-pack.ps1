#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $NodeArchive,
    [Parameter(Mandatory)] [string] $TypeScriptArchive
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$tool = Join-Path $PSScriptRoot 'prepare-typescript-syntax-pack.ps1'
$temp = [System.IO.Directory]::CreateTempSubdirectory('parux-typescript-pack-test-')
try {
    $out = Join-Path $temp.FullName 'ready'
    $null = & $tool -NodeArchive $NodeArchive -TypeScriptArchive $TypeScriptArchive -OutputDirectory $out
    $expected = @{
        'node.exe' = '48d1892809ac34d21aed7b21b3fbf6d6a4273b34a6637215e02f2d8fcefcb38e'
        'LICENSE' = '64baf6633cdbe45fcb8c0cabcb9c278b325b1ff1f828b51481d4e4e2b4c8c7c6'
        'worker.mjs' = 'f913d68a75e377509e0a60fafa49d53ebc70dcceb57f4f8c09f110d6ad49bc59'
        'node_modules/typescript/LICENSE.txt' = 'a7d00bfd54525bc694b6e32f64c7ebcf5e6b7ae3657be5cc12767bce74654a47'
        'node_modules/typescript/ThirdPartyNoticeText.txt' = '1af3c68039c57e539422da82a4faada506ce6d0ea6f90e0b699d02dbcdb7a90c'
        'node_modules/typescript/lib/typescript.js' = '569177652966bd528c319171c7dd22860dbf72bde116cbc4f644f1d02bb12e39'
    }
    function Assert-PackIdentity {
        if (@(Get-ChildItem -LiteralPath $out -File -Recurse -Force).Count -ne $expected.Count) {
            throw 'Unexpected pack contents.'
        }
        foreach ($file in $expected.Keys) {
            if ((Get-FileHash -LiteralPath (Join-Path $out $file) -Algorithm SHA256).Hash -ne $expected[$file]) {
                throw 'Unexpected pack identity.'
            }
        }
        if (@(Get-ChildItem -LiteralPath $temp.FullName -Directory -Force -Filter '.parux-ts-*').Count -ne 0) {
            throw 'An intermediate directory survived.'
        }
    }

    Assert-PackIdentity
    Write-Output 'PASS: six pinned files and notices; no unrelated archive entries.'

    $rejected = $false
    try { $null = & $tool -NodeArchive $NodeArchive -TypeScriptArchive $TypeScriptArchive -OutputDirectory $out }
    catch {
        if ($_.Exception.Message -ne 'Output already exists.') { throw }
        $rejected = $true
    }
    if (!$rejected) { throw 'Existing pack was not refused.' }
    Assert-PackIdentity
    Write-Output 'PASS: existing pack refused and unchanged.'

    $bad = Join-Path $temp.FullName 'changed.tgz'
    [System.IO.File]::Copy([System.IO.Path]::GetFullPath($TypeScriptArchive), $bad)
    $mutator = [System.IO.File]::Open($bad, 'Open', 'ReadWrite', 'None')
    try {
        $mutator.Position = 32
        $first = $mutator.ReadByte()
        $mutator.Position = 32
        $mutator.WriteByte([byte]($first -bxor 1))
    } finally { $mutator.Dispose() }
    $failedOutput = Join-Path $temp.FullName 'must-not-exist'
    $rejected = $false
    try { $null = & $tool -NodeArchive $NodeArchive -TypeScriptArchive $bad -OutputDirectory $failedOutput }
    catch {
        if ($_.Exception.Message -ne 'An input did not match its exact size and SHA-256 pin.') { throw }
        $rejected = $true
    }
    if (!$rejected -or (Test-Path -LiteralPath $failedOutput)) { throw 'Changed archive was not refused before output.' }
    Assert-PackIdentity
    Write-Output 'PASS: same-size altered archive refused before staging.'

    if (!$IsWindows) {
        $redirect = Join-Path $temp.FullName 'redirected'
        $null = [System.IO.Directory]::CreateSymbolicLink($redirect, $out)
        $rejected = $false
        try { $null = & $tool -NodeArchive $NodeArchive -TypeScriptArchive $TypeScriptArchive -OutputDirectory (Join-Path $redirect 'new') }
        catch {
            if ($_.Exception.Message -ne 'Redirected paths are not supported.') { throw }
            $rejected = $true
        }
        if (!$rejected -or (Test-Path -LiteralPath (Join-Path $out 'new'))) { throw 'Redirected parent was not refused.' }
        Assert-PackIdentity
        Write-Output 'PASS: redirected parent refused. Native Windows reparse-point proof remains NOT RUN.'
    }
} finally { $temp.Delete($true) }
