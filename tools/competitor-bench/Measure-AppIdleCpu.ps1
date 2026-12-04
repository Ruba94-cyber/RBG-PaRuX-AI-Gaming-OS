#requires -Version 7.0
<#
  Windows-only idle CPU benchmark of the exact PaRuX Desktop process launched for each run.
  Core and any other runtime are NOT MEASURED: process names and launch timing cannot establish ownership.
  Use an unpackaged development build from a disposable Windows test account or VM. Portable/Corporate
  packages can override PARUX_DATA_ROOT and are refused. This script keeps each run's new data directory.
  A root-scoped graceful exit is requested; if the exact launched process does not confirm clean exit,
  the result is not measured and no more runs are launched. The harness never force-stops any process.
  Usage: Measure-AppIdleCpu.ps1 -AppDir <folder with PaRuX.exe> -DataRoot <benchmark parent>
    [-ServerExe <optional Core runtime override; not measured>] [-OutJson <summary file>]
#>
param(
  [Parameter(Mandatory)][string]$AppDir,
  [Parameter(Mandatory)][string]$DataRoot,
  [string]$Label = 'run',
  [ValidateRange(1, 100)][int]$Repeats = 3,
  [ValidateRange(1, 86400)][int]$WindowSeconds = 120,
  [ValidateRange(0, 3600)][int]$SettleSeconds = 45,
  [string]$ServerExe,
  [string]$OutJson
)

