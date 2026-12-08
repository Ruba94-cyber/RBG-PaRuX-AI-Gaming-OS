#requires -Version 7.4
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = [IO.Directory]::CreateTempSubdirectory('parux-test-comfy-receipt-').FullName
try {
    $runner = Join-Path $PSScriptRoot 'check-comfy-input-receipt.ps1'
    $shell = (Get-Process -Id $PID).Path
    $state = Join-Path $root 'state.json'
    $checkpoint = Join-Path $root 'fixture-checkpoint.bin'
    $companion = Join-Path $root 'fixture-encoder.bin'
    [IO.File]::WriteAllBytes($checkpoint, [byte[]]@(1, 2, 3))
    [IO.File]::WriteAllBytes($companion, [byte[]]@(4, 5))
    $after = [DateTimeOffset]::UtcNow.AddMinutes(-3).ToString('o')
    $record = [ordered]@{
        completedUtc = [DateTimeOffset]::UtcNow.AddMinutes(-1).ToString('o')
        outcome = 'improved'
        inputReceipt = [ordered]@{
            graphSha256 = 'A' * 64
            files = @(
                @{ role = 'checkpoint'; length = 3; sha256 = (Get-FileHash -LiteralPath $checkpoint).Hash },
                @{ role = 'text_encoder'; length = 2; sha256 = (Get-FileHash -LiteralPath $companion).Hash }
            )
        }
    }

    function Write-State($records) {
        @{ schemaVersion = 1; records = $records } |
            ConvertTo-Json -Depth 9 | Set-Content -LiteralPath $state -Encoding utf8NoBOM
    }
    function Check([string]$status, [string]$reason, [int]$exitCode, [switch]$WithoutEncoder) {
        $args = @('-NoProfile', '-File', $runner, '-StateFile', $state, '-AfterUtc', $after, '-Checkpoint', $checkpoint)
        if (-not $WithoutEncoder) { $args += @('-TextEncoder', $companion) }
        $json = & $shell @args
        $code = $LASTEXITCODE
        $outcome = $json | ConvertFrom-Json
        if ($code -ne $exitCode -or $outcome.status -cne $status -or $outcome.reason -cne $reason -or $outcome.nativeLoaderProven -ne $false) {
            throw ('Unexpected outcome: ' + $outcome.status + ': ' + $outcome.reason + ', exit ' + $code)
        }
        if ($json -like "*$root*") { throw 'Output disclosed a local path.' }
    }

    Write-State @($record)
    Check 'PASS' 'current-files-match-observed-calibration-inputs' 0
    Check 'NOT RUN' 'input-roles-do-not-match' 2 -WithoutEncoder
    [IO.File]::WriteAllBytes($checkpoint, [byte[]]@(1, 2, 9))
    Check 'FAIL' 'input-hash-mismatch' 1
    [IO.File]::WriteAllBytes($checkpoint, [byte[]]@(1, 2))
    Check 'FAIL' 'input-length-mismatch' 1
    [IO.File]::WriteAllBytes($checkpoint, [byte[]]@(1, 2, 3))
    Write-State @($record, $record)
    Check 'NOT RUN' 'ambiguous-calibration-time' 2
    Write-State @($record, @{ completedUtc = [DateTimeOffset]::UtcNow.ToString('o'); outcome = 'no_improvement' })
    Check 'NOT RUN' 'latest-calibration-no-successful-input-receipt' 2
    $record.completedUtc = [DateTimeOffset]::UtcNow.AddMinutes(-4).ToString('o')
    Write-State @($record)
    Check 'NOT RUN' 'no-recent-calibration' 2
    Write-Output '7 synthetic receipt checks passed.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }
