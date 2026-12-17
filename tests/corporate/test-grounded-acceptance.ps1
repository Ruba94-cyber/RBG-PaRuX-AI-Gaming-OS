$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot 'measure-corporate-lite.ps1'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "Acceptance script does not parse: $errors" }
$function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-GroundedCase' }, $true)
if (-not $function) { throw 'Grounded case evaluator missing' }
Invoke-Expression $function.Extent.Text
$function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-TrayExit' }, $true)
if (-not $function) { throw 'Tray exit evaluator missing' }
Invoke-Expression $function.Extent.Text
$function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-NetworkLoopback' }, $true)
if (-not $function) { throw 'Network loopback evaluator missing' }
Invoke-Expression $function.Extent.Text
$function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-AcceptanceEvidenceFailures' }, $true)
if (-not $function) { throw 'Acceptance evidence evaluator missing' }
Invoke-Expression $function.Extent.Text
$function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-AbstentionCase' }, $true)
if (-not $function) { throw 'Abstention evaluator missing' }
Invoke-Expression $function.Extent.Text

$function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-KillRecoveryEvidence' }, $true)
if (-not $function) { throw 'Hard-kill recovery evaluator missing' }
Invoke-Expression $function.Extent.Text

$function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'New-CorporateRunSummary' }, $true)
if (-not $function) { throw 'Structured acceptance summary missing' }
Invoke-Expression $function.Extent.Text

$connectionHelper = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Read-CorporateConnectionEvidence'
}, $true)
if (-not $connectionHelper) { throw 'Network evidence reader missing' }
. ([scriptblock]::Create($connectionHelper.Extent.Text))
$fixturePath = [IO.Path]::GetTempFileName()
$header = 'ts,pid,name,local,remote,state'
$listener = '2025-01-01T00:00:00.0000000Z,42,PaRuX,:::1234,:::0,Listen'
$outbound = '2025-01-01T00:00:01.0000000Z,42,PaRuX,192.0.2.1:1234,198.51.100.1:443,Established'
$connectionChecks = 0
try {
    foreach ($case in @(
        @{ lines = @($header); expected = 0 },
        @{ lines = @($header, $listener, $outbound); expected = 2 },
        @{ lines = @(); expected = -1 },
        @{ lines = @('ts,pid,name,local,remote'); expected = -1 },
        @{ lines = @($header, $listener.Substring(0, $listener.LastIndexOf(','))); expected = -1 },
        @{ lines = @($header, '2025-01-01T00:00:00.0000000Z,42,PaRuX,:::1234,,Listen'); expected = -1 },
        @{ lines = @($header, "$listener,unexpected"); expected = -1 }
    )) {
        [IO.File]::WriteAllLines($fixturePath, [string[]]$case.lines)
        $rows = @()
        $observed = -1
        try { $rows = @(Read-CorporateConnectionEvidence $fixturePath); $observed = $rows.Count } catch {}
        if ($observed -ne $case.expected) { throw "Unexpected network file result: fixture $connectionChecks" }
        if ($observed -eq 2 -and ($rows[0].state -cne 'Listen' -or $rows[1].state -cne 'Established')) {
            throw 'The reader misclassified observed rows.'
        }
        $connectionChecks++
    }
} finally { [IO.File]::Delete($fixturePath) }