function Assert-PlainDirectoryChain([string]$Path) {
  $current = [IO.Path]::GetFullPath($Path)
  while ($null -ne $current) {
    $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
    if ($null -ne $item -and (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
      throw 'A benchmark directory or ancestor is not a plain directory.'
    }
    $current = [IO.Path]::GetDirectoryName($current)
  }
}

function Assert-UnpackagedBenchmarkFolder([string]$Path) {
  Assert-PlainDirectoryChain $Path
  $full = [IO.Path]::GetFullPath($Path)
  # Also check a layered layout whose visible launcher is at the package root.
  $probe = Join-Path $full 'app'
  Assert-PlainDirectoryChain $probe
  for ($level = 0; $level -le 4 -and $null -ne $probe; $level++) {
    foreach ($marker in 'parux.portable', 'parux.corporate') {
      if (Test-Path -LiteralPath (Join-Path $probe $marker)) {
        throw 'Portable/Corporate package markers can override the isolated benchmark data root; this layout is not supported.'
      }
    }
    $probe = [IO.Path]::GetDirectoryName($probe)
  }
}

function New-OwnedRunDirectory([string]$Root, [int]$Run, [guid]$Token = [guid]::NewGuid()) {
  Assert-PlainDirectoryChain $Root
  $rootFull = [IO.Path]::GetFullPath($Root)
  [void][IO.Directory]::CreateDirectory($rootFull)
  $path = Join-Path $rootFull ('run{0}-{1}' -f $Run, $Token.ToString('N'))
  # This is intentionally not -Force and not a check-then-delete. A collision refuses; it never
  # adopts, overwrites, or clears an existing directory (including an existing symlink).
  $created = New-Item -ItemType Directory -Path $path -ErrorAction Stop
  Assert-PlainDirectoryChain $created.FullName
  return $created.FullName
}

function New-OwnedAppStartInfo([string]$Exe, [string]$WorkingDirectory, [string]$RunRoot, [string]$Server, [switch]$Exit) {
  $info = [Diagnostics.ProcessStartInfo]::new($Exe)
  $info.WorkingDirectory = $WorkingDirectory
  $info.UseShellExecute = $false
  $info.Environment['PARUX_DATA_ROOT'] = $RunRoot
  # Do not silently use developer-specific executable or Corporate launch overrides.
  foreach ($setting in 'PARUX_SERVER_PATH', 'PARUX_CORE_PATH', 'PARUX_CORPORATE') {
    [void]$info.Environment.Remove($setting)
  }
  if ($Server) { $info.Environment['PARUX_SERVER_PATH'] = $Server }
  if ($Exit) { $info.ArgumentList.Add('--exit') }
  return $info
}

function Get-OwnedCpuSeconds([Diagnostics.Process]$App) {
  try {
    $App.Refresh()
    if ($App.HasExited) { return $null }
    return $App.TotalProcessorTime.TotalSeconds
  } catch { return $null }
}

function Confirm-OwnedAppExit([Diagnostics.Process]$App, [scriptblock]$SendExitRequest, [int]$TimeoutMs = 15000) {
  # The action must target the private run root. The evidence always comes from these
  # exact Process objects; no process name or fresh PID lookup is used for control.
  $request = $null
  try {
    $App.Refresh()
    if ($App.HasExited) { return 'process_already_exited' }
    $request = & $SendExitRequest
    if ($null -eq $request) { return 'request_unavailable' }
    if (-not $request.WaitForExit($TimeoutMs)) { return 'request_timed_out' }
    if ($request.ExitCode -ne 0) { return 'request_not_acknowledged' }
    if (-not $App.WaitForExit($TimeoutMs)) { return 'owned_process_did_not_exit' }
    if ($App.ExitCode -ne 0) { return 'owned_process_failed' }
    return 'confirmed'
  } catch {
    return 'exit_unavailable'
  } finally {
    if ($null -ne $request) { $request.Dispose() }
  }
}

function Get-Busy {
  $i = 0L; $k = 0L; $u = 0L
  if (-not [PaRuX.Benchmark.IdleCpuNative]::GetSystemTimes([ref]$i, [ref]$k, [ref]$u)) { return $null }
  [pscustomobject]@{ Idle = $i; Total = $k + $u }
}

function Get-MachineBusyPercent($Before, $After) {
  if ($null -eq $Before -or $null -eq $After) { return $null }
  $total = $After.Total - $Before.Total
  $idle = $After.Idle - $Before.Idle
  if ($total -le 0 -or $idle -lt 0 -or $idle -gt $total) { return $null }
  return [math]::Round(100.0 * (1 - $idle / [double]$total), 1)
}

function Get-NoisyCount {
  # Unrelated process names are only counted as machine noise, not used to measure or control processes.
  @(Get-Process -Name 'testhost', 'dotnet', 'msbuild', 'vbcscompiler' -ErrorAction SilentlyContinue).Count
}

function Get-IdleCpuSummary($Runs, [string]$Label, [int]$WindowSeconds, [int]$Repeats) {
  $pcts = @($runs | Where-Object Status -eq 'measured' | ForEach-Object PercentOfOneCore | Sort-Object)
  $median = $min = $max = $null
  if ($pcts.Count -gt 0) {
    $min = $pcts[0]; $max = $pcts[-1]
    $middle = [int][math]::Floor($pcts.Count / 2)
    $median = if ($pcts.Count % 2 -eq 1) { $pcts[$middle] } else { [math]::Round(($pcts[$middle-1] + $pcts[$middle]) / 2, 2) }
  }
  $status = if ($pcts.Count -eq 0) { 'not_measured' } elseif ($pcts.Count -ne $Repeats) { 'partial' } else { 'measured' }
  [pscustomobject]@{
    Label = $Label; Scope = 'owned_desktop_only'; Status = $status; CoreStatus = 'not_measured_unmanaged'
    WindowSeconds = $WindowSeconds; Repeats = $Repeats; MeasuredRepeats = $pcts.Count
    MedianPercent = $median; MinPercent = $min; MaxPercent = $max; Runs = $runs
  }
}

if ($MyInvocation.InvocationName -eq '.') { return }
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This benchmark requires Windows. Desktop and Core were not measured.' }
function Assert-LocalBenchmarkPath([string]$Path) {
  $volume = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path))
  if ($volume.DriveType -notin 'Fixed', 'Removable', 'Ram') { throw 'Benchmark paths require local storage.' }
}
$appFolder = [IO.Path]::GetFullPath($AppDir)
Assert-LocalBenchmarkPath $appFolder
Assert-UnpackagedBenchmarkFolder $appFolder
$exe = Join-Path $appFolder 'PaRuX.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'PaRuX.exe not found in AppDir.' }
if ((Get-Item -LiteralPath $exe -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
  throw 'PaRuX.exe must not be a linked executable.'
}
$root = [IO.Path]::GetFullPath($DataRoot)
Assert-LocalBenchmarkPath $root
$server = if ($ServerExe) { [IO.Path]::GetFullPath($ServerExe) } else { '' }

if (-not ('PaRuX.Benchmark.IdleCpuNative' -as [type])) {
  Add-Type -Namespace PaRuX.Benchmark -Name IdleCpuNative -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
'@
}
Write-Warning 'Only the launched Desktop process is in scope. Core is not measured or controlled by this harness.'

$runs = @()
for ($r = 1; $r -le $Repeats; $r++) {
  $rootRun = New-OwnedRunDirectory -Root $root -Run $r
  $sample = [ordered]@{
    Run = $r; RunDirectory = [IO.Path]::GetFileName($rootRun); Status = 'not_measured'; Reason = $null
    CpuSeconds = $null; PercentOfOneCore = $null; PerProcessSeconds = $null; Processes = $null
    MeasuredWindowSeconds = $null; MachineBusyPercent = $null; NoisyProcsStart = $null; NoisyProcsEnd = $null
    OwnedAppProcessId = $null; ExitStatus = 'not_started'; CoreStatus = 'not_measured_unmanaged'
  }
  $app = $null
  $delta = $null
  try {
    $app = [Diagnostics.Process]::Start((New-OwnedAppStartInfo $exe $appFolder $rootRun $server))
    if ($null -eq $app) { throw 'Desktop process did not start.' }
    $sample.OwnedAppProcessId = $app.Id
    Start-Sleep -Seconds $SettleSeconds
    $sample.NoisyProcsStart = Get-NoisyCount
    $b0 = Get-Busy
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $c0 = Get-OwnedCpuSeconds $app
    if ($null -eq $c0) { throw 'Owned Desktop exited or CPU sampling was unavailable before the measurement window.' }
    Start-Sleep -Seconds $WindowSeconds
    $c1 = Get-OwnedCpuSeconds $app
    $clock.Stop()
    $b1 = Get-Busy
    $sample.NoisyProcsEnd = Get-NoisyCount
    if ($null -eq $c1 -or $c1 -lt $c0 -or $clock.Elapsed.TotalSeconds -le 0) {
      throw 'Owned Desktop did not supply both valid CPU samples.'
    }
    $sample.MeasuredWindowSeconds = [math]::Round($clock.Elapsed.TotalSeconds, 3)
    $sample.MachineBusyPercent = Get-MachineBusyPercent $b0 $b1
    $delta = $c1 - $c0
    $percent = [math]::Round($delta / $clock.Elapsed.TotalSeconds * 100, 2)
  } catch {
    # Never record an exception body, executable arguments, or inherited environment.
    $sample.Reason = 'owned_app_sampling_unavailable'
  } finally {
    if ($null -ne $app) {
      try {
        $sample.ExitStatus = Confirm-OwnedAppExit $app {
          # The exit helper must not resolve another data root if the layout changed.
          Assert-UnpackagedBenchmarkFolder $appFolder
          Assert-PlainDirectoryChain $rootRun
          [Diagnostics.Process]::Start((New-OwnedAppStartInfo $exe $appFolder $rootRun $server -Exit))
        }
      } finally { $app.Dispose() }
    }
  }

  if ($sample.ExitStatus -ne 'confirmed') {
    $sample.Reason = 'owned_app_exit_unconfirmed'
    $runs += [pscustomobject]$sample
    Write-Warning ('Owned Desktop exit not confirmed ({0}); no further runs will start. No process was force-stopped.' -f $sample.ExitStatus)
    break
  }
  if ($null -ne $delta) {
    $sample.Status = 'measured'
    $sample.CpuSeconds = [math]::Round($delta, 3)
    $sample.PercentOfOneCore = $percent
    $sample.Processes = 'PaRuX'
    $sample.PerProcessSeconds = [ordered]@{ PaRuX = $sample.CpuSeconds }
    '{0} run {1}: Desktop {2:N2}% of one core ({3:N3} s CPU over {4} s); Core NOT MEASURED' -f $Label, $r, $percent, $delta, $sample.MeasuredWindowSeconds
  }
  $runs += [pscustomobject]$sample
}

$summary = Get-IdleCpuSummary -Runs $runs -Label $Label -WindowSeconds $WindowSeconds -Repeats $Repeats

if ($summary.MeasuredRepeats -eq 0) { '{0}: Desktop NOT MEASURED; Core NOT MEASURED' -f $Label }
else { '{0}: Desktop median {1}% of one core ({2}/{3} runs); Core NOT MEASURED' -f $Label, $median, $summary.MeasuredRepeats, $Repeats }
if ($OutJson) {
  $out = [IO.Path]::GetFullPath($OutJson)
  Assert-LocalBenchmarkPath $out
  Assert-PlainDirectoryChain ([IO.Path]::GetDirectoryName($out))
  $existingOutput = Get-Item -LiteralPath $out -Force -ErrorAction SilentlyContinue
  if ($null -ne $existingOutput -and ($existingOutput.PSIsContainer -or ($existingOutput.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
    throw 'The benchmark summary must not be written to a linked file or directory.'
  }
  [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($out))
  $summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $out -Encoding utf8
}
