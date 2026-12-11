#requires -Version 5.1
<#
Engine-level A/B: starts one llama-server build with one flag set on a read-only GGUF, measures
model-load time (N cold starts, health=ok), then runs bench.py (short/1k/4k, 1 warm-up excluded)
and records a same-adapter NVIDIA memory delta (whole adapter, not engine allocation) and engine working set.
Stops only the engine process it started; refuses an occupied benchmark port. Usage:
  Run-Engine.ps1 -Label x -Server <llama-server.exe> -Model <gguf> -ArgLine "<flags>" -OutDir <dir>
#>
param(
  [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$')][string]$Label,
  [Parameter(Mandatory)][string]$Server,
  [Parameter(Mandatory)][string]$Model,
  [Parameter(Mandatory)][string]$ArgLine,
  [Parameter(Mandatory)][string]$OutDir,
  [ValidateRange(1024,65535)][int]$Port = 18002, [int]$Runs = 5, [int]$LoadReps = 3
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
  throw 'The inference engine benchmark requires Windows listener ownership observation.'
}

function Get-EngineListenerState {
  param([int]$Port, [AllowNull()][Diagnostics.Process]$Process)
  # Query the full listening set so an unused port is not a filtered object-not-found error.
  # A provider failure must not be mistaken for absence.
  $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object { [int]$_.LocalPort -eq $Port })
  if ($listeners.Count -eq 0) { return 'Free' }
  if ($null -eq $Process -or $Process.HasExited -or $listeners.Count -ne 1) { return 'Foreign' }
  $listener = $listeners[0]
  if ($listener.LocalAddress -ceq '127.0.0.1' -and [int]$listener.OwningProcess -eq $Process.Id) {
    return 'Owned'
  }
  return 'Foreign'
}

function Assert-OwnedBenchmarkListener([Diagnostics.Process]$Process) {
  if ((Get-EngineListenerState -Port $Port -Process $Process) -cne 'Owned') {
    throw 'Lost the exact benchmark listener; no result is accepted for this run.'
  }
}

function Stop-OwnedBenchmarkEngine([AllowNull()][Diagnostics.Process]$Process) {
  if ($null -eq $Process) { return }
  try {
    if (-not $Process.HasExited) {
      $Process.Kill()
      if (-not $Process.WaitForExit(10000)) {
        throw 'The owned benchmark process did not exit.'
      }
    }
  } finally { $Process.Dispose() }
}

