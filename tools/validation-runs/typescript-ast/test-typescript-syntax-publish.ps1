#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $VerifiedPackDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Capture expected nonzero MSBuild cases rather than having pwsh throw on stderr.
$PSNativeCommandUseErrorActionPreference = $false
$fixture = Join-Path $PSScriptRoot 'package-publish-fixture.proj'
$pack = [IO.Path]::GetFullPath($VerifiedPackDirectory)
$temp = [IO.Directory]::CreateTempSubdirectory('parux-typescript-publish-test-')
try {
    function Test-Publish([string] $Destination, [string[]] $Properties, [string] $Refusal = '') {
        $messages = @(dotnet msbuild $fixture -nologo -t:Publish "-p:PublishDir=$Destination" @Properties 2>&1)
        if ($Refusal -eq '') {
            if ($LASTEXITCODE -ne 0) { throw "Publish unexpectedly failed: $($messages -join ' ')" }
        } elseif ($LASTEXITCODE -eq 0 -or ($messages -join ' ') -notmatch [regex]::Escape($Refusal)) {
            throw "Expected publish refusal did not occur: $($messages -join ' ')"
        }
    }

    $default = Join-Path $temp.FullName 'default'
    Test-Publish $default @('-p:RuntimeIdentifier=win-x64')
    if (Test-Path -LiteralPath (Join-Path $default 'typescript-syntax')) { throw 'Default publish copied runtime.' }
    Write-Output 'PASS: default publish includes no TypeScript tooling.'

    $out = Join-Path $temp.FullName 'optional'
    $optional = @('-p:RuntimeIdentifier=win-x64', "-p:PaRuXTypeScriptSyntaxPackDirectory=$pack")
    Test-Publish $out $optional
    if (@(Get-ChildItem -LiteralPath $out -File -Recurse -Force).Count -ne 6) { throw 'Wrong optional pack size.' }
    Write-Output 'PASS: opt-in win-x64 publish verified six exact files.'

    Test-Publish $out @('-p:RuntimeIdentifier=win-x64') 'A leftover optional TypeScript syntax pack is present.'
    Write-Output 'PASS: disabling the option does not silently retain a stale pack.'

    Test-Publish (Join-Path $temp.FullName 'wrong-arch') @('-p:RuntimeIdentifier=win-arm64',
        "-p:PaRuXTypeScriptSyntaxPackDirectory=$pack") 'requires a win-x64 publish.'
    Write-Output 'PASS: an incompatible target architecture is refused.'

    Test-Publish (Join-Path $temp.FullName 'changed-output') ($optional + '-p:BreakOutput=true') 'published file with an unverified SHA-256.'
    Write-Output 'PASS: a changed output file fails verification.'

    Test-Publish (Join-Path $temp.FullName 'extra-output') ($optional + '-p:ExtraOutput=true') 'contains an unexpected set of files.'
    Write-Output 'PASS: unrelated files cannot enter the optional output.'

    $invalid = Join-Path $temp.FullName 'changed-input-pack'
    Copy-Item -LiteralPath $pack -Destination $invalid -Recurse
    $worker = Join-Path $invalid 'worker.mjs'
    $workerFile = [IO.File]::Open($worker, 'Open', 'ReadWrite', 'None')
    try {
        $first = $workerFile.ReadByte()
        $workerFile.Position = 0
        $workerFile.WriteByte([byte]($first -bxor 1))
    } finally { $workerFile.Dispose() }
    $refused = Join-Path $temp.FullName 'changed-input-publish'
    Test-Publish $refused @('-p:RuntimeIdentifier=win-x64',
        "-p:PaRuXTypeScriptSyntaxPackDirectory=$invalid") 'input with an unverified SHA-256.'
    if (Test-Path -LiteralPath (Join-Path $refused 'typescript-syntax')) { throw 'Invalid pack reached copy stage.' }
    Write-Output 'PASS: same-size altered input is refused before copy.'
} finally { $temp.Delete($true) }
