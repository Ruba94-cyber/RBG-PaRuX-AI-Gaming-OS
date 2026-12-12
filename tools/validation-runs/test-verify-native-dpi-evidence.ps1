# Synthetic reports exercise receipt parsing only, never native DPI or UI.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$checker = Join-Path $PSScriptRoot 'verify-native-dpi-evidence.ps1'
$temp = Join-Path ([IO.Path]::GetTempPath()) ('parux-dpi-fixture-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($temp) | Out-Null
$regular = [ordered]@{ narrow = '560x560'; compact = '800x720'; wide = '1400x900' }
$cases = @(
    @{ Method = 'Every_workspace_is_reachable_by_mouse_and_keyboard_at_each_window_size'
        Bounds = $regular; Phases = @('after initial resize', 'after advanced resize', 'after keyboard traversal') },
    @{ Method = 'Collapsed_navigation_pane_keeps_every_workspace_reachable_and_can_be_reopened'
        Bounds = [ordered]@{ tiny = '420x480'; compact = '800x720' }; Phases = @('after initial resize', 'after reopening pane') },
    @{ Method = 'Corporate_workspaces_are_reachable_in_the_same_window_matrix'
        Bounds = $regular; Phases = @('after Corporate resize', 'after Corporate keyboard traversal') }
)
function New-Fixture([string]$Name, [int]$Dpi, [string]$Defect = '', [string]$RunId = ([Guid]::NewGuid().ToString('D'))) {
    $rows = [Collections.Generic.List[string]]::new()
    foreach ($case in $cases) {
        foreach ($label in $case.Bounds.Keys) {
            $size = $case.Bounds[$label]
            $width, $height = $size -split 'x'
            $test = 'PaRuX.UITests.Tests.NavigationLayoutReachabilityTests.' + $case.Method +
                ('(label: &quot;{0}&quot;, width: {1}, height: {2})' -f $label, $width, $height)
            $body = ($case.Phases | ForEach-Object {
                "  ${_}: owned Per-Monitor V2 window; DPI=$Dpi; test-host bounds=$size"
            }) -join "`n"
            if ($rows.Count -eq 1) {
                switch ($Defect) {
                    'wrong-scale' { $body = $body.Replace("DPI=$Dpi", 'DPI=96') }
                    'mixed-bounds' {
                        $lines = $body -split "`n"
                        $lines[1] = $lines[1].Replace("$size", '1400x900')
                        $body = $lines -join "`n"
                    }
                    'missing-phase' { $body = ($body -split "`n")[0] }
                    'duplicate-case' { $body = $body.Replace("$size", '560x560') }
                    'duplicate-theory-name' {
                        $test = $test.Replace('compact', 'narrow').Replace('800', '560').Replace('720', '560')
                    }
                    'wrong-theory-bounds' { $test = $test.Replace('width: 800', 'width: 1400') }
                    'wrong-theory-label' { $test = $test.Replace('compact', 'wide') }
                    'wrong-method-case' { $test = $test.Replace('.Every_workspace', '.every_workspace') }
                    'trailing-theory-name' { $test += ' extra' }
                    'only-coordinates' { $body = $body.Replace('owned Per-Monitor V2 window; ', '') }
                }
            }
            $rows.Add('<UnitTestResult testName="' + $test + '" outcome="Passed"><Output><StdOut>' + $body + '</StdOut></Output></UnitTestResult>')
        }
    }
    $path = Join-Path $temp $Name
    $idAttribute = if ($RunId -cne '') { ' id="' + $RunId + '"' } else { '' }
    $xml = '<TestRun' + $idAttribute + ' xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>' + ($rows -join '') +
        '</Results><ResultSummary outcome="Completed"><Counters total="8" executed="8" passed="8" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" notExecuted="0"/></ResultSummary></TestRun>'
    [IO.File]::WriteAllText($path, $xml)
    return $path
}
try {
    $runId = [Guid]::NewGuid().ToString('D')
    $a = New-Fixture '100.trx' 96 -RunId $runId
    $b = New-Fixture '125.trx' 120
    $c = New-Fixture '150.trx' 144
    $proof = (& $checker $a $b $c) | ConvertFrom-Json
    if ($proof.status -cne 'EVIDENCE_COMPLETE' -or $proof.nativeExecutionIndependentlyAttested -or
        $proof.artifactSourceIndependentlyAttested -or $proof.scales.Count -ne 3 -or
        ($proof.scales.cases | Measure-Object -Sum).Sum -ne 24) { throw 'Synthetic complete matrix was misreported.' }
    for ($i = 0; $i -lt 3; $i++) {
        $observed = (Get-FileHash -LiteralPath (@($a, $b, $c)[$i]) -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($proof.scales[$i].trxSha256 -cne $observed) { throw 'Recorded proof hash is not the input snapshot.' }
    }
    $failures = [Collections.Generic.List[string]]::new()
    $checked = 1
    foreach ($bad in @('wrong-scale', 'mixed-bounds', 'missing-phase', 'duplicate-case', 'only-coordinates',
        'duplicate-theory-name', 'wrong-theory-bounds', 'wrong-theory-label', 'wrong-method-case', 'trailing-theory-name')) {
        $path = New-Fixture "$bad.trx" 120 $bad
        $refused = $false
        try { $null = & $checker $a $path $c } catch { $refused = $true }
        if (-not $refused) { $failures.Add($bad) }
        $checked++
    }
    if (($proof | ConvertTo-Json -Depth 4).Contains($runId)) { throw 'Private run identity escaped the evidence summary.' }
    foreach ($fault in @(
        @{ Name = 'duplicate-run'; Id = $runId.ToUpperInvariant() },
        @{ Name = 'missing-run'; Id = '' },
        @{ Name = 'empty-run'; Id = [Guid]::Empty.ToString('D') },
        @{ Name = 'invalid-run'; Id = 'not-a-guid' })) {
        $path = New-Fixture ($fault.Name + '.trx') 120 -RunId $fault.Id
        $refused = $false
        try { $null = & $checker $a $path $c } catch { $refused = $true }
        if (-not $refused) { $failures.Add($fault.Name) }
        $checked++
    }
    $tooLarge = Join-Path $temp 'too-large.trx'
    $stream = [IO.File]::Create($tooLarge)
    try { $stream.SetLength(2MB + 1) } finally { $stream.Dispose() }
    $refused = $false
    try { $null = & $checker $a $tooLarge $c } catch { $refused = $true }
    if (-not $refused) { throw 'Oversized evidence was not rejected.' }
    $checked++
    if ($failures.Count -gt 0) { throw ('Synthetic defects not rejected: ' + ($failures -join ', ')) }
    Write-Host "$checked synthetic DPI matrix evidence tests passed; all native execution NOT RUN."
} finally { [IO.Directory]::Delete($temp, $true) }
