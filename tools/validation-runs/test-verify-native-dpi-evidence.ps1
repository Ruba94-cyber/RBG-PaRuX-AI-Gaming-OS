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
        Bounds = [ordered]@{ tiny = '420x480'; compact = '800x720' }; Phases = @('after initial resize', 'after focusing composer', 'after focusing history search', 'after reopening pane')
        LegacyPhases = @('after initial resize', 'after reopening pane') },
    @{ Method = 'Corporate_workspaces_are_reachable_in_the_same_window_matrix'
        Bounds = $regular; Phases = @('after Corporate resize', 'after Corporate keyboard traversal') }
)
# Test IDs identify the same theory cases across separate runs; only execution IDs must be disjoint.
$testIds = @(1..8 | ForEach-Object { [Guid]::NewGuid().ToString('D') })
$declaredFixtureHost = 'Synthetic-DPI-Review-Host'
function New-Fixture([string]$Name, [int]$Dpi, [string]$Defect = '', [string]$RunId = ([Guid]::NewGuid().ToString('D')),
    [string]$FirstExecutionId = ([Guid]::NewGuid().ToString('D')), [switch]$UpperCaseExecutionIds,
    [switch]$ParameterizedDefinitions, [switch]$ShareFirstMethodDefinition, [switch]$Undated, [string]$TimeFault = '',
    [switch]$Unbound, [string]$AssemblyHash = ('b' * 64), [string]$HostFault = '') {
    # Date scales out of order and include an explicit non-UTC producer offset.
    $start = switch ($Dpi) {
        96 { '2026-02-01T10:12:00Z' }
        120 { '2026-02-01T11:16:00+01:00' }
        144 { '2026-02-01T10:10:00Z' }
    }
    if ($TimeFault -eq 'overlap') { $start = '2026-02-01T10:12:20Z' }
    $startTime = [DateTimeOffset]::Parse($start, [Globalization.CultureInfo]::InvariantCulture)
    $finish = $startTime.AddMinutes(1).ToString('o', [Globalization.CultureInfo]::InvariantCulture)
    if ($TimeFault -eq 'run-inverted') { $finish = $startTime.AddTicks(-1).ToString('o') }
    if ($TimeFault -eq 'run-imaginary-offset') { $start = $start.Replace('+01:00', '-00:00') }
    if ($TimeFault -eq 'run-unqualified') { $start = $start.Replace('+01:00', '') }
    $runTimes = '<Times creation="' + $finish + '" queuing="' + $finish + '" start="' + $start + '" finish="' + $finish + '"/>'
    if ($TimeFault -eq 'duplicate-run-times') { $runTimes += $runTimes }
    if ($Undated -or $TimeFault -eq 'rows-only') { $runTimes = '' }
    $rows = [Collections.Generic.List[string]]::new()
    $definitions = [Collections.Generic.List[string]]::new()
    $entries = [Collections.Generic.List[string]]::new()
    $class = 'PaRuX.UITests.Tests.NavigationLayoutReachabilityTests'
    foreach ($case in $cases) {
        foreach ($label in $case.Bounds.Keys) {
            $size = $case.Bounds[$label]
            $width, $height = $size -split 'x'
            $ordinal = $rows.Count
            # Deliberately serialize the results in reverse time order. Test
            # groups in a TRX need not be written in execution order.
            $spacing = if ($TimeFault -eq 'adjacent-cases') { 1 } else { 2 }
            $rowStart = $startTime.AddSeconds(5 + (7 - $ordinal) * $spacing)
            if ($ordinal -eq 1 -and $TimeFault -eq 'case-same-interval') {
                $rowStart = $startTime.AddSeconds(19).ToOffset([TimeSpan]::Zero)
            }
            if ($ordinal -eq 1 -and $TimeFault -eq 'case-overlap') { $rowStart = $rowStart.AddMilliseconds(1500) }
            $rowEnd = $rowStart.AddSeconds(1)
            if ($TimeFault -eq 'case-outside') { $rowEnd = $startTime.AddMinutes(2) }
            if ($TimeFault -eq 'case-inverted') { $rowEnd = $startTime.AddSeconds(2) }
            if ($ordinal -eq 1 -and $TimeFault -eq 'case-zero-duration') { $rowEnd = $rowStart }
            $resultTimes = ' startTime="' + $rowStart.ToString('o', [Globalization.CultureInfo]::InvariantCulture) +
                '" endTime="' + $rowEnd.ToString('o', [Globalization.CultureInfo]::InvariantCulture) + '"'
            if ($TimeFault -eq 'case-missing') {
                $resultTimes = ' startTime="' + $rowStart.ToString('o', [Globalization.CultureInfo]::InvariantCulture) + '"'
            }
            if ($Undated) { $resultTimes = '' }
            $qualifiedCase = $case.Method + ('(label: &quot;{0}&quot;, width: {1}, height: {2})' -f $label, $width, $height)
            $test = "$class.$qualifiedCase"
            $caseId = $testIds[$ordinal]
            $emitDefinition = $true
            if ($ShareFirstMethodDefinition -and $ordinal -lt 3) {
                $caseId = $testIds[0]
                $emitDefinition = $ordinal -eq 0
            }
            $phases = $case.Phases
            $focus = 'Native DPI history search focus: Ctrl+F; exact Edit; keyboard focus; inside owned window; draft unchanged'
            $focusCase = $case.ContainsKey('LegacyPhases')
            $focusFault = if ($focusCase -and $ordinal -eq 3) { $Defect } else { '' }
            if ($focusCase -and ($Defect -eq 'legacy-focus' -or $focusFault -eq 'unbracketed-focus')) {
                $phases = $case.LegacyPhases
            }
            $body = ($phases | ForEach-Object {
                if ($_ -ne 'after focusing composer' -or $focusFault -ne 'missing-focus-bracket') {
                    "  ${_}: owned Per-Monitor V2 window; DPI=$Dpi; test-host bounds=$size"
                }
                if (($_ -eq 'after focusing history search' -and $focusFault -notin @('missing-focus', 'early-focus')) -or
                    ($_ -eq 'after focusing composer' -and $focusFault -eq 'early-focus')) {
                    if ($focusFault -eq 'wrong-focus-label') { $focus.Replace('Ctrl+F', 'Ctrl+G') }
                    elseif ($focusFault -eq 'focus-draft-changed') { $focus.Replace('draft unchanged', 'draft changed') }
                    else { $focus }
                    if ($focusFault -eq 'duplicate-focus') { $focus }
                }
            }) -join [Environment]::NewLine
            if (($Defect -eq 'foreign-focus' -and $ordinal -eq 1) -or $focusFault -eq 'unbracketed-focus') {
                $body += [Environment]::NewLine + $focus
            }
            $artifact = "Native DPI artifact: executableSha256=$('a' * 64); assemblySha256=$AssemblyHash"
            if (-not $Unbound -and -not ($Defect -eq 'missing-artifact-row' -and $ordinal -eq 1)) {
                if ($Defect -eq 'different-artifact-row' -and $ordinal -eq 1) {
                    $artifact = $artifact.Replace($AssemblyHash, ('c' * 64))
                }
                if ($Defect -eq 'malformed-artifact' -and $ordinal -eq 1) {
                    $artifact = $artifact.Replace($AssemblyHash, ('g' * 64))
                }
                $body += "`n$artifact"
                if ($Defect -eq 'duplicate-artifact' -and $ordinal -eq 1) { $body += "`n$artifact" }
            }
            $executionId = if ($rows.Count -eq 0) { $FirstExecutionId } else { [Guid]::NewGuid().ToString('D') }
            if ($UpperCaseExecutionIds) { $executionId = $executionId.ToUpperInvariant() }
            $definitionId = $caseId
            $definitionClass = $class
            $definitionName = if ($ParameterizedDefinitions) { $qualifiedCase } else { $case.Method }
            $definitionExecution = $executionId
            $entryExecution = $executionId
            $entryTestId = $caseId
            $resultTestId = $caseId
            if ($UpperCaseExecutionIds) {
                # GUID equality, not textual casing, binds the existing IDs.
                $entryTestId = $entryTestId.ToUpperInvariant()
                $definitionExecution = $definitionExecution.ToLowerInvariant()
            }
            if ($rows.Count -eq 1) {
                switch ($Defect) {
                    'duplicate-result-execution' { $executionId = $FirstExecutionId.ToUpperInvariant() }
                    'missing-result-execution' { $executionId = $null }
                    'empty-result-execution' { $executionId = [Guid]::Empty.ToString('D') }
                    'malformed-result-execution' { $executionId = 'not-a-guid' }
                    'braced-result-execution' { $executionId = '{' + $executionId + '}' }
                    'padded-result-execution' { $executionId = ' ' + $executionId }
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
                    'extra-malformed-dpi' { $body += "`nafter initial resize: owned Per-Monitor V2 window; DPI=2400; test-host bounds=$size" }
                    'extra-malformed-bounds' { $body += "`nafter keyboard traversal: owned Per-Monitor V2 window; DPI=$Dpi; test-host bounds=0x0" }
                    'extra-trailing-phase-text' { $body += "`nafter advanced resize: owned Per-Monitor V2 window; DPI=96; test-host bounds=$size extra" }
                    'extra-case-alias' { $body += "`nAfter initial resize: OWNED PER-MONITOR V2 WINDOW; DPI=96; test-host bounds=$size" }
                    'extra-coordinates-only' { $body += "`nafter initial resize: DPI=96; test-host bounds=$size" }
                    'unrelated-output' { $body = "diagnostic: harness started`r`n`r`n" + $body.Replace("`n", "`r`n") + "`r`ncompleted checks" }
                    'native-not-run' { $body = "Native DPI acceptance NOT RUN: no expected scale configured.`n" + $body }
                    'only-coordinates' { $body = $body.Replace('owned Per-Monitor V2 window; ', '') }
                    'foreign-definition-class' { $definitionClass = "$class.Other" }
                    'wrong-definition-method' { $definitionName = $cases[1].Method }
                    'wrong-definition-case' { $definitionName = $qualifiedCase.Replace('compact', 'narrow') }
                    'duplicate-definition-id' { $definitionId = $testIds[0].ToUpperInvariant() }
                    'missing-definition-execution' { $definitionExecution = $null }
                    'wrong-definition-execution' { $definitionExecution = $FirstExecutionId }
                    'non-guid-result-test' { $resultTestId = 'synthetic-not-an-id' }
                    'undefined-result-test' { $resultTestId = [Guid]::NewGuid().ToString('D') }
                    'wrong-result-test' { $resultTestId = $testIds[0] }
                    'wrong-entry-test' { $entryTestId = $testIds[0] }
                    'duplicate-entry-execution' { $entryExecution = $FirstExecutionId.ToUpperInvariant() }
                    'missing-entry' { $entryExecution = $null }
                }
            }
            $diagnostics = ''
            $otherOutput = ''
            $innerResults = ''
            if ($ordinal -eq 1) {
                switch ($Defect) {
                    'stderr-diagnostic' {
                        $diagnostics = '<StdErr>Unrelated harness diagnostic.</StdErr><Metadata xmlns="urn:parux:synthetic"/>'
                    }
                    'row-error-info' { $diagnostics = '<ErrorInfo><Message>Window observation failed.</Message></ErrorInfo>' }
                    'duplicate-output' { $otherOutput = '<Output><StdErr>Unrelated harness diagnostic.</StdErr></Output>' }
                    'nested-result' {
                        $innerResults = '<InnerResults><UnitTestResult testName="nested case" outcome="Failed"/></InnerResults>'
                    }
                }
            }
            $executionAttribute = if ($null -ne $executionId) { ' executionId="' + $executionId + '"' } else { '' }
            $testHost = ' computerName="' + $declaredFixtureHost + '"'
            switch ($HostFault) {
                'missing-all' { $testHost = '' }
                'other-host' { $testHost = ' computerName="Synthetic-Other-Host"' }
                'equivalent-case' { $testHost = ' computerName="' + $declaredFixtureHost.ToUpperInvariant() + '"' }
                'missing-row' { if ($ordinal -eq 1) { $testHost = '' } }
                'foreign-row' { if ($ordinal -eq 1) { $testHost = ' computerName="Synthetic-Foreign-Row"' } }
                'empty-label' { if ($ordinal -eq 1) { $testHost = ' computerName=""' } }
                'padded-label' { if ($ordinal -eq 1) { $testHost = ' computerName=" Synthetic-Host"' } }
                'case-alias' { if ($ordinal -eq 1) { $testHost += ' ComputerName="Conflicting-Host"' } }
                'namespace-alias' { if ($ordinal -eq 1) { $testHost += ' xmlns:fake="urn:parux:synthetic" fake:computerName="Conflicting-Host"' } }
            }
            $rows.Add('<UnitTestResult' + $executionAttribute + $resultTimes + $testHost + ' testId="' + $resultTestId + '" testName="' +
                $test + '" outcome="Passed"><Output><StdOut>' + $body + '</StdOut>' + $diagnostics +
                '</Output>' + $otherOutput + $innerResults + '</UnitTestResult>')
            if ($emitDefinition) {
                $executionNode = if ($null -ne $definitionExecution) { '<Execution id="' + $definitionExecution + '"/>' } else { '' }
                $definitions.Add('<UnitTest id="' + $definitionId + '">' + $executionNode + '<TestMethod className="' +
                    $definitionClass + '" name="' + $definitionName + '"/></UnitTest>')
            }
            if ($null -ne $entryExecution) {
                $entries.Add('<TestEntry testId="' + $entryTestId + '" executionId="' + $entryExecution + '"/>')
            }
        }
    }
    $path = Join-Path $temp $Name
    $idAttribute = if ($RunId -cne '') { ' id="' + $RunId + '"' } else { '' }
    $definitionXml = '<TestDefinitions>' + ($definitions -join '') + '</TestDefinitions>'
    $entryXml = '<TestEntries>' + ($entries -join '') + '</TestEntries>'
    switch ($Defect) {
        'missing-definitions' { $definitionXml = '' }
        'duplicate-definition-section' { $definitionXml += '<TestDefinitions/>' }
        'missing-test-entries' { $entryXml = '' }
        'duplicate-entry-section' { $entryXml += '<TestEntries/>' }
    }
    $xml = '<TestRun' + $idAttribute + ' xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">' + $runTimes + '<Results>' + ($rows -join '') +
        '</Results>' + $definitionXml + $entryXml +
        '<ResultSummary outcome="Completed"><Counters total="8" executed="8" passed="8" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" notExecuted="0"/></ResultSummary></TestRun>'
    [IO.File]::WriteAllText($path, $xml)
    return $path
}
try {
    $runId = [Guid]::NewGuid().ToString('D')
    $firstExecutionId = [Guid]::NewGuid().ToString('D')
    $a = New-Fixture '100.trx' 96 -RunId $runId -FirstExecutionId $firstExecutionId
    $b = New-Fixture '125.trx' 120 -UpperCaseExecutionIds
    $c = New-Fixture '150.trx' 144
    $LASTEXITCODE = -1
    $proof = (& $checker $a $b $c) | ConvertFrom-Json
    if ($proof.status -cne 'EVIDENCE_COMPLETE' -or $proof.nativeExecutionIndependentlyAttested -or
        $proof.artifactSourceIndependentlyAttested -or $proof.scales.Count -ne 3 -or
        ($proof.scales.cases | Measure-Object -Sum).Sum -ne 24 -or
        ($proof.scales.historySearchFocusCases | Measure-Object -Sum).Sum -ne 6 -or
        $proof.recordedHistorySearchFocus -cne 'COMPLETE' -or
        $proof.recordedTestHost -cne 'MATCHING DECLARED TEST HOST LABELS') { throw 'Synthetic complete matrix was misreported.' }
    for ($i = 0; $i -lt 3; $i++) {
        $observed = (Get-FileHash -LiteralPath (@($a, $b, $c)[$i]) -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($proof.scales[$i].trxSha256 -cne $observed) { throw 'Recorded proof hash is not the input snapshot.' }
    }
    $failures = [Collections.Generic.List[string]]::new()
    $checked = 1
    if ($LASTEXITCODE -ne 0 -or $proof.recordedTimeline -cne 'DISJOINT DECLARED WINDOWS' -or
        ([DateTimeOffset]$proof.scales[1].runStartedUtc).ToUniversalTime() -ne [DateTimeOffset]'2026-02-01T10:16:00Z' -or
        ([DateTimeOffset]$proof.scales[2].runFinishedUtc).ToUniversalTime() -ne [DateTimeOffset]'2026-02-01T10:11:00Z') {
        $failures.Add('utc-disjoint-windows')
    }
    $undated100 = New-Fixture 'undated-100.trx' 96 -Undated
    $undated125 = New-Fixture 'undated-125.trx' 120 -Undated
    $undated150 = New-Fixture 'undated-150.trx' 144 -Undated
    $LASTEXITCODE = -1
    $legacy = (& $checker $undated100 $undated125 $undated150) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 2 -or $legacy.status -cne 'INCOMPLETE_TIMELINE' -or $legacy.recordedTimeline -cne 'NOT REPORTED' -or
        @($legacy.scales | Where-Object { $null -ne $_.runStartedUtc -or $null -ne $_.runFinishedUtc }).Count -ne 0) {
        $failures.Add('undated-diagnostic-should-not-pass')
    }
    $checked++
    $refused = $false
    try { $null = & $checker $a $undated125 $c } catch { $refused = $true }
    if (-not $refused) { $failures.Add('mixed-dated-and-undated') }
    $checked++
    foreach ($fault in @('overlap', 'run-inverted', 'run-imaginary-offset', 'run-unqualified',
        'case-outside', 'case-inverted', 'case-missing', 'duplicate-run-times', 'rows-only',
        'case-same-interval', 'case-overlap', 'case-zero-duration')) {
        $timing = New-Fixture "$fault.trx" 120 -TimeFault $fault
        $refused = $false
        try { $null = & $checker $a $timing $c } catch { $refused = $true }
        if (-not $refused) { $failures.Add($fault) }
        $checked++
    }
    $adjacentCases = New-Fixture 'adjacent-cases.trx' 120 -TimeFault 'adjacent-cases'
    $LASTEXITCODE = -1
    $adjacent = (& $checker $a $adjacentCases $c) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $adjacent.status -cne 'EVIDENCE_COMPLETE') {
        $failures.Add('back-to-back case intervals must be allowed in any report order')
    }
    $checked++
    $noBuild = @(New-Fixture 'legacy-100.trx' 96 -Unbound; New-Fixture 'legacy-125.trx' 120 -Unbound;
        New-Fixture 'legacy-150.trx' 144 -Unbound)
    $LASTEXITCODE = -1
    $withoutBuild = (& $checker $noBuild[0] $noBuild[1] $noBuild[2]) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 2 -or $withoutBuild.status -cne 'INCOMPLETE_ARTIFACT_BINDING' -or
        $withoutBuild.recordedDesktopFiles -cne 'NOT REPORTED') { $failures.Add('missing desktop files must not pass') }
    $checked++
    $wrongBuild = New-Fixture 'different-150.trx' 144 -AssemblyHash ('c' * 64)
    foreach ($inconsistent in @($wrongBuild, $noBuild[2])) {
        $refused = $false
        try { $null = & $checker $a $b $inconsistent } catch { $refused = $true }
        if (-not $refused) { $failures.Add('different or unbound native scale run passed') }
        $checked++
    }
    $legacyFocus = New-Fixture 'legacy-navigation-focus.trx' 120 'legacy-focus'
    $LASTEXITCODE = -1
    $withoutFocus = (& $checker $a $legacyFocus $c) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 2 -or $withoutFocus.status -cne 'INCOMPLETE_FOCUS_BINDING' -or
        $withoutFocus.recordedHistorySearchFocus -cne 'INCOMPLETE OR NOT REPORTED' -or
        $withoutFocus.scales[1].cases -ne 8 -or $withoutFocus.scales[1].historySearchFocusCases -ne 0) {
        $failures.Add('older navigation receipt must remain readable without satisfying the focus case')
    }
    $checked++
    $oldHosts = @(New-Fixture 'hostless-100.trx' 96 -HostFault 'missing-all'
        New-Fixture 'hostless-125.trx' 120 -HostFault 'missing-all'
        New-Fixture 'hostless-150.trx' 144 -HostFault 'missing-all')
    $LASTEXITCODE = -1
    $withoutHosts = (& $checker $oldHosts[0] $oldHosts[1] $oldHosts[2]) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 2 -or $withoutHosts.status -cne 'INCOMPLETE_HOST_BINDING' -or
        $withoutHosts.recordedTestHost -cne 'NOT REPORTED') { $failures.Add('no-host-proof') }
    $checked++
    $caseHost = New-Fixture 'same-host-case.trx' 120 -HostFault 'equivalent-case'
    $same = (& $checker $a $caseHost $c) | ConvertFrom-Json
    if ($same.status -cne 'EVIDENCE_COMPLETE') { $failures.Add('same-host-label-case') }
    $checked++
    foreach ($fault in @('other-host', 'missing-all', 'missing-row', 'foreign-row',
        'empty-label', 'padded-label', 'case-alias', 'namespace-alias')) {
        $hostTrx = New-Fixture "host-fault-$fault.trx" 120 -HostFault $fault
        $refused = $false
        try { $null = & $checker $a $hostTrx $c } catch { $refused = $true }
        if (-not $refused) { $failures.Add("host-$fault") }
        $checked++
    }

    $parameterized = New-Fixture 'parameterized.trx' 120 -ParameterizedDefinitions
    $sharedMethod = New-Fixture 'shared-method-id.trx' 120 -ShareFirstMethodDefinition
    $unrelatedOutput = New-Fixture 'unrelated-output.trx' 120 'unrelated-output'
    $stderr = New-Fixture 'stderr-diagnostic.trx' 120 'stderr-diagnostic'
    $cdata = New-Fixture 'stdout-cdata.trx' 120
    $cdataText = [IO.File]::ReadAllText($cdata).Replace('<StdOut>', '<StdOut><![CDATA[').Replace('</StdOut>', ']]></StdOut>')
    [IO.File]::WriteAllText($cdata, $cdataText)
    foreach ($compatible in @($parameterized, $sharedMethod, $unrelatedOutput, $stderr, $cdata)) {
        $otherProof = (& $checker $a $compatible $c) | ConvertFrom-Json
        if ($otherProof.status -cne 'EVIDENCE_COMPLETE') { throw 'A compatible VSTest method binding was refused.' }
        $checked++
    }
    foreach ($bad in @('wrong-scale', 'mixed-bounds', 'extra-malformed-dpi', 'extra-malformed-bounds',
        'extra-trailing-phase-text', 'extra-case-alias', 'extra-coordinates-only', 'missing-phase', 'duplicate-case', 'only-coordinates',
        'duplicate-theory-name', 'wrong-theory-bounds', 'wrong-theory-label', 'wrong-method-case', 'trailing-theory-name',
        'duplicate-result-execution', 'missing-result-execution', 'empty-result-execution', 'malformed-result-execution',
        'braced-result-execution', 'padded-result-execution', 'missing-definitions', 'duplicate-definition-section',
        'missing-test-entries', 'duplicate-entry-section', 'foreign-definition-class', 'wrong-definition-method',
        'wrong-definition-case', 'duplicate-definition-id', 'missing-definition-execution', 'wrong-definition-execution',
        'non-guid-result-test', 'undefined-result-test', 'wrong-result-test', 'wrong-entry-test', 'duplicate-entry-execution',
        'missing-entry', 'native-not-run', 'row-error-info', 'duplicate-output', 'nested-result',
        'missing-artifact-row', 'different-artifact-row', 'malformed-artifact', 'duplicate-artifact',
        'missing-focus', 'duplicate-focus', 'wrong-focus-label', 'focus-draft-changed', 'early-focus',
        'foreign-focus', 'unbracketed-focus', 'missing-focus-bracket')) {
        $path = New-Fixture "$bad.trx" 120 $bad
        $refused = $false
        try { $null = & $checker $a $path $c } catch { $refused = $true }
        if (-not $refused) { $failures.Add($bad) }
        $checked++
    }
    $timingXml = [IO.File]::ReadAllText($b)
    foreach ($fault in @(
        @{ Name = 'aliased-run-start'; Needle = '<Times '; Replacement = '<Times Start="contradiction" ' },
        @{ Name = 'foreign-run-times'; Needle = '</Times>'; Replacement = '</Times><times xmlns="urn:synthetic"/>' },
        @{ Name = 'aliased-case-start'; Needle = ' startTime='; Replacement = ' STARTTIME="contradiction" startTime=' },
        @{ Name = 'foreign-case-end'; Needle = ' endTime='; Replacement = ' xmlns:z="urn:synthetic" z:endTime="contradiction" endTime=' }
    )) {
        $path = Join-Path $temp ($fault.Name + '.trx')
        $needle = $fault.Needle
        if ($fault.Name -eq 'foreign-run-times' -and !$timingXml.Contains($needle)) {
            $needle = '<Results>'
            $fault.Replacement = '<times xmlns="urn:synthetic"/><Results>'
        }
        if (!$timingXml.Contains($needle)) { throw "Missing timing fixture anchor: $needle" }
        [IO.File]::WriteAllText($path, $timingXml.Replace($needle, $fault.Replacement))
        $refused = $false
        try { $null = & $checker $a $path $c } catch { $refused = $true }
        if (-not $refused) { $failures.Add($fault.Name) }
        $checked++
    }
    $identitySource = [IO.File]::ReadAllText($b)
    foreach ($fault in @(
        @{ Name = 'aliased-run-id'; Anchor = '<TestRun '; Replace = '<TestRun ID="contradiction" ' },
        @{ Name = 'foreign-definition-section'; Anchor = '<TestDefinitions>'; Replace = '<TestDefinitions xmlns="urn:synthetic"/><TestDefinitions>' },
        @{ Name = 'aliased-entry-section'; Anchor = '<TestEntries>'; Replace = '<testentries/><TestEntries>' },
        @{ Name = 'aliased-definition-id'; Anchor = '<UnitTest '; Replace = '<UnitTest ID="contradiction" ' },
        @{ Name = 'foreign-definition-execution'; Anchor = '<Execution '; Replace = '<Execution xmlns="urn:synthetic"/><Execution ' },
        @{ Name = 'aliased-execution-id'; Anchor = '<Execution '; Replace = '<Execution ID="contradiction" ' },
        @{ Name = 'aliased-method-name'; Anchor = '<TestMethod '; Replace = '<TestMethod NAME="contradiction" ' },
        @{ Name = 'aliased-entry-test-id'; Anchor = '<TestEntry '; Replace = '<TestEntry TESTID="contradiction" ' },
        @{ Name = 'foreign-output'; Anchor = '<Output>'; Replace = '<Output xmlns="urn:synthetic"/><Output>' },
        @{ Name = 'aliased-nested-result'; Anchor = '<Output>'; Replace = '<innerresults/><Output>' },
        @{ Name = 'foreign-stdout'; Anchor = '<StdOut>'; Replace = '<StdOut xmlns="urn:synthetic">Different observation</StdOut><StdOut>' },
        @{ Name = 'aliased-error-info'; Anchor = '<StdOut>'; Replace = '<errorinfo/><StdOut>' },
        @{ Name = 'nested-failed-result-in-stdout'; Anchor = '<StdOut>'; Replace = '<StdOut><UnitTestResult outcome="Failed"/>' },
        @{ Name = 'phase-wrapped-in-stdout'; Anchor = 'after initial resize:'; Replace = '<Observation xmlns="urn:synthetic">after</Observation> initial resize:' },
        @{ Name = 'phase-split-by-stdout-comment'; Anchor = 'after initial resize:'; Replace = 'af<!-- comment split -->ter initial resize:' }
    )) {
        if (!$identitySource.Contains($fault.Anchor)) { throw "Missing TRX identity fixture anchor: $($fault.Anchor)" }
        $identityPath = Join-Path $temp ($fault.Name + '.trx')
        [IO.File]::WriteAllText($identityPath, $identitySource.Replace($fault.Anchor, $fault.Replace))
        $refused = $false
        try { $null = & $checker $a $identityPath $c } catch { $refused = $true }
        if (!$refused) { $failures.Add($fault.Name) }
        $checked++
    }
    $summary = $proof | ConvertTo-Json -Depth 4
    if ($summary -match [regex]::Escape($runId) -or $summary -match [regex]::Escape($firstExecutionId) -or
        $summary -match [regex]::Escape($declaredFixtureHost) -or
        @($proof.scales | Where-Object { $null -ne $_.PSObject.Properties['declaredHost'] }).Count -ne 0) {
        throw 'Private run, result or host identity escaped the evidence summary.'
    }
    # Keep a fresh TestRun ID but reuse one execution from another scale.
    $reused = New-Fixture 'reused-row-across-scales.trx' 144 -FirstExecutionId $firstExecutionId.ToUpperInvariant()
    $refused = $false
    try { $null = & $checker $a $b $reused } catch { $refused = $true }
    if (-not $refused) { $failures.Add('reused-result-across-scales') }
    $checked++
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
    Push-Location $temp
    try {
        $relative = (& $checker '100.trx' '125.trx' '150.trx') | ConvertFrom-Json
        if ($relative.status -cne 'EVIDENCE_COMPLETE') { throw 'Ordinary relative TRX input was refused.' }
        $checked++
    } finally { Pop-Location }
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        $link = Join-Path $temp 'linked-parent'
        [IO.Directory]::CreateSymbolicLink($link, $temp) | Out-Null
        try {
            $refused = $false
            try { $null = & $checker (Join-Path $link '100.trx') $b $c }
            catch { $refused = $_.Exception.Message -like '*no DPI matrix result was issued*' }
            if (-not $refused) { $failures.Add('linked-ancestor-input') }
            $checked++
        } finally { [IO.Directory]::Delete($link) }
    }
    $tooLarge = Join-Path $temp 'too-large.trx'
    $stream = [IO.File]::Create($tooLarge)
    try { $stream.SetLength(2MB + 1) } finally { $stream.Dispose() }
    $refused = $false
    try { $null = & $checker $a $tooLarge $c } catch { $refused = $true }
    if (-not $refused) { throw 'Oversized evidence was not rejected.' }
    $checked++
    foreach ($case in @(@('100', $a, 96), @('125', $b, 120), @('150', $c, 144))) {
        $single = (& $checker -SingleScale $case[0] -ScaleTrx $case[1]) | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or $single.status -cne 'SINGLE_SCALE_EVIDENCE_REVIEWED' -or
            $single.matrix -cne 'NOT RUN' -or $single.nativeExecutionIndependentlyAttested -or
            $single.artifactSourceIndependentlyAttested -or $single.scale.observedDpi -ne $case[2] -or
            $single.scale.historySearchFocusCases -ne 2 -or $single.scale.cases -ne 8 -or
            $single.scale.PSObject.Properties['declaredHost']) { throw 'Incorrect single-scale evidence classification.' }
        $checked++
    }
    foreach ($incomplete in @($undated125, $noBuild[1], $legacyFocus)) {
        $single = (& $checker -SingleScale 125 -ScaleTrx $incomplete) | ConvertFrom-Json
        if ($LASTEXITCODE -ne 2 -or $single.status -cne 'INCOMPLETE_SINGLE_SCALE_EVIDENCE' -or
            $single.matrix -cne 'NOT RUN') { throw 'Incomplete single-scale evidence appeared complete.' }
        $checked++
    }
    $refused = $false
    try { $null = & $checker -SingleScale 125 -ScaleTrx $a }
    catch { $refused = $_.Exception.Message -like '*no scale result was issued*' }
    if (!$refused) { throw 'Wrong scale supplied evidence to a different scale.' }
    $checked++

    $commit = 'c' * 40
    $fresh = '2026-02-01T10:00:00Z'
    if ($proof.recordedExactCaptureStack -cne 'NOT REVIEWED') {
        throw 'TRX-only navigation observations asserted an exact capture stack.'
    }
    $checked++
    $captureFiles = @()
    foreach ($row in $proof.scales) {
        $capture = [ordered]@{
            schemaVersion = 2
            status = 'SINGLE_SCALE_EVIDENCE_REVIEWED'
            matrix = 'NOT RUN'
            cleanSourceCommitObservedBeforeAndAfter = $commit
            artifactSourceIndependentlyAttested = $false
            scaleReceipt = $row
            prebuiltUiAssemblySha256 = 'f' * 64
            prebuiltCoreFiles = [ordered]@{
                executableSha256 = '1' * 64; assemblySha256 = '2' * 64
                depsSha256 = '3' * 64; runtimeConfigSha256 = '4' * 64
            }
        }
        $captureFile = Join-Path $temp ("capture-$($row.scalePercent).json")
        [IO.File]::WriteAllText($captureFile, ($capture | ConvertTo-Json -Depth 6))
        $captureFiles += $captureFile
    }
    $options = @{ CaptureReceipts = @($captureFiles[1], $captureFiles[2], $captureFiles[0])
        ExactCaptureSourceCommit = $commit; CaptureNotBeforeUtc = $fresh }
    $matrix = (& $checker $a $b $c @options) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $matrix.status -cne 'EXACT_STACK_EVIDENCE_REVIEWED' -or
        $matrix.recordedExactCaptureStack -cne 'MATCHING DECLARED CAPTURE STACK' -or
        $matrix.artifactSourceIndependentlyAttested -or $matrix.nativeExecutionIndependentlyAttested) {
        throw 'Same exact capture stack was not reported within its proper scope.'
    }
    $checked++

    function Assert-CaptureRefused([string]$Name, [string[]]$Paths, [string]$Source = $commit,
        [string]$Cutoff = $fresh, [string]$Report125 = $b) {
        $refused = $false
        try { $null = & $checker $a $Report125 $c -CaptureReceipts $Paths -ExactCaptureSourceCommit $Source -CaptureNotBeforeUtc $Cutoff }
        catch { $refused = $_.Exception.Message -like '*no DPI matrix result was issued*' }
        if (!$refused) { $failures.Add($Name) }
        $script:checked++
    }

    $refused = $false
    try { $null = & $checker $a $b $c -CaptureReceipts $captureFiles -ExactCaptureSourceCommit $commit }
    catch { $refused = $_.Exception.Message -like '*no DPI matrix result was issued*' }
    if (!$refused) { $failures.Add('missing-reviewed-capture-cutoff') }
    $checked++

    Assert-CaptureRefused 'stale-capture-cutoff' $captureFiles $commit '2026-02-01T10:11:00Z'
    Assert-CaptureRefused 'other-expected-commit' $captureFiles ('d' * 40)
    Assert-CaptureRefused 'missing-capture' @($captureFiles[0], $captureFiles[2])
    Assert-CaptureRefused 'duplicate-capture' @($captureFiles[0], $captureFiles[0], $captureFiles[2])
    Assert-CaptureRefused 'different-same-scale-trx' $captureFiles $commit $fresh (New-Fixture 'replacement-125.trx' 120)
    Assert-CaptureRefused 'legacy-trx-cannot-satisfy-exact-stack' $captureFiles $commit $fresh $legacyFocus
    $text = [IO.File]::ReadAllText($captureFiles[1])
    foreach ($fault in @(
        @{ Name = 'mixed-core-apphost'; Needle = ('1' * 64); Replacement = ('5' * 64) },
        @{ Name = 'mixed-core-assembly'; Needle = ('2' * 64); Replacement = ('5' * 64) },
        @{ Name = 'mixed-core-deps'; Needle = ('3' * 64); Replacement = ('5' * 64) },
        @{ Name = 'mixed-core-runtime-config'; Needle = ('4' * 64); Replacement = ('5' * 64) },
        @{ Name = 'mixed-test-harness'; Needle = ('f' * 64); Replacement = ('e' * 64) },
        @{ Name = 'swapped-trx-digest'; Needle = $proof.scales[1].trxSha256; Replacement = $proof.scales[0].trxSha256 },
        @{ Name = 'changed-declared-start'; Needle = '2026-02-01T10:16:00'; Replacement = '2026-02-01T10:16:01' },
        @{ Name = 'fake-attestation'; Needle = '"artifactSourceIndependentlyAttested": false'; Replacement = '"artifactSourceIndependentlyAttested": true' },
        @{ Name = 'aliased-core-key'; Needle = '"depsSha256"'; Replacement = '"DepsSha256"' },
        @{ Name = 'ambiguous-schema'; Needle = '"schemaVersion": 2'; Replacement = '"schemaVersion": 1, "schemaVersion": 2' },
        @{ Name = 'legacy-sidecar'; Needle = '"schemaVersion": 2'; Replacement = '"schemaVersion": 1' }
    )) {
        if (!$text.Contains($fault.Needle)) { throw "Missing capture fixture anchor: $($fault.Name)." }
        $bad = Join-Path $temp ($fault.Name + '.json')
        [IO.File]::WriteAllText($bad, $text.Replace($fault.Needle, $fault.Replacement))
        Assert-CaptureRefused $fault.Name @($captureFiles[0], $bad, $captureFiles[2])
    }
    $largeCapture = Join-Path $temp 'oversized-capture.json'
    [IO.File]::WriteAllText($largeCapture, (' ' * (16KB + 1)))
    Assert-CaptureRefused 'oversized-capture' @($captureFiles[0], $largeCapture, $captureFiles[2])
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        $alias = Join-Path $temp 'linked-capture.json'
        [IO.File]::CreateSymbolicLink($alias, $captureFiles[1]) | Out-Null
        try { Assert-CaptureRefused 'linked-capture' @($captureFiles[0], $alias, $captureFiles[2]) }
        finally { [IO.File]::Delete($alias) }
    }

    if ($failures.Count -gt 0) { throw ('Synthetic defects not rejected: ' + ($failures -join ', ')) }
    Write-Host "$checked synthetic DPI evidence tests passed; all native execution NOT RUN."
} finally { [IO.Directory]::Delete($temp, $true) }
