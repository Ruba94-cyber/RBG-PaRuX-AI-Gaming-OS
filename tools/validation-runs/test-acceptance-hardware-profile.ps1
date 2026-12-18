# Exercise the exact inventory policy with inert CIM observations; no acceptance credit.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scriptPath = Join-Path $PSScriptRoot 'get-acceptance-prerequisites.ps1'
$source = Get-Content -Raw -LiteralPath $scriptPath
$start = $source.IndexOf('if ($HardwareProfilePreflight -or', [StringComparison]::Ordinal)
$end = $source.IndexOf('if (-not $isWindowsHost) {', $start, [StringComparison]::Ordinal)
$policy = [scriptblock]::Create($source.Substring($start, $end - $start))
function Check($condition, [string]$label) {
    if (-not $condition) { throw "Hardware profile check failed: $label" }
}
function Replay([bool]$isWindowsHost, [bool]$HardwareProfilePreflight, [string]$ReportedEgpuLink,
    [bool]$MissingModule) {
    $record = [ordered]@{}
    $calls = [Collections.Generic.List[string]]::new()
    function Get-CimInstance($ClassName, $Property) {
        $calls.Add("$ClassName/$Property")
        if ($ClassName -ceq 'Win32_OperatingSystem') {
            return [pscustomobject]@{ TotalVisibleMemorySize = [uint64](26GB / 1KB) }
        }
        [pscustomobject]@{ Capacity = [uint64]16GB; SerialNumber = 'synthetic-omit' }
        [pscustomobject]@{ Capacity = if ($MissingModule) { [uint64]0 } else { [uint64]16GB } }
    }
    # The explicit-link branch also accepts the observed script parameter binding.
    if (-not $HardwareProfilePreflight) { $PSBoundParameters.Remove('ReportedEgpuLink') | Out-Null }
    . $policy
    [pscustomobject]@{ Profile = $record['hardwareProfile']; Calls = $calls }
}
$observed = Replay $true $true 'OCuLink' $false
Check ($observed.Profile.installedMemoryBytes -eq 32GB) 'installed bytes'
Check ($observed.Profile.windowsVisibleMemoryBytes -eq 26GB) 'visible bytes'
Check ($observed.Profile.egpuLinkEvidence -ceq 'OPERATOR REPORTED ONLY') 'no inferred link'
Check ($observed.Calls.Count -eq 2) 'bounded selected class observations'
Check ((ConvertTo-Json -InputObject $observed.Profile) -cnotmatch 'synthetic-omit') 'no serial'
Check ($observed.Profile.testedBuild -ceq 'NOT OBSERVED' -and $observed.Profile.dedicatedVram -ceq 'NOT OBSERVED') 'no hardware certification'
$mismatch = Replay $true $true 'USB4' $true
Check ($null -eq $mismatch.Profile.installedMemoryBytes -and $mismatch.Profile.windowsVisibleMemoryBytes -eq 26GB) 'no substitute for missing module'
$portable = Replay $false $true 'Unknown' $false
Check ($portable.Profile.egpuLinkEvidence -ceq 'NOT REPORTED' -and $portable.Calls.Count -eq 0) 'no CIM on other platforms'
$default = Replay $true $false 'Unknown' $false
Check ($null -eq $default.Profile -and $default.Calls.Count -eq 0) 'default unchanged'
if (-not $IsWindows) {
    $report = & $scriptPath -ReportedEgpuLink USB4 | ConvertFrom-Json
    Check ($report.hardwareProfile.reportedEgpuLink -ceq 'USB4' -and $null -eq $report.hardwareProfile.installedMemoryBytes -and
        $report.nativeTests -ceq 'BLOCKED') 'actual non-Windows entry point'
}
Write-Output 'Hardware profile checks PASS. Native hardware acceptance NOT RUN.'
