<# Runs the shipped split and join scripts against disposable files; no signing or actual release assets. #>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$toolRoot = Split-Path -Parent $PSScriptRoot
$split = Join-Path $toolRoot 'split-release-asset.ps1'
$join = Join-Path $toolRoot 'join-release-asset.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('parux-join-fixture-' + [Guid]::NewGuid().ToString('N'))
$source = Join-Path $root 'release asset.bin'
$parts = Join-Path $root 'parts'
$published = Join-Path $root 'published'
$name = [IO.Path]::GetFileName($source)
$output = Join-Path $published $name
$first = Join-Path $parts "$name.part001"
$last = Join-Path $parts "$name.part003"
$list = Join-Path $parts "$name.parts.sha256.txt"
$legacyStage = "$output.joining"
$script:passed = 0

function Check([bool]$Condition, [string]$Label) {
    if (-not $Condition) { throw "FAIL: $Label" }
    $script:passed++
}

function Fails([scriptblock]$Operation) {
    try { & $Operation; return $false } catch { return $true }
}

function Invoke-Join([switch]$Replace) {
    & $join -FirstPart $first -OutputDirectory $published -Force:$Replace
}

try {
    New-Item -ItemType Directory -Path $root, $published | Out-Null
    $payload = [byte[]]::new(2MB + 137)
    [Random]::new(42).NextBytes($payload)
    [IO.File]::WriteAllBytes($source, $payload)
    [IO.File]::WriteAllText($legacyStage, 'untouched other staging')
    & $split -Path $source -OutputDirectory $parts -PartSizeBytes 1MB
    $gold = (Get-FileHash -LiteralPath $source).Hash
    $originalList = [IO.File]::ReadAllText($list)
    $originalLast = [IO.File]::ReadAllBytes($last)

    & $join -Directory $parts -Name $name -OutputDirectory $published
    Check ((Get-FileHash -LiteralPath $output).Hash -eq $gold) 'round-trip matches independent original hash'
    Check ([IO.File]::ReadAllText($legacyStage) -eq 'untouched other staging') 'independent legacy staging stays untouched'
    [IO.File]::WriteAllText($output, 'previous output')
    Check (Fails { Invoke-Join }) 'existing destination requires force'
    Check ([IO.File]::ReadAllText($output) -eq 'previous output') 'no-force refusal preserves previous output'

    foreach ($row in @(
        ($originalList.Split([char]10)[0]),
        ($originalList.Split([char]10)[0].ToUpperInvariant())
    )) {
        [IO.File]::WriteAllText($list, $originalList + $row + "`n")
        Check (Fails { Invoke-Join -Replace }) 'exact/case-colliding duplicate refuses publication'
        Check ([IO.File]::ReadAllText($output) -eq 'previous output') 'duplicate preserves old output'
    }

    [IO.File]::WriteAllText($list, ($originalList -replace "(?m)^[0-9a-f]{64}(?=  $([regex]::Escape($name))$)", ('0' * 64)))
    Check (Fails { Invoke-Join -Replace }) 'wrong whole hash refuses otherwise valid parts'
    Check ([IO.File]::ReadAllText($output) -eq 'previous output') 'failed whole hash preserves old output'
    [IO.File]::WriteAllText($list, $originalList)
    [IO.File]::WriteAllText($last, 'corrupt last part')
    Check (Fails { Invoke-Join -Replace }) 'corrupt late part refuses publication'
    Check ([IO.File]::ReadAllText($output) -eq 'previous output') 'late failed part preserves old output'
    [IO.File]::Delete($last)
    Check (Fails { Invoke-Join -Replace }) 'missing late part refuses publication'
    [IO.File]::WriteAllBytes($last, $originalLast)
    $extra = Join-Path $parts "$name.part004"
    [IO.File]::WriteAllText($extra, 'extra')
    Check (Fails { Invoke-Join -Replace }) 'extra part refuses publication'
    [IO.File]::Delete($extra)

    Invoke-Join -Replace
    Check ((Get-FileHash -LiteralPath $output).Hash -eq $gold) 'force publishes full verified replacement'
    [IO.File]::Delete($output)
    # Interpose only the progress display; create an independent destination at the actual
    # last validated-part callback, after the script's initial destination check.
    & {
        function Write-Host([string]$Message) {
            if ($Message -ceq "  OK $name.part003") { [IO.File]::WriteAllText($output, 'independent publication') }
        }
        Check (Fails { Invoke-Join }) 'late concurrent destination refuses no-force publication'
    }
    Check ([IO.File]::ReadAllText($output) -eq 'independent publication') 'late concurrent destination is not removed or overwritten'
    [IO.File]::Delete($output)
    New-Item -ItemType Directory -Path $output | Out-Null
    $sentinel = Join-Path $output 'do not remove.txt'
    [IO.File]::WriteAllText($sentinel, 'previous directory')
    Check (Fails { Invoke-Join -Replace }) 'force cannot remove an incompatible destination to make room'
    Check ([IO.File]::ReadAllText($sentinel) -eq 'previous directory') 'publication failure leaves incompatible destination intact'
    Check (Fails { & $join -FirstPart $last -OutputDirectory $published }) 'first-part parameter refuses a later part'
    Check ([IO.File]::ReadAllText($legacyStage) -eq 'untouched other staging') 'all attempts preserve unrelated staging'
    Check (@(Get-ChildItem -LiteralPath $published -Force -Filter '.parux-*.joining').Count -eq 0) 'owned temporary files are cleaned'
} finally {
    if ([IO.Directory]::Exists($root)) { Remove-Item -LiteralPath $root -Recurse -Force }
}

Write-Host "Release asset join regression: $script:passed checks passed"
