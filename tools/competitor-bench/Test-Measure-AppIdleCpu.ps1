#requires -Version 7.0
# Runs with disposable folders and inert owned PowerShell processes. Does not launch PaRuX or a Core.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$runner = Join-Path $PSScriptRoot 'Measure-AppIdleCpu.ps1'

# Inspect the candidate before importing. The old script fails here; it is never executed.
$tokens = $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($runner, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'Benchmark script did not parse.' }
$destructive = @($ast.FindAll({
  param($node)
  $node -is [System.Management.Automation.Language.CommandAst] -and
    $node.GetCommandName() -in 'Remove-Item', 'Stop-Process', 'taskkill', 'kill'
}, $true))
if ($destructive.Count -ne 0) { throw 'Benchmark contains directory deletion or process termination commands.' }

function Assert-True([bool]$Condition, [string]$Message) {
  if (-not $Condition) { throw $Message }
}

function Assert-Refused([scriptblock]$Action, [string]$Message) {
  try { $null = & $Action } catch { return }
  throw $Message
}

function Start-InertWaiter {
  $pwsh = (Get-Process -Id $PID).Path
  $info = [Diagnostics.ProcessStartInfo]::new($pwsh)
  $info.UseShellExecute = $false
  $info.RedirectStandardInput = $true
  $info.ArgumentList.Add('-NoProfile')
  $info.ArgumentList.Add('-NonInteractive')
  $info.ArgumentList.Add('-Command')
  $info.ArgumentList.Add('[void][Console]::ReadLine(); exit 0')
  [Diagnostics.Process]::Start($info)
}

