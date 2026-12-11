# The Windows benchmark can report only a whole-adapter delta, not engine allocation.
# This helper is safe to dot-source: it does not run nvidia-smi on import.
function ConvertFrom-BenchmarkNvidiaAdapter {
  param([AllowEmptyCollection()][string[]]$Rows)
  # Never infer a CUDA ordinal or assume the first inventory row is the benchmark GPU.
  if ($Rows.Count -ne 1 -or $Rows[0] -cnotmatch '^\s*(GPU-[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})\s*,\s*([0-9]{1,9})\s*,\s*([0-9]{1,9})\s*$') {
    return $null
  }
  $id = $Matches[1].ToLowerInvariant()
  $total = [long]$Matches[2]
  $used = [long]$Matches[3]
  if ($total -le 0 -or $used -gt $total) { return $null }
  [pscustomobject]@{ Id = $id; TotalMiB = $total; UsedMiB = $used }
}

function Read-BenchmarkNvidiaAdapter {
  $tool = Get-Command nvidia-smi -CommandType Application -ErrorAction SilentlyContinue
  if ($null -eq $tool) { return $null }
  try {
    $rows = @(& $tool.Source '--query-gpu=uuid,memory.total,memory.used' '--format=csv,noheader,nounits' 2>$null)
    if ($LASTEXITCODE -ne 0) { return $null }
    ConvertFrom-BenchmarkNvidiaAdapter -Rows $rows
  } catch { return $null }
}

function Compare-BenchmarkNvidiaAdapter {
  param([AllowNull()]$Before, [AllowNull()]$After)
  $observed = $null -ne $Before -and $null -ne $After -and $Before.Id -ceq $After.Id -and $Before.TotalMiB -eq $After.TotalMiB
  if (-not $observed) {
    return [pscustomobject]@{ Status = 'not_measured'; BaselineMiB = $null; UsedMiB = $null; AdapterUsedDeltaMiB = $null }
  }
  # The device ID is transient matching evidence and must not enter the capture.
  [pscustomobject]@{ Status = 'observed_same_adapter'; BaselineMiB = $Before.UsedMiB; UsedMiB = $After.UsedMiB;
    AdapterUsedDeltaMiB = ($After.UsedMiB - $Before.UsedMiB) }
}
