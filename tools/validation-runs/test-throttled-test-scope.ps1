$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'throttled-test-scope.ps1')
function Assert-Equal($expected, $actual, [string]$label) {
    if ($expected -cne $actual) { throw "Fixture failed: $label" }
}
function Assert-Throws([scriptblock]$code, [string]$expected) {
    try { & $code } catch { if ($_.Exception.Message.Contains($expected)) { return }; throw }
    throw "Fixture did not fail: $expected"
}

$one = Select-PaRuXThrottledCpuMask -AllowedMask 172 -Cores 1
Assert-Equal 4 $one.Mask 'first allocated, not first system CPU'
Assert-Equal 1 $one.Count 'one CPU'
$three = Select-PaRuXThrottledCpuMask -AllowedMask 172 -Cores 3
Assert-Equal 44 $three.Mask 'noncontiguous selected CPUs'
Assert-Equal 3 $three.Count 'three CPUs'
$short = Select-PaRuXThrottledCpuMask -AllowedMask 8 -Cores 4
Assert-Equal 1 $short.Count 'capacity can be lower than requested'
$full = Select-PaRuXThrottledCpuMask -AllowedMask -1 -Cores 64
Assert-Equal -1 $full.Mask 'all 64 bits without shift wrap'
Assert-Equal 64 $full.Count 'all logical CPUs'
$upper = Select-PaRuXThrottledCpuMask -AllowedMask ([long]::MinValue) -Cores 1
Assert-Equal ([long]::MinValue) $upper.Mask 'top bit does not sign-extend'
Assert-Throws { Select-PaRuXThrottledCpuMask -AllowedMask 0 -Cores 4 } 'No eligible'

$fixture = Join-Path ([IO.Path]::GetTempPath()) ('parux-throttle-fixture-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    git -C $fixture init --quiet
    if ($LASTEXITCODE -ne 0) { throw 'Fixture Git init failed.' }
    git -C $fixture -c user.name='Fixture' -c user.email='noreply@users.noreply.github.com' commit --quiet --allow-empty -m 'First'
    if ($LASTEXITCODE -ne 0) { throw 'Fixture Git commit failed.' }
    $clean = Get-PaRuXThrottledSource $fixture
    Assert-Equal $true $clean.Clean 'clean source'
    $path = Get-PaRuXThrottleOutputPath $clean
    Assert-Equal (".ai/artifacts/throttled-tests/" + $clean.Commit) $path 'full source directory'
    Assert-PaRuXThrottledSourceUnchanged $fixture $clean
    $file = Join-Path $fixture 'untracked.txt'
    Set-Content -LiteralPath $file -Value 'fixture'
    Assert-Throws { Assert-PaRuXThrottledSourceUnchanged $fixture $clean } 'source changed'
    $dirty = Get-PaRuXThrottledSource $fixture
    Assert-Equal $false $dirty.Clean 'untracked source is diagnostic'
    $diagnostic = Get-PaRuXThrottleOutputPath $dirty
    if ($diagnostic -notmatch '/diagnostic-[a-f0-9]{32}$' -or $diagnostic -ceq (Get-PaRuXThrottleOutputPath $dirty)) {
        throw 'Diagnostic output must not reuse the same run folder.'
    }
    Remove-Item -LiteralPath $file
    git -C $fixture -c user.name='Fixture' -c user.email='noreply@users.noreply.github.com' commit --quiet --allow-empty -m 'Second'
    if ($LASTEXITCODE -ne 0) { throw 'Fixture Git commit failed.' }
    Assert-Throws { Assert-PaRuXThrottledSourceUnchanged $fixture $clean } 'source changed'
} finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
'PASS: constrained CPU masks and exact/diagnostic source scope.'

# Use a unique fixture name: a real diagnostic on the same host is not involved.
$name = 'PaRuX-Throttle-Fixture-' + [Guid]::NewGuid().ToString('N')
$helper = Join-Path $PSScriptRoot 'throttled-test-scope.ps1'
$pwsh = (Get-Process -Id $PID).Path
$escapedHelper = $helper.Replace("'", "''")
$probe = @'
. '__HELPER__'
try {
    $testLease = Enter-PaRuXThrottledRun -Name '__NAME__'
    $testLease.ReleaseMutex()
    $testLease.Dispose()
    exit 0
} catch {
    if ($_.Exception.Message -like '*Another throttled full server run is active*') { exit 3 }
    exit 1
}
'@
# Use EncodedCommand so nested quoting is not platform-dependent.
$probe = $probe.Replace('__NAME__', $name).Replace('__HELPER__', $escapedHelper)
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($probe))
$gate = Enter-PaRuXThrottledRun -Name $name
try {
    & $pwsh -NoLogo -NoProfile -EncodedCommand $encoded
    Assert-Equal 3 $LASTEXITCODE 'concurrent process is refused promptly'
} finally {
    Exit-PaRuXThrottledRun -Lease ([ref]$gate)
}
Assert-Equal $null $gate 'release clears the phase guard'

# Simulate an independently guarded child with a second inert contender
# while the first caller waits synchronously, then resume the caller's phase.
$child = @'
$ErrorActionPreference = 'Stop'
. '__HELPER__'
$childLease = Enter-PaRuXThrottledRun -Name '__NAME__'
try {
    & '__PWSH__' -NoLogo -NoProfile -EncodedCommand '__PROBE__'
    if ($LASTEXITCODE -ne 3) { throw 'Contender entered the child phase.' }
} finally {
    Exit-PaRuXThrottledRun -Lease ([ref]$childLease)
}
'@
$child = $child.Replace('__HELPER__', $escapedHelper).Replace('__NAME__', $name).
    Replace('__PWSH__', $pwsh.Replace("'", "''")).Replace('__PROBE__', $encoded)
$childEncoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($child))
& $pwsh -NoLogo -NoProfile -EncodedCommand $childEncoded
Assert-Equal 0 $LASTEXITCODE 'child acquires then excludes independent contenders during its phase'
$gate = $null
try {
    $gate = Enter-PaRuXThrottledRun -Name $name
    & $pwsh -NoLogo -NoProfile -EncodedCommand $encoded
    Assert-Equal 3 $LASTEXITCODE 'wrapper continuation excludes contenders independently'
} finally {
    Exit-PaRuXThrottledRun -Lease ([ref]$gate)
    Exit-PaRuXThrottledRun -Lease ([ref]$gate)
}
& $pwsh -NoLogo -NoProfile -EncodedCommand $encoded
Assert-Equal 0 $LASTEXITCODE 'next process can acquire after both phases and cleanup'
'PASS: cross-process validation phase handoff and exclusion.'