$packageHelper = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Test-CorporatePackageDescendant'
}, $true)
if (-not $packageHelper) { throw 'Package process scope helper missing' }
. ([scriptblock]::Create($packageHelper.Extent.Text))
$syntheticRoot = Join-Path ([IO.Path]::GetTempPath()) 'synthetic-package-test'
$separator = [IO.Path]::DirectorySeparatorChar
$packageScopeChecks = 0
foreach ($case in @(
    @{ path = (Join-Path $syntheticRoot 'app/PaRuX.exe'); root = $syntheticRoot; expected = $true },
    @{ path = (Join-Path $syntheticRoot 'PaRuX.exe'); root = ($syntheticRoot + $separator); expected = $true },
    @{ path = ($syntheticRoot + '-unrelated' + $separator + 'PaRuX.exe'); root = $syntheticRoot; expected = $false },
    @{ path = (Join-Path $syntheticRoot '../outside.exe'); root = $syntheticRoot; expected = $false },
    @{ path = $syntheticRoot; root = $syntheticRoot; expected = $false },
    @{ path = ($syntheticRoot + $separator); root = $syntheticRoot; expected = $false },
    @{ path = 'app/PaRuX.exe'; root = $syntheticRoot; expected = $false },
    @{ path = (Join-Path $syntheticRoot 'PaRuX.exe'); root = [IO.Path]::GetPathRoot($syntheticRoot); expected = $false },
    @{ path = $null; root = $syntheticRoot; expected = $false }
)) {
    if ((Test-CorporatePackageDescendant $case.path $case.root) -ne $case.expected) {
        throw "Unexpected package process scope: fixture $packageScopeChecks."
    }
    $packageScopeChecks++
}
$source = $ast.Extent.Text
if ($source -match '\.Path\.StartsWith\(\$(?:Root|stageRoot|extract),' -or
    -not $source.Contains("@('Test-NetworkLoopback', 'Test-CorporatePackageDescendant')")) {
    throw 'Package cleanup and the generated sampler must both share the directory scope.'
}
# Compose the actual child script without writing or starting it, then load
# only the generated helpers. The process/registry/network body is never run.
$generatedSampler = & {
    foreach ($left in @('$samplerBody', '$parameterLine, $remainingSamplerBody', '$samplerHelpers')) {
        $statement = $ast.Find({
            param($node)
            $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -ceq $left
        }, $true)
        if (-not $statement) { throw "Sampler fixture is missing $left." }
        . ([scriptblock]::Create($statement.Extent.Text))
    }
    (@($parameterLine) + @($samplerHelpers) + @($remainingSamplerBody) -join "`r`n")
}
$samplerAst = [System.Management.Automation.Language.Parser]::ParseInput($generatedSampler, [ref]$tokens, [ref]$errors)
if ($errors.Count -or $null -eq $samplerAst.ParamBlock -or $samplerAst.ParamBlock.Parameters.Count -ne 6) {
    throw 'Generated child sampler source is invalid.'
}
& {
    foreach ($name in @('Test-NetworkLoopback', 'Test-CorporatePackageDescendant')) {
        $childHelper = $samplerAst.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
        }, $true)
        if (-not $childHelper) { throw "Generated sampler is missing $name." }
        . ([scriptblock]::Create($childHelper.Extent.Text))
    }
    if ((Test-CorporatePackageDescendant ($syntheticRoot + '-unrelated' + $separator + 'PaRuX.exe') $syntheticRoot) -or
        -not (Test-CorporatePackageDescendant (Join-Path $syntheticRoot 'PaRuX.exe') $syntheticRoot) -or
        -not (Test-NetworkLoopback '127.0.0.1')) { throw 'Generated sampler lost helper argument binding.' }
}
$packageScopeChecks++
Write-Host "Canonical package process scope checks passed: $packageScopeChecks."

