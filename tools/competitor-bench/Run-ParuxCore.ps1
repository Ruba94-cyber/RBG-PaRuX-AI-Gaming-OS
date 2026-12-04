#requires -Version 5.1
<#
Read-only preflight for the Windows PaRuX Core competitor benchmark.
The live benchmark is disabled: an exact Core process handle alone does not
identify, contain, or confirm termination of all runtimes it can start.
No processes are started or stopped, no credentials are read, and no result
files are created. A checked layout is not permission to launch. The legacy
measurement arguments are retained so old invocations fail with an explicit
BLOCKED receipt (exit 2), not new or overwritten evidence.
#>
param(
  [Parameter(Mandatory)][string]$CoreDir,
  [Parameter(Mandatory)][string]$DataRoot,
  [Parameter(Mandatory)][string]$OutDir,
  [Parameter(Mandatory)][string]$Corpus,
  [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$')][string]$Label = 'parux-core',
  [string]$ModelFile = 'Qwen3-4B-Q4_K_M.gguf',
  [int]$StartReps = 3, [int]$Runs = 5, [int]$SettleSeconds = 60, [int]$WindowSeconds = 30,
  [switch]$DisposableRun
)
$ErrorActionPreference = 'Stop'

function Get-OrdinaryBenchmarkDirectory([string]$Path) {
  $full = [IO.Path]::GetFullPath($Path)
  if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
    if ($full -notmatch '^[A-Za-z]:\\' -or
        [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full)).DriveType -ne [IO.DriveType]::Fixed) {
      throw [InvalidOperationException]::new('Use an ordinary directory on a fixed local drive.')
    }
  }
  $root = [IO.Path]::GetPathRoot($full)
  $separators = [char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
  $parts = $full.Substring($root.Length).Split($separators, [StringSplitOptions]::RemoveEmptyEntries)
  if ($parts.Count -eq 0) {
    throw [InvalidOperationException]::new('Use an existing directory below the volume root.')
  }
  # Inspect top-down; do not resolve a child through a parent already known to be linked.
  # This read-only check is not an OS-backed race-free launch or isolation guarantee.
  $current = $root
  $actual = Get-Item -LiteralPath $current -Force -ErrorAction Stop
  foreach ($part in $parts) {
    if ($actual -isnot [IO.DirectoryInfo] -or ($actual.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
      throw [InvalidOperationException]::new('A benchmark directory or ancestor is a link or other reparse point.')
    }
    $current = [IO.Path]::Combine($current, $part)
    $actual = Get-Item -LiteralPath $current -Force -ErrorAction Stop
  }
  if ($actual -isnot [IO.DirectoryInfo] -or ($actual.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw [InvalidOperationException]::new('A benchmark directory is not an ordinary, unlinked directory.')
  }
  return $actual
}

function Assert-OrdinaryBenchmarkFile([string]$Path) {
  $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
  if ($item -isnot [IO.FileInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw [InvalidOperationException]::new('A required benchmark file is not an ordinary file.')
  }
}

function Test-BenchmarkPathOverlaps([string]$Left, [string]$Right) {
  $separators = [char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
  $leftRoot = $Left.TrimEnd($separators) + [IO.Path]::DirectorySeparatorChar
  $rightRoot = $Right.TrimEnd($separators) + [IO.Path]::DirectorySeparatorChar
  return $leftRoot.StartsWith($rightRoot, [StringComparison]::OrdinalIgnoreCase) -or
    $rightRoot.StartsWith($leftRoot, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-CoreBenchmarkLayout([string]$Core, [string]$Data, [string]$Output, [string]$InputCorpus, [bool]$Disposable) {
  if (-not $Disposable) {
    throw [InvalidOperationException]::new('Explicitly identify a disposable benchmark layout with -DisposableRun.')
  }
  $dirs = @($Core, $Data, $Output, $InputCorpus |
    ForEach-Object { Get-OrdinaryBenchmarkDirectory $_ })
  for ($i = 0; $i -lt $dirs.Count; $i++) {
    for ($j = $i + 1; $j -lt $dirs.Count; $j++) {
      if (Test-BenchmarkPathOverlaps $dirs[$i].FullName $dirs[$j].FullName) {
        throw [InvalidOperationException]::new('Core, disposable data, output and synthetic corpus must be distinct and non-nested.')
      }
    }
  }
  $profile = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
  if (-not [string]::IsNullOrWhiteSpace($profile) -and
      (Test-BenchmarkPathOverlaps $dirs[1].FullName (Join-Path $profile 'PaRuX'))) {
    throw [InvalidOperationException]::new('The normal PaRuX profile is not disposable benchmark state.')
  }
  # PaRuX can prioritize package markers over the data-root environment override.
  # A preflight may not certify such an install against a disposable override.
  $ancestor = $dirs[0]
  for ($level = 0; $level -le 3 -and $null -ne $ancestor; $level++) {
    if ((Test-Path -LiteralPath (Join-Path $ancestor.FullName 'parux.portable') -ErrorAction Stop) -or
        (Test-Path -LiteralPath (Join-Path $ancestor.FullName 'parux.corporate') -ErrorAction Stop)) {
      throw [InvalidOperationException]::new('A package marker can override the disposable data root.')
    }
    $ancestor = $ancestor.Parent
  }
  if (Test-Path -LiteralPath (Join-Path $dirs[1].FullName 'server') -ErrorAction Stop) {
    throw [InvalidOperationException]::new('Use fresh disposable state with no prior Core server directory.')
  }
  if (Get-ChildItem -LiteralPath $dirs[2].FullName -Force -ErrorAction Stop | Select-Object -First 1) {
    throw [InvalidOperationException]::new('Use an empty evidence directory; prior results will not be changed.')
  }
  Assert-OrdinaryBenchmarkFile (Join-Path $dirs[0].FullName 'PaRuX.Server.exe')
  Assert-OrdinaryBenchmarkFile (Join-Path $dirs[3].FullName 'questions.json')
}

$preflight = 'NOT RUN'
$blocker = 'Windows is required; the live Core benchmark is disabled pending owned runtime containment.'
if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
  try {
    Assert-CoreBenchmarkLayout $CoreDir $DataRoot $OutDir $Corpus $DisposableRun.IsPresent
    $preflight = 'CHECKED (READ ONLY)'
    $blocker = 'Layout checked only. Core/child process containment and child-only credential transport are not verified.'
  } catch {
    $preflight = 'BLOCKED'
    $blocker = 'A fresh, explicitly disposable, unlinked local layout is required. No files or processes were changed.'
  }
}
[ordered]@{
  Status = 'BLOCKED'
  LayoutPreflight = $preflight
  Reason = $blocker
  Core = 'NOT RUN'
  Generation = 'NOT RUN'
  Rag = 'NOT RUN'
  RuntimeCleanup = 'NOT VERIFIED'
} | ConvertTo-Json -Compress
exit 2