$box = [IO.Directory]::CreateTempSubdirectory('parux-idle-scope-test-').FullName
$app = $bystander = $previouslyExited = $null
try {
  $targets = Join-Path $box 'targets'
  [void][IO.Directory]::CreateDirectory($targets)
  # Dot-source only helpers; this must not launch or create evidence.
  . $runner -AppDir $targets -DataRoot (Join-Path $box 'no-work')
  Assert-True (-not (Test-Path -LiteralPath (Join-Path $box 'no-work'))) 'Import performed benchmark writes.'

  $legacy = Join-Path $targets 'run1'
  [void][IO.Directory]::CreateDirectory($legacy)
  $sentinel = Join-Path $legacy 'prior-results.txt'
  Set-Content -LiteralPath $sentinel -Value 'old-results' -NoNewline
  $id = [guid]::NewGuid()
  $first = New-OwnedRunDirectory -Root $targets -Run 1 -Token $id
  $second = New-OwnedRunDirectory -Root $targets -Run 1
  Assert-True ($first -ne $second -and $first -ne $legacy) 'Two benchmark runs adopted the same directory.'
  $ownedSentinel = Join-Path $first 'kept.txt'
  Set-Content -LiteralPath $ownedSentinel -Value 'keep' -NoNewline
  Assert-Refused { New-OwnedRunDirectory -Root $targets -Run 1 -Token $id } 'A preexisting candidate was adopted.'
  Assert-True ((Get-Content -LiteralPath $ownedSentinel -Raw) -eq 'keep') 'A colliding candidate was changed.'
  Assert-True ((Get-Content -LiteralPath $sentinel -Raw) -eq 'old-results') 'A preexisting run directory was changed.'

  $package = Join-Path $targets 'app-folder'
  $payload = Join-Path $package 'app'
  [void][IO.Directory]::CreateDirectory($payload)
  Assert-UnpackagedBenchmarkFolder $package
  $marker = Join-Path $payload 'parux.corporate'
  [IO.File]::WriteAllText($marker, '')
  Assert-Refused { Assert-UnpackagedBenchmarkFolder $package } 'A layered portable override was accepted.'
  [IO.File]::Delete($marker)
  [IO.File]::WriteAllText((Join-Path $targets 'parux.portable'), '')
  Assert-Refused { Assert-UnpackagedBenchmarkFolder $package } 'An ancestor portable override was accepted.'

  $oldRoot = [Environment]::GetEnvironmentVariable('PARUX_DATA_ROOT')
  $startInfo = New-OwnedAppStartInfo '/inert/desktop.exe' $package $first '/inert/core.exe'
  $exitInfo = New-OwnedAppStartInfo '/inert/desktop.exe' $package $first '/inert/core.exe' -Exit
  Assert-True ($startInfo.Environment['PARUX_DATA_ROOT'] -ceq $first -and
    $exitInfo.Environment['PARUX_DATA_ROOT'] -ceq $first -and
    $exitInfo.ArgumentList.Count -eq 1 -and $exitInfo.ArgumentList[0] -ceq '--exit') 'The exit request does not preserve the exact scope.'
  Assert-True ([Environment]::GetEnvironmentVariable('PARUX_DATA_ROOT') -ceq $oldRoot) 'Helper modified the parent environment.'

  $savedCoreOverride = [Environment]::GetEnvironmentVariable('PARUX_CORE_PATH')
  try {
    [Environment]::SetEnvironmentVariable('PARUX_CORE_PATH', '/inert/ignored-override')
    $cleanInfo = New-OwnedAppStartInfo '/inert/desktop.exe' $package $first ''
    Assert-True (-not $cleanInfo.Environment.ContainsKey('PARUX_CORE_PATH')) 'A developer-specific Core override leaked into the run.'
  } finally { [Environment]::SetEnvironmentVariable('PARUX_CORE_PATH', $savedCoreOverride) }

  # Real inert same-name process instances. Neither is PaRuX and the helper never rediscovers them.
  $app = Start-InertWaiter
  $bystander = Start-InertWaiter
  Assert-True ($null -ne (Get-OwnedCpuSeconds $app)) 'Initial exact-process CPU reading unavailable.'
  $unconfirmed = Confirm-OwnedAppExit $app {
    $request = Start-InertWaiter
    $request.StandardInput.WriteLine('')
    $request.StandardInput.Flush()
    $request
  } -TimeoutMs 2000
  Assert-True ($unconfirmed -eq 'owned_process_did_not_exit') 'A helper success was mistaken for owned Desktop exit.'
  Assert-True (-not $app.HasExited -and -not $bystander.HasExited) 'Timeout forcibly stopped a process.'
  $confirmed = Confirm-OwnedAppExit $app {
    $app.StandardInput.WriteLine('')
    $app.StandardInput.Flush()
    $request = Start-InertWaiter
    $request.StandardInput.WriteLine('')
    $request.StandardInput.Flush()
    $request
  } -TimeoutMs 5000
  Assert-True ($confirmed -eq 'confirmed' -and $app.HasExited -and -not $bystander.HasExited) 'Exit evidence affected another same-name process.'
  $previouslyExited = $app
  $disposition = Confirm-OwnedAppExit $previouslyExited { throw 'Must not send to an already exited process.' }
  Assert-True ($disposition -eq 'process_already_exited' -and $null -eq (Get-OwnedCpuSeconds $previouslyExited)) 'An exited process was considered eligible.'

  $sample = @([pscustomobject]@{Status='not_measured'; PercentOfOneCore=0})
  $summary = Get-IdleCpuSummary -Runs $sample -Label 'inert' -WindowSeconds 1 -Repeats 1
  Assert-True ($summary.Status -eq 'not_measured' -and $summary.CoreStatus -eq 'not_measured_unmanaged' -and
    $null -eq $summary.MedianPercent) 'Unknown metrics were incorrectly turned into zero CPU.'
  $sample += [pscustomobject]@{Status='measured'; PercentOfOneCore=3}
  $summary = Get-IdleCpuSummary -Runs $sample -Label 'inert' -WindowSeconds 1 -Repeats 2
  Assert-True ($summary.Status -eq 'partial' -and $summary.MedianPercent -eq 3) 'Unverified sample polluted the summary.'

  if (-not $IsWindows) {
    $shouldNotExist = Join-Path $box 'unavailable'
    Assert-Refused { & $runner -AppDir $targets -DataRoot $shouldNotExist -OutJson (Join-Path $shouldNotExist 'report.json') } 'Non-Windows execution unexpectedly proceeded.'
    Assert-True (-not (Test-Path -LiteralPath $shouldNotExist)) 'The non-Windows runner wrote files.'
  }
  Write-Host 'PASS: directory ownership, data-root selection, exact-process exit evidence, and truthful metrics. Native Windows benchmark NOT RUN.'
} finally {
  foreach ($owned in @($app, $bystander)) {
    if ($null -ne $owned) {
      try {
        if (-not $owned.HasExited) {
          $owned.StandardInput.WriteLine('')
          $owned.StandardInput.Flush()
          [void]$owned.WaitForExit(5000)
        }
      } catch {} finally { $owned.Dispose() }
    }
  }
  [IO.Directory]::Delete($box, $true)
}