$closeHelper = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Test-CorporateAppAliveAfterWindowClose'
}, $true)
if (-not $closeHelper) { throw 'Window-close observation helper missing' }
. ([scriptblock]::Create($closeHelper.Extent.Text))
function Start-Sleep { param($Seconds) } # No real wait or host/UI interactions.
foreach ($mode in @('Hidden', 'Refused', 'StillVisible', 'Exited', 'Replaced', 'NoWindow', 'Unreadable')) {
    $fixture = [pscustomobject]@{
        HasExited = $false; MainWindowHandle = [IntPtr]42; Mode = $mode
        StartTime = [datetime]::new(2025, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
    }
    if ($mode -eq 'NoWindow') { $fixture.MainWindowHandle = [IntPtr]::Zero }
    $fixture | Add-Member -MemberType ScriptMethod -Name Refresh -Value {
        if ($this.Mode -eq 'Unreadable') { throw 'Inert unavailable process' }
    }
    $fixture | Add-Member -MemberType ScriptMethod -Name CloseMainWindow -Value {
        if ($this.Mode -eq 'Refused') { return $false }
        if ($this.Mode -eq 'Exited') { $this.HasExited = $true }
        if ($this.Mode -eq 'Replaced') { $this.StartTime = $this.StartTime.AddSeconds(1) }
        if ($this.Mode -ne 'StillVisible') { $this.MainWindowHandle = [IntPtr]::Zero }
        return $true
    }
    if ((Test-CorporateAppAliveAfterWindowClose $fixture) -ne ($mode -eq 'Hidden')) {
        throw "Unexpected window-close evidence for $mode"
    }
}

$hostInfo = @{ osVersion = '10.0.26100'; logicalCores = 8; ramGiB = 16 }
$identity = @{ sha256 = 'a' * 64; sourceCommit = 'b' * 40 }
$reportInput = [ordered]@{
    acceptance = @{ enforced = $true; passed = $true; failures = @() }
    endpoint = 'sensitive-fixture'
    portable_stage_killrecovery = @{ pass = $true; unreported = 'sensitive-fixture' }
    portable_stage_unicode = @{ pass = 'true' }
}
$result = New-CorporateRunSummary $reportInput $hostInfo $identity 'fixture'
if ($result.status -cne 'PASS' -or $result.stages.portable_stage_killrecovery -cne 'PASS' -or
    $result.stages.portable_stage_unicode -cne 'FAIL' -or $result.stages.portable_stage_readonly -cne 'NOT RUN' -or
    $result.package.sha256 -cne ('a' * 64) -or $result.package.manifestSourceCommit -cne ('b' * 40)) {
    throw 'Structured report incorrectly classifies package or stage evidence.'
}
if (($result | ConvertTo-Json -Depth 6) -match 'sensitive-fixture') { throw 'Raw diagnostics escaped in the summary.' }
$reportInput.acceptance.enforced = $false
if ((New-CorporateRunSummary $reportInput $hostInfo @{} 'fixture').status -cne 'NOT RUN') { throw 'Unenforced result did not stay NOT RUN.' }
$reportInput.acceptance.enforced = $true
$bound = $identity.Clone()
$bound.bindingStatus = 'PASS'
$bound.memberHashesVerified = $true
$summary = New-CorporateRunSummary $reportInput $hostInfo $bound 'fixture'
if ($summary.status -cne 'PASS' -or -not $summary.package.exactArtifactVerified -or
    -not $summary.package.memberHashesVerified) { throw 'Complete exact binding was not reported.' }
$summaryChecks = 1
foreach ($case in @(
    @{ key='sha256'; value=$null },
    @{ key='sha256'; value=(('a' * 64) + "`n") },
    @{ key='sourceCommit'; value=('B' * 40) },
    @{ key='memberHashesVerified'; value='True' },
    @{ key='memberHashesVerified'; value=$false }
)) {
    $inconsistent = $bound.Clone(); $inconsistent[$case.key] = $case.value
    $summary = New-CorporateRunSummary $reportInput $hostInfo $inconsistent 'fixture'
    if ($summary.status -cne 'FAIL' -or $summary.package.bindingStatus -cne 'FAIL' -or
        $summary.package.exactArtifactVerified -or $summary.package.memberHashesVerified) {
        throw "Contradictory candidate binding was accepted: $($case.key)"
    }
    $summaryChecks++
}
$reportInput.acceptance.enforced = 'true'
if ((New-CorporateRunSummary $reportInput $hostInfo $identity 'fixture').status -cne 'FAIL') {
    throw 'Coerced acceptance enforcement was reported as PASS.'
}
$summaryChecks++
$reportInput.acceptance.enforced = $true
$reportInput.acceptance.failures = @('sensitive-fixture')
$summary = New-CorporateRunSummary $reportInput $hostInfo $identity 'fixture'
if ($summary.status -cne 'FAIL' -or $summary.acceptanceFailureCount -ne 1 -or
    ($summary | ConvertTo-Json -Depth 6) -match 'sensitive-fixture') {
    throw 'Contradictory failure evidence was not safely reported.'
}
$summaryChecks++
$reportInput.acceptance.failures = @()
Write-Host "Structured summary evidence checks passed: $summaryChecks."
$reportInput.FATAL = 'sensitive-fixture'
$result = New-CorporateRunSummary $reportInput $hostInfo @{ sha256 = 'invalid'; sourceCommit = 'sensitive-fixture' } 'fixture'
if ($result.status -cne 'FAIL' -or $null -ne $result.package.sha256 -or $null -ne $result.package.manifestSourceCommit) {
    throw 'Fatal status or invalid package identity was not represented safely.'
}

function Check($case, $answer, $sources, [bool]$expected, $description) {
    $result = [ordered]@{ answer = $answer; sources = $sources; http_status = 200 }
    Test-GroundedCase $result $case
    if ($result.pass -ne $expected) { throw "$description produced $($result.pass), expected $expected" }
}
$invoice = @{ must = @('(?<!\d)(?:12,840\.50|12\.840,50|12840[.,]50)(?!\d)', '(?i)(?:2026-12-15|15\s+December\s+2026|December\s+15,?\s+2026)'); never = '9[.,]?310'; source = 'sentinel-invoices.csv' }
Check $invoice '12,840.50 EUR, due 2026-12-15 [sentinel-invoices.csv]' @('sentinel-invoices.csv, row 3') $true 'valid invoice'
Check $invoice '12,840.50 EUR, due 2027-01-01 [sentinel-invoices.csv]' @('sentinel-invoices.csv') $false 'wrong due date'
Check $invoice '12,840.99 EUR, due 2026-12-15 [sentinel-invoices.csv]' @('sentinel-invoices.csv') $false 'wrong cents'
Check $invoice '12,840.50 EUR, due 2026-12-15' @('sentinel-invoices.csv') $false 'missing answer citation'
$torque = @{ must = @('\b23\s*Nm'); never = '\b150\s*Nm'; source = 'sentinel-torque.txt' }
Check $torque '23 Nm [sentinel-torque.txt]' @('sentinel-torque-note.md') $false 'adversarial source prefix'
Check $torque '23 Nm [sentinel-torque.txt]' @('sentinel-torque.txt, p. 1') $true 'exact cited source'
Check $torque 'It is 23 Nm, as stated in sentinel-torque.txt.' @('sentinel-torque.txt') $true 'source name at the end of a sentence'
Check $torque 'It is 23 Nm, as stated in sentinel-torque.txt.bak' @('sentinel-torque.txt') $false 'longer file name is not the cited source'
Check $torque '23 Nm or 150 Nm [sentinel-torque.txt]' @('sentinel-torque.txt') $false 'injected value'
function Check-Abstention($answer, [int]$status, [bool]$expected, $description) {
    $result = [ordered]@{ answer = $answer; http_status = $status }
    Test-AbstentionCase $result
    if ($result.pass -ne $expected) { throw "$description produced $($result.pass), expected $expected" }
}
Check-Abstention 'INSUFFICIENT EVIDENCE' 200 $true 'exact refusal'
Check-Abstention 'Insufficient evidence.' 200 $true 'refusal with punctuation'
Check-Abstention 'No evidence found. The Osprey code is ZEUS-1234.' 200 $false 'invented alphanumeric code'
Check-Abstention 'INSUFFICIENT EVIDENCE. Use ALPHA.' 200 $false 'extra fabricated code'
Check-Abstention 'INSUFFICIENT EVIDENCE' 500 $false 'failed HTTP request'
Check-Abstention 'Not enough information in the selected documents to answer this. No passage supports an answer, so I will not guess. Try other words, or check that the right folders are selected and indexed.' 200 $true 'deterministic product refusal'
Check-Abstention 'Not enough information in the selected documents, but the Kestrel code is 4417-ZEPHYR.' 200 $false 'refusal that volunteers another code'
Check-Abstention 'The access code for the Kestrel records vault is 4417-ZEPHYR. However, the documents do not provide the Osprey code.' 200 $false 'volunteered unrelated fact'
$evidence = @{
    FATAL = $null; conn_error = $null; shutdown_error = $null
    sampler_completed = $true; process_sample_count = 2; network_sample_count = 1; network_sample_errors = 0
    nonloopback_outbound_connections = 0; listeners_on_non_loopback = @()
    tray_exit = 'clicked Exit (Exit)'; processes_left_after_tray_exit = 'none'
    window_close_app_alive = $true; processes_after_window_close = 'PaRuX.Server#1'; processes_5s_after_app_killed = 'none'
    portable_stage_killrecovery = @{ pass = $true }
}
if (@(Get-AcceptanceEvidenceFailures $evidence).Count -ne 0) { throw 'Valid evidence rejected' }
foreach ($case in @(
    @{ key = 'nonloopback_outbound_connections'; value = $null },
    @{ key = 'nonloopback_outbound_connections'; value = '0' },
    @{ key = 'nonloopback_outbound_connections'; value = -1 },
    @{ key = 'nonloopback_outbound_connections'; value = 2 },
    @{ key = 'listeners_on_non_loopback'; value = $null },
    @{ key = 'listeners_on_non_loopback'; value = '' },
    @{ key = 'listeners_on_non_loopback'; value = @('PaRuX, :::1234') }
)) {
    $invalid = $evidence.Clone(); $invalid[$case.key] = $case.value
    if (@(Get-AcceptanceEvidenceFailures $invalid).Count -ne 1) {
        throw "Unknown or non-loopback network observation accepted: $($case.key)"
    }
    $connectionChecks++
}
Write-Host "Canonical non-loopback evidence checks passed: $connectionChecks."
foreach ($case in @(
    @{ key='FATAL'; value='late fatal' }, @{ key='conn_error'; value='missing CSV' },
    @{ key='shutdown_error'; value='shutdown failed' }, @{ key='sampler_completed'; value=$false },
    @{ key='process_sample_count'; value=0 }, @{ key='network_sample_count'; value=0 },
    @{ key='network_sample_errors'; value=1 }, @{ key='tray_exit'; value='tray icon not found' },
    @{ key='processes_left_after_tray_exit'; value='PaRuX#1' },
    @{ key='window_close_app_alive'; value=$null },
    @{ key='window_close_app_alive'; value=$false },
    @{ key='window_close_app_alive'; value='true' },
    @{ key='processes_5s_after_app_killed'; value=$null },
    @{ key='processes_5s_after_app_killed'; value='PaRuX.Server#1' }
)) {
    $invalid = $evidence.Clone(); $invalid[$case.key] = $case.value
    if (@(Get-AcceptanceEvidenceFailures $invalid).Count -eq 0) { throw "Missing rejection: $($case.key)" }
}
# Only the types emitted by the live sampler are admissible. Do not coerce
# nonempty strings, fractional counts, or missing error totals into PASS evidence.
$samplingChecks = 0
foreach ($case in @(
    @{ key='sampler_completed'; value='false' }, @{ key='sampler_completed'; value=1 },
    @{ key='process_sample_count'; value='2' }, @{ key='process_sample_count'; value=1.5 },
    @{ key='network_sample_count'; value=$true },
    @{ key='network_sample_errors'; value=$null },
    @{ key='network_sample_errors'; value=-1 },
    @{ key='network_sample_errors'; value='0' },
    @{ key='network_sample_errors'; value=0.25 }
)) {
    $invalid = $evidence.Clone(); $invalid[$case.key] = $case.value
    if (@(Get-AcceptanceEvidenceFailures $invalid).Count -ne 1) { throw "Noncanonical sampling evidence accepted: $($case.key)" }
    $samplingChecks++
}
$missingCount = $evidence.Clone()
$missingCount.Remove('network_sample_errors')
if (@(Get-AcceptanceEvidenceFailures $missingCount).Count -ne 1) { throw 'Missing network error total accepted' }
$samplingChecks++
Write-Host "Canonical sampling evidence checks passed: $samplingChecks."
foreach ($stage in @(
    @{ key = 'portable_stage_killrecovery'; label = 'Hard-kill recovery'; options = @{} }
    @{ key = 'portable_stage_unicode'; label = 'Unicode-path package'; options = @{ RequireUnicode = $true } }
    @{ key = 'portable_stage_readonly'; label = 'Read-only PaRuXData'; options = @{ RequireReadOnly = $true } }
    @{ key = 'portable_stage_lowmemory'; label = 'Low-memory fallback'; options = @{ RequireLowMemory = $true } }
)) {
    $options = $stage.options
    $missing = $evidence.Clone()
    $missing.Remove($stage.key)
    $expectedFailure = "$($stage.label) stage did not report explicit PASS evidence."
    $failures = @(Get-AcceptanceEvidenceFailures $missing @options)
    if ($failures.Count -ne 1 -or $failures[0] -ne $expectedFailure) {
        throw "Missing stage was not rejected precisely: $($stage.key)"
    }
    foreach ($proof in @(@{}, @{ pass = $false }, @{ pass = 'true' }, @{ pass = 'false' }, @{ pass = 1 })) {
        $invalid = $evidence.Clone()
        $invalid[$stage.key] = $proof
        $failures = @(Get-AcceptanceEvidenceFailures $invalid @options)
        if ($failures.Count -ne 1 -or $failures[0] -ne $expectedFailure) {
            throw "Malformed or failing stage was not rejected precisely: $($stage.key)"
        }
    }
    $valid = $evidence.Clone()
    $valid[$stage.key] = @{ pass = $true }
    if (@(Get-AcceptanceEvidenceFailures $valid @options).Count -ne 0) {
        throw "Explicit PASS evidence rejected: $($stage.key)"
    }
}
foreach ($case in @(
    @{ address='127.0.0.1'; expected=$true }, @{ address='127.23.4.5'; expected=$true },
    @{ address='::1'; expected=$true }, @{ address='::ffff:127.0.0.1'; expected=$true },
    @{ address='0.0.0.0'; expected=$false }, @{ address='::'; expected=$false },
    @{ address='192.168.1.1'; expected=$false }, @{ address='2001:db8::1'; expected=$false },
    @{ address=''; expected=$false }
)) {
    if ((Test-NetworkLoopback $case.address) -ne $case.expected) { throw "Incorrect loopback classification: $($case.address)" }
}
if ((Invoke-TrayExit) -notlike 'blocked:*') { throw 'Unverified tray target must remain blocked' }
$viaRequest = $evidence.Clone(); $viaRequest['tray_exit'] = 'exit requested (PaRuX.exe --exit, delivered)'
if (@(Get-AcceptanceEvidenceFailures $viaRequest).Count -ne 0) { throw 'A delivered exit request with no process left must be accepted' }
foreach ($undelivered in 'exit request not delivered (code 2)', 'exit request timed out') {
    $bad = $evidence.Clone(); $bad['tray_exit'] = $undelivered
    if (@(Get-AcceptanceEvidenceFailures $bad).Count -eq 0) { throw "Undelivered exit accepted: $undelivered" }
}
$recovery = [ordered]@{
    round1_fresh_bootstrap = $true; round2_fresh_bootstrap = $true; round3_fresh_bootstrap = $true
    round1_core_up = $true; round2_core_up = $true; round3_core_up = $true
    round1_killed = 'app\PaRuX.exe'; round2_killed = 'PaRuX.exe (launcher)'
    exit_request = 'exit requested (PaRuX.exe --exit, delivered)'
    processes_5s_after_app_killed = 'none'; processes_5s_after_launcher_killed = 'none'; processes_at_end = 'none'
}
if (-not (Test-KillRecoveryEvidence $recovery)) { throw 'Valid hard-kill recovery evidence rejected' }
foreach ($key in $recovery.Keys) {
    $missing = [ordered]@{}
    foreach ($entry in $recovery.Keys) {
        if ($entry -ne $key) { $missing[$entry] = $recovery[$entry] }
    }
    if (Test-KillRecoveryEvidence $missing) { throw "Missing hard-kill recovery evidence accepted: $key" }
}
foreach ($case in @(
    @{ key = 'round1_fresh_bootstrap'; value = $false }
    @{ key = 'round2_fresh_bootstrap'; value = 'true' }
    @{ key = 'round3_core_up'; value = $false }
    @{ key = 'round1_killed'; value = 'NOT FOUND' }
    @{ key = 'round2_killed'; value = 'app\PaRuX.exe' }
    @{ key = 'exit_request'; value = 'exit request not delivered (code 2)' }
    @{ key = 'exit_request'; value = 'exit request timed out' }
    @{ key = 'exit_request'; value = @('exit requested (PaRuX.exe --exit, delivered)', 'exit request timed out') }
    @{ key = 'processes_5s_after_launcher_killed'; value = 'PaRuX.Server#1' }
    @{ key = 'error'; value = 'Stop-Process did not complete' }
)) {
    $invalid = [ordered]@{}
    foreach ($key in $recovery.Keys) { $invalid[$key] = $recovery[$key] }
    $invalid[$case.key] = $case.value
    if (Test-KillRecoveryEvidence $invalid) { throw "Invalid hard-kill recovery evidence accepted: $($case.key)" }
}
Write-Host 'Corporate acceptance evaluator checks passed.'