function Start-Engine {
  $psi = [Diagnostics.ProcessStartInfo]::new($Server)
  $psi.Arguments = "--model `"$Model`" --host 127.0.0.1 --port $Port $ArgLine"
  $psi.UseShellExecute = $false; $psi.RedirectStandardError = $true; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
  if ((Get-EngineListenerState -Port $Port -Process $null) -cne 'Free') {
    throw 'The benchmark port is already in use. Choose a free port; PaRuX will not stop another runtime.'
  }
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $p = [Diagnostics.Process]::Start($psi)
  try {
    # Retain the started process association for measurements and cleanup; do not look up a PID later.
    $null = $p.Handle
    $null = $p.StandardError.ReadToEndAsync()
    $null = $p.StandardOutput.ReadToEndAsync()
    while ($sw.Elapsed.TotalSeconds -lt 120 -and -not $p.HasExited) {
      $state = Get-EngineListenerState -Port $Port -Process $p
      if ($state -ceq 'Foreign') { throw 'Another process took the benchmark port.' }
      if ($state -ceq 'Owned') {
        $healthy = $false
        try {
          $reply = Invoke-RestMethod "http://127.0.0.1:$Port/health" -TimeoutSec 2 -MaximumRedirection 0
          $healthy = $reply.status -ceq 'ok'
        } catch {}
        if ($healthy) {
          Assert-OwnedBenchmarkListener $p
          return [pscustomobject]@{ P = $p; Ready = $sw.ElapsedMilliseconds }
        }
      }
      Start-Sleep -Milliseconds 50
    }
    throw 'The owned engine did not become ready.'
  } catch {
    Stop-OwnedBenchmarkEngine $p
    throw
  }
}
. (Join-Path $here 'Read-NvidiaAdapterObservation.ps1')

function New-BenchmarkCapture([string]$OutputRoot, [string]$Label) {
  $root = [IO.Path]::GetFullPath($OutputRoot)
  [void][IO.Directory]::CreateDirectory($root)
  $complete = Join-Path $root $Label
  if (Test-Path -LiteralPath $complete) {
    throw 'A completed capture with this label already exists. Choose a new label or output root.'
  }
  $staged = Join-Path $root ('.incomplete-' + [Guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Path $staged -ErrorAction Stop | Out-Null
  [pscustomobject]@{ Staged = $staged; Complete = $complete }
}
function Complete-BenchmarkCapture($Capture) {
  # A same-directory no-overwrite move leaves any competing completed capture intact.
  [IO.Directory]::Move($Capture.Staged, $Capture.Complete)
}
$capture = New-BenchmarkCapture -OutputRoot $OutDir -Label $Label
$OutDir = $capture.Staged
$base = Read-BenchmarkNvidiaAdapter
$loads = @()
$e = $null
try {
  for ($i = 0; $i -lt $LoadReps; $i++) {
    $e = Start-Engine
    $loads += $e.Ready
    try { Stop-OwnedBenchmarkEngine $e.P } finally { $e = $null }
    Start-Sleep 3
  }
  $e = Start-Engine
  if ($e.Ready) {
    Assert-OwnedBenchmarkListener $e.P
    python -I "$here\bench.py" --label $Label --url "http://127.0.0.1:$Port/v1/chat/completions" --runs $Runs --out "$OutDir\ai-$Label.json" 2>&1 | Out-File "$OutDir\ai-$Label.log" -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "Generation benchmark failed." }
    Assert-OwnedBenchmarkListener $e.P
    # 3 concurrent generation-heavy requests vs 1 (server-counted tokens): shows whether the engine batches slots
    python -I "$here\parallel.py" --label "$Label-par3" --n 3 --length gen --max-tokens 256 --url "http://127.0.0.1:$Port/v1/chat/completions" --out "$OutDir\par3-$Label.json" 2>&1 | Out-File "$OutDir\par3-$Label.log" -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "Parallel benchmark failed." }
    Assert-OwnedBenchmarkListener $e.P
    python -I "$here\parallel.py" --label "$Label-par1" --n 1 --length gen --max-tokens 256 --url "http://127.0.0.1:$Port/v1/chat/completions" --out "$OutDir\par1-$Label.json" 2>&1 | Out-File "$OutDir\par1-$Label.log" -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "Single-slot benchmark failed." }
    Assert-OwnedBenchmarkListener $e.P
    $memory = Compare-BenchmarkNvidiaAdapter -Before $base -After (Read-BenchmarkNvidiaAdapter)
    $e.P.Refresh()
    $ws = [math]::Round($e.P.WorkingSet64 / 1MB)
    [ordered]@{ Label = $Label; Server = $Server; Args = $ArgLine; LoadMs = $loads; BaselineMiB = $memory.BaselineMiB; UsedMiB = $memory.UsedMiB; AdapterUsedDeltaMiB = $memory.AdapterUsedDeltaMiB; AdapterMemoryStatus = $memory.Status; EngineWsMB = $ws } |
      ConvertTo-Json | Set-Content "$OutDir\ai-$Label.meta.json"
    "$Label load(ms)=$($loads -join ',') adapterMemory=$($memory.Status) adapterDeltaMiB=$($memory.AdapterUsedDeltaMiB)"
  } else { throw "The owned engine did not become ready." }
} finally {
  if ($e -and $e.P) { Stop-OwnedBenchmarkEngine $e.P }
  Start-Sleep 2
}

Complete-BenchmarkCapture $capture
"Completed capture: $($capture.Complete)"
