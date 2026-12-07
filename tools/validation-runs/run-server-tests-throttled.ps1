# Runs the server xUnit suite in small batches with limited CPU, for PCs that freeze or power off under a full parallel run.
# Progress and a resource heartbeat are written to disk continuously, so after a hard power-off the log names the batch that
# was running, and a re-run skips the batches that already passed on the same commit.
#   pwsh -NoProfile -File tools/validation-runs/run-server-tests-throttled.ps1 [-Cores 4] [-Threads 2] [-PauseSeconds 20]
[CmdletBinding()]
param(
    [ValidateRange(1, 64)][int]$Cores = 4,
    [ValidateRange(1, 16)][int]$Threads = 2,
    [ValidateRange(0, 600)][int]$PauseSeconds = 20,
    [ValidateRange(0.5, 64)][double]$MinFreeRamGiB = 4,
    [switch]$Restart
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$project = Join-Path $repo 'tests\PaRuX.Server.Tests'
$head = (git -C $repo rev-parse --short HEAD).Trim()
$out = Join-Path $repo ".ai\artifacts\throttled-tests\$head"
New-Item -ItemType Directory -Force $out | Out-Null
$log = Join-Path $out 'progress.log'
function Write-Progressline([string]$text) { Add-Content -LiteralPath $log -Value ("{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $text) }

# Children inherit affinity and priority from this process.
$self = Get-Process -Id $PID
$logical = [Environment]::ProcessorCount
$use = [Math]::Min($Cores, $logical)
$self.ProcessorAffinity = [IntPtr](([long]1 -shl $use) - 1)
$self.PriorityClass = 'BelowNormal'
$env:DOTNET_PROCESSOR_COUNT = "$use"
Write-Progressline "START head=$head cores=$use/$logical threads=$Threads pause=${PauseSeconds}s dirty=$([bool](git -C $repo status --porcelain))"

dotnet build $project --nologo -v q -m:2 /p:UseSharedCompilation=false | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Progressline 'BUILD FAILED'; exit 1 }

$batches = @([char[]](65..90) | ForEach-Object { @{ Name = "$_"; Filter = "FullyQualifiedName~PaRuX.Server.Tests.$_" } })
$batches += @{ Name = 'other-namespaces'; Filter = 'FullyQualifiedName!~PaRuX.Server.Tests.' }

$heartbeat = Start-ThreadJob -ArgumentList $log, (Join-Path $out 'current-batch.txt') -ScriptBlock {
    param($log, $current)
    while ($true) {
        $os = Get-CimInstance Win32_OperatingSystem
        $cpu = (Get-CimInstance Win32_Processor | Measure-Object LoadPercentage -Average).Average
        $batch = if (Test-Path $current) { Get-Content $current -Raw } else { '-' }
        Add-Content -LiteralPath $log -Value ("{0:HH:mm:ss}   hb batch={1} freeRamGiB={2:N1} cpu={3}%" -f (Get-Date), $batch.Trim(), ($os.FreePhysicalMemory / 1MB), $cpu)
        Start-Sleep -Seconds 10
    }
}

$failed = @()
try {
    foreach ($batch in $batches) {
        $done = Join-Path $out "$($batch.Name).passed"
        if (-not $Restart -and (Test-Path $done)) { continue }
        $free = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
        if ($free -lt $MinFreeRamGiB) { Write-Progressline "STOP low memory ($([Math]::Round($free,1)) GiB free)"; exit 3 }
        Set-Content -LiteralPath (Join-Path $out 'current-batch.txt') -Value $batch.Name
        Write-Progressline "BATCH $($batch.Name) begin"
        $result = Join-Path $out "$($batch.Name).log"
        dotnet test $project --no-build --nologo --filter $batch.Filter --blame-hang-timeout 8m --results-directory $out `
            --logger "trx;LogFileName=$($batch.Name).trx" -- "xUnit.MaxParallelThreads=$Threads" *> $result
        $code = $LASTEXITCODE
        $summary = (Select-String -LiteralPath $result -Pattern 'Superato!|Non superato!|Passed!|Failed!' | Select-Object -Last 1).Line
        Write-Progressline "BATCH $($batch.Name) exit=$code $summary"
        if ($code -eq 0) { Set-Content -LiteralPath $done -Value $summary } else { $failed += $batch.Name }
        Start-Sleep -Seconds $PauseSeconds
    }
}
finally {
    Stop-Job $heartbeat -ErrorAction SilentlyContinue
    Remove-Job $heartbeat -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $out 'current-batch.txt') -ErrorAction SilentlyContinue
}
Write-Progressline "END failedBatches=$($failed -join ',')"
if ($failed.Count) { exit 1 }
