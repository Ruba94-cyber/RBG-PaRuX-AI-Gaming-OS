#Requires -Version 7.0
# Runs the server xUnit suite in small batches with limited CPU, for PCs that freeze or power off under a full parallel run.
# Progress and a resource heartbeat are written to disk continuously, so after a hard power-off the log names the batch that
# was running. Only a clean checkout may reuse successful batch markers at the same full commit.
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
. (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
. (Join-Path $PSScriptRoot 'throttled-test-scope.ps1')
. (Join-Path $PSScriptRoot 'throttled-batch-proof.ps1')
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
Assert-PaRuXNativeWindowsAmd64
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$project = Join-Path $repo 'tests\PaRuX.Server.Tests\PaRuX.Server.Tests.csproj'
$source = Get-PaRuXThrottledSource -Repo $repo
$out = Join-Path $repo (Get-PaRuXThrottleOutputPath -Source $source)
New-Item -ItemType Directory -Force $out | Out-Null
$log = Join-Path $out 'progress.log'
function Write-Progressline([string]$text) { Add-Content -LiteralPath $log -Value ("{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $text) }
function Test-FreeMemory {
    $free = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
    if ($free -ge $MinFreeRamGiB) { return $true }
    Write-Progressline "STOP low memory ($([Math]::Round($free,1)) GiB free)"
    return $false
}

# Use only CPUs the current process is already allowed to run on. Keep
# thread/build limits inside that budget, even when -Cores is one.
$self = Get-Process -Id $PID
$logical = [Environment]::ProcessorCount
$cpu = Select-PaRuXThrottledCpuMask -AllowedMask ($self.ProcessorAffinity.ToInt64()) -Cores ([Math]::Min($Cores, $logical))
$self.ProcessorAffinity = [IntPtr]$cpu.Mask
$self.PriorityClass = 'BelowNormal'
$use = $cpu.Count
$threadsUsed = [Math]::Min($Threads, $use)
$buildNodes = [Math]::Min(2, $use)
$env:DOTNET_PROCESSOR_COUNT = "$use"
Write-Progressline "START head=$($source.Commit) cores=$use/$logical threads=$threadsUsed pause=${PauseSeconds}s dirty=$(-not $source.Clean)"
if (-not (Test-FreeMemory)) { exit 3 }

dotnet build $project --nologo -v q "-m:$buildNodes" /p:UseSharedCompilation=false | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Progressline 'BUILD FAILED'; exit 1 }
Assert-PaRuXThrottledSourceUnchanged -Repo $repo -Expected $source

# Use VSTest's machine-readable FQNs, not localized display names or
# a precomputed list of letters. A zero-match execution cannot earn a pass.
$target = @(dotnet msbuild $project -nologo -getProperty:TargetPath)
if ($LASTEXITCODE -ne 0 -or $target.Count -ne 1 -or -not [IO.Path]::IsPathFullyQualified($target[0]) -or
    -not (Test-Path -LiteralPath $target[0] -PathType Leaf)) { throw 'Could not identify the built test assembly.' }
$inventory = Join-Path $out ("discovery-" + [Guid]::NewGuid().ToString('N') + '.txt')
try {
    dotnet vstest $target[0] /ListFullyQualifiedTests "/ListTestsTargetPath:$inventory" *> (Join-Path $out 'discovery.log')
    if ($LASTEXITCODE -ne 0) { throw 'Fully qualified test discovery failed.' }
    $info = Get-Item -LiteralPath $inventory -ErrorAction Stop
    if ($info.Length -lt 1 -or $info.Length -gt 16MB) { throw 'Invalid test discovery inventory size.' }
    $names = [IO.File]::ReadAllLines($inventory)
    $batches = @(Get-PaRuXThrottledBatches -Names $names)
    $distinct = ($batches | Measure-Object Expected -Sum).Sum
    Write-Progressline "DISCOVERED distinctMethods=$distinct nonEmptyBatches=$($batches.Count)"
} finally {
    if ([IO.File]::Exists($inventory)) { [IO.File]::Delete($inventory) }
}
Assert-PaRuXThrottledSourceUnchanged -Repo $repo -Expected $source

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
        $done = Join-Path $out "$($batch.Name).passed.json"
        $report = Join-Path $out "$($batch.Name).trx"
        Assert-PaRuXThrottledSourceUnchanged -Repo $repo -Expected $source
        if ($source.Clean -and -not $Restart -and
            (Test-PaRuXThrottledCheckpoint -Marker $done -Report $report -Commit $source.Commit -Batch $batch)) {
            Write-Progressline "BATCH $($batch.Name) reuse verified TRX"
            continue
        }
        if (-not (Test-FreeMemory)) { exit 3 }
        foreach ($old in @($done, $report)) {
            if (Test-Path -LiteralPath $old -PathType Leaf) { Remove-Item -LiteralPath $old }
        }
        Set-Content -LiteralPath (Join-Path $out 'current-batch.txt') -Value $batch.Name
        Write-Progressline "BATCH $($batch.Name) begin"
        $result = Join-Path $out "$($batch.Name).log"
        dotnet test $project --no-build --nologo --filter $batch.Filter --blame-hang-timeout 8m --results-directory $out `
            --logger "trx;LogFileName=$($batch.Name).trx" -- "xUnit.MaxParallelThreads=$threadsUsed" *> $result
        $code = $LASTEXITCODE
        $summary = (Select-String -LiteralPath $result -Pattern 'Superato!|Non superato!|Passed!|Failed!' | Select-Object -Last 1).Line
        Write-Progressline "BATCH $($batch.Name) exit=$code $summary"
        Assert-PaRuXThrottledSourceUnchanged -Repo $repo -Expected $source
        $proof = if ($code -eq 0) { Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods }
        if ($null -eq $proof) {
            $failed += $batch.Name
            Write-Progressline "BATCH $($batch.Name) no passing TRX evidence"
        } else {
            Write-Progressline "BATCH $($batch.Name) verified passed=$($proof.Passed) skipped=$($proof.Skipped) total=$($proof.Total)"
            if ($source.Clean) {
                Write-PaRuXThrottledCheckpoint -Marker $done -Commit $source.Commit -Batch $batch -Proof $proof
            }
        }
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
