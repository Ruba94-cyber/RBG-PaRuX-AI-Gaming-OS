# Captured CLI-shaped fixtures only. Do not start a GPU tool, engine, or server.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Read-NvidiaAdapterObservation.ps1')
function Assert-True([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
}
$a = 'GPU-11111111-2222-3333-4444-555555555555'
$b = 'GPU-aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
$before = ConvertFrom-BenchmarkNvidiaAdapter @("$a, 16384, 1000")
$after = ConvertFrom-BenchmarkNvidiaAdapter @("$a, 16384, 2400")
$positive = Compare-BenchmarkNvidiaAdapter $before $after
Assert-True ($positive.Status -ceq 'observed_same_adapter' -and $positive.AdapterUsedDeltaMiB -eq 1400) 'Exact adapter delta was lost.'
$reversed = Compare-BenchmarkNvidiaAdapter $after $before
Assert-True ($reversed.AdapterUsedDeltaMiB -eq -1400) 'A valid falling observation was clamped.'
$unchanged = Compare-BenchmarkNvidiaAdapter $before $before
Assert-True ($unchanged.AdapterUsedDeltaMiB -eq 0) 'Exact zero was lost.'
$replacement = Compare-BenchmarkNvidiaAdapter $before (ConvertFrom-BenchmarkNvidiaAdapter @("$b, 16384, 2400"))
$changedTotal = Compare-BenchmarkNvidiaAdapter $before (ConvertFrom-BenchmarkNvidiaAdapter @("$a, 24576, 2400"))
$many = ConvertFrom-BenchmarkNvidiaAdapter @("$a, 16384, 1000", "$b, 16384, 1000")
$badQuantity = ConvertFrom-BenchmarkNvidiaAdapter @("$a, 16384, 16385")
$unavailable = ConvertFrom-BenchmarkNvidiaAdapter @("$a, 16384, [N/A]")
$empty = ConvertFrom-BenchmarkNvidiaAdapter @()
foreach ($sample in @($replacement, $changedTotal, (Compare-BenchmarkNvidiaAdapter $before $many),
    (Compare-BenchmarkNvidiaAdapter $before $badQuantity), (Compare-BenchmarkNvidiaAdapter $before $unavailable),
    (Compare-BenchmarkNvidiaAdapter $empty $after))) {
  Assert-True ($sample.Status -ceq 'not_measured' -and $null -eq $sample.AdapterUsedDeltaMiB -and
    $null -eq $sample.BaselineMiB -and $null -eq $sample.UsedMiB) 'Unknown memory was turned into a number.'
}
Assert-True (($positive | ConvertTo-Json -Compress) -cnotmatch 'GPU-|EngineVram') 'Capture exposed an adapter identifier or engine attribution.'
$script = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Run-Engine.ps1') -Raw
Assert-True ($script -cmatch 'AdapterUsedDeltaMiB = \$memory.AdapterUsedDeltaMiB' -and
  $script -cnotmatch 'EngineVramMiB|Select-Object -First 1') 'Engine report still publishes an inferred allocation.'
Write-Host 'Eleven synthetic benchmark memory checks passed. Native telemetry NOT RUN.'
