#Requires -Version 7.0
# Runs the server xUnit suite in small batches with limited CPU, for PCs that freeze or power off under a full parallel run.
# Progress and a resource heartbeat are written to disk continuously, so after a hard power-off the log names the batch that
# was running. Only a clean checkout may reuse successful batch markers at the same full commit.
#   pwsh -NoProfile -File tools/validation-runs/run-server-tests-throttled.ps1 [-Cores 4] [-Threads 2] [-PauseSeconds 20]
#   pwsh -NoProfile -File tools/validation-runs/run-server-tests-throttled.ps1 -Configuration Release -SemanticIndex50k JavaScript
#   pwsh -NoProfile -File tools/validation-runs/run-server-tests-throttled.ps1 -Configuration Release -CorporateNamedSynthetic
#   pwsh -NoProfile -File tools/validation-runs/run-server-tests-throttled.ps1 -Configuration Release -DedicatedGpuMemory AMD
# The dedicated GPU lane uses existing restored dependencies; choose AMD or Intel based on your installed discrete hardware.
# A 50k run is opt-in, measures synthetic indexing only, and runs one cohort on the shared throttled slot.
# TypeScript and MixedAst use explicitly selected local parser prerequisites.
# Add -SemanticIndexPreflightOnly to those Release lanes to review prerequisites without build, parser or test execution.
# Every fresh receipt stays under .ai/artifacts/semantic-index-50k and is not a release gate.
[CmdletBinding()]
param(
    [ValidateRange(1, 64)][int]$Cores = 4,
    [ValidateRange(1, 16)][int]$Threads = 2,
    [ValidateRange(0, 600)][int]$PauseSeconds = 20,
    [ValidateRange(0.5, 64)][double]$MinFreeRamGiB = 4,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [switch]$Restart,
    [ValidateSet('Legacy', 'JavaScript', 'TypeScript', 'MixedAst')][string]$SemanticIndex50k,
    [switch]$SemanticIndexPreflightOnly,
    [switch]$CorporateNamedSynthetic,
    [ValidateSet('AMD', 'Intel')][string]$DedicatedGpuMemory,
    [ValidatePattern('^[0-9a-f]{32}$')][string]$InvocationId
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
. (Join-Path $PSScriptRoot 'throttled-test-scope.ps1')
. (Join-Path $PSScriptRoot 'throttled-batch-proof.ps1')
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
. (Join-Path $PSScriptRoot 'semantic-index-benchmark-proof.ps1')
. (Join-Path $PSScriptRoot 'corporate-named-synthetic-proof.ps1')
. (Join-Path $PSScriptRoot 'dedicated-gpu-memory-proof.ps1')
Assert-PaRuXNativeWindowsAmd64
if (@($CorporateNamedSynthetic, $SemanticIndex50k, $DedicatedGpuMemory | Where-Object { $_ }).Count -gt 1) {
    throw 'Select only one opt-in throttled lane.'
}
$needsParserPreflight = $SemanticIndex50k -in @('TypeScript', 'MixedAst')
if ($SemanticIndexPreflightOnly -and (!$needsParserPreflight -or $Restart -or $InvocationId)) {
    throw 'Select only a TypeScript or MixedAst Release benchmark for read-only parser preflight.'
}
$benchmark = if ($SemanticIndex50k) { Get-PaRuXSemanticBenchmarkSpec -Cohort $SemanticIndex50k }
$parserPrerequisites = $null
$earlyBenchmarkSource = $null
if ($needsParserPreflight) {
    if ($Configuration -cne 'Release') { throw 'The 50k benchmark requires Release configuration.' }
    $previewRepo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
    $earlyBenchmarkSource = Get-PaRuXThrottledSource -Repo $previewRepo -NoOptionalLocks
    if (!$earlyBenchmarkSource.Clean) { throw 'Run the 50k benchmark from a clean checkout.' }
    . (Join-Path $previewRepo 'scripts/pre-signing-receipt.ps1')
    . (Join-Path $PSScriptRoot 'semantic-index-parser-prerequisites.ps1')
    $parserPrerequisites = @(Get-PaRuXSemanticParserPrerequisites $benchmark)
    if ($SemanticIndexPreflightOnly) {
        [pscustomobject]@{
            status = 'LOCAL_PARSER_FILES_OBSERVED'; cohort = $benchmark.Name; sourceCommit = $earlyBenchmarkSource.Commit
            requiredFilesObserved = $parserPrerequisites.Count
            parserExecution = 'NOT RUN'; benchmark = 'NOT RUN'; nativeHardwareAcceptance = 'NOT RUN'
        } | ConvertTo-Json
        return
    }
}

# All configurations and checkouts in this Windows instance share one slot.
$runGate = Enter-PaRuXThrottledRun -Name 'Global\PaRuX.ServerThrottled.Validation.v1'
$previousBenchmarkEnvironment = @{}
$previousCorporateEnvironment = @{}
$previousDedicatedGpuEnvironment = [Environment]::GetEnvironmentVariable($script:PaRuXDedicatedGpuVariable)
try {
# Inherited opt-in is never authority for a native run through this runner.
[Environment]::SetEnvironmentVariable($script:PaRuXDedicatedGpuVariable, $null)
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$project = Join-Path $repo 'tests\PaRuX.Server.Tests\PaRuX.Server.Tests.csproj'
$source = Get-PaRuXThrottledSource -Repo $repo
if ($needsParserPreflight) {
    if (!$source.Clean -or $source.Commit -cne $earlyBenchmarkSource.Commit) {
        throw 'BLOCKED: the source changed after parser preflight.'
    }
    Assert-PaRuXSemanticParserPrerequisitesUnchanged $benchmark $parserPrerequisites
}
if ($null -ne $benchmark) {
    if (-not $source.Clean) { throw 'Run the 50k benchmark from a clean checkout.' }
    if ($Configuration -cne 'Release') { throw 'The 50k benchmark requires Release configuration.' }
    $Cores = [Math]::Min(2, $Cores)
    $Threads = 1
    foreach ($variable in @('PARUX_BENCH_50K', 'PARUX_BENCH_50K_JS', 'PARUX_BENCH_50K_TS', 'PARUX_BENCH_50K_MIXED_AST')) {
        $previousBenchmarkEnvironment[$variable] = [Environment]::GetEnvironmentVariable($variable)
        $value = if ($variable -ceq $benchmark.Environment) { '1' } else { $null }
        [Environment]::SetEnvironmentVariable($variable, $value)
    }
    $out = Join-Path $repo (".ai/artifacts/semantic-index-50k/$($benchmark.Name)-" + [Guid]::NewGuid().ToString('N'))
} elseif ($CorporateNamedSynthetic) {
    if (-not $source.Clean) { throw 'Run Corporate synthetic acceptance from a clean checkout.' }
    if ($Configuration -cne 'Release') { throw 'Corporate synthetic acceptance requires Release configuration.' }
    $Cores = [Math]::Min(2, $Cores)
    $Threads = 1
    $out = Join-Path $repo (".ai/artifacts/corporate-named-synthetic/" + [Guid]::NewGuid().ToString('N'))
} elseif ($DedicatedGpuMemory) {
    if (-not $source.Clean) { throw 'Dedicated GPU memory acceptance requires a clean checkout.' }
    if ($Configuration -cne 'Release') { throw 'Dedicated GPU memory acceptance requires Release configuration.' }
    $Cores = [Math]::Min(2, $Cores)
    $Threads = 1
    $gpuSpec = Get-PaRuXDedicatedGpuSpec -Vendor $DedicatedGpuMemory
    $out = Join-Path $repo (".ai/artifacts/dedicated-gpu-memory/$($gpuSpec.Vendor)-" + [Guid]::NewGuid().ToString('N'))
} else {
    $out = Join-Path $repo (Get-PaRuXThrottleOutputPath -Source $source -Configuration $Configuration)
}
$corporateVariables = @('PARUX_CORPORATE_NAMED_SYNTHETIC', 'PARUX_CORPORATE_NAMED_OFFLINE_FIXTURE', 'PARUX_CORPORATE_NAMED_REPARSE_FIXTURE')
foreach ($variable in $corporateVariables) {
    $previousCorporateEnvironment[$variable] = [Environment]::GetEnvironmentVariable($variable)
    [Environment]::SetEnvironmentVariable($variable, $null)
}
# Keep these arrays: a one-item "if" result unrolls to a string, and splatting a string passes it letter by letter.
$platformProperties = @(if ($Configuration -eq 'Release') { '-p:Platform=x64' })
$restoreArgs = @(if ($CorporateNamedSynthetic -or $DedicatedGpuMemory) { '--no-restore' })
if ($CorporateNamedSynthetic -or $DedicatedGpuMemory) {
    foreach ($variable in @('DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE')) {
        $previousCorporateEnvironment[$variable] = [Environment]::GetEnvironmentVariable($variable)
    }
    [Environment]::SetEnvironmentVariable('DOTNET_CLI_TELEMETRY_OPTOUT', '1')
    [Environment]::SetEnvironmentVariable('DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE', 'true')
}
New-Item -ItemType Directory -Force $out | Out-Null
$log = Join-Path $out 'progress.log'
$summaryPath = Join-Path $out 'throttled-summary.json'
$runSummary = [ordered]@{
    schemaVersion = 1; kind = 'server-throttled-diagnostic'; sourceCommit = $source.Commit; cleanSource = $source.Clean
    startedUtc = [DateTime]::UtcNow.ToString('o'); updatedUtc = $null; completedUtc = $null
    status = 'IN_PROGRESS'; stage = 'cpu-preflight'; batches = @()
    nativeHardwareAcceptance = 'NOT RUN'
}
# Correlation only; the child never bypasses the shared admission gate.
if ($InvocationId) { $runSummary.invocationId = $InvocationId }
if ($null -ne $benchmark) {
    # A benchmark receipt cannot masquerade as a full-suite or native acceptance summary.
    $runSummary.kind = 'semantic-index-50k-diagnostic'
    $runSummary.benchmark = [ordered]@{ cohort = $benchmark.Name; method = $benchmark.Method; evidenceDiagnostic = 'NOT_RUN'; reportSha256 = $null; metrics = $null }
}
if ($CorporateNamedSynthetic) {
    $runSummary.kind = 'corporate-named-synthetic-acceptance'
    $runSummary.corporateNamedSynthetic = [ordered]@{ status = 'NOT RUN'; offlineFixture = $null; reparseFixture = $null }
}
if ($DedicatedGpuMemory) {
    $runSummary.kind = 'dedicated-gpu-memory-acceptance'
    $runSummary.dedicatedGpuMemory = [ordered]@{ vendor = $gpuSpec.Vendor; status = 'NOT RUN'; trxSha256 = $null }
}
function Save-RunSummary([string]$Status, [string]$Stage) {
    $now = [DateTime]::UtcNow.ToString('o')
    $runSummary.status = $Status
    if ($CorporateNamedSynthetic) { $runSummary.corporateNamedSynthetic.status = $Status }
    if ($DedicatedGpuMemory) {
        $runSummary.dedicatedGpuMemory.status = $Status
        if ($Status -ceq 'PASS') { $runSummary.nativeHardwareAcceptance = 'SCOPED DEDICATED GPU MEMORY PASS' }
    }
    $runSummary.stage = $Stage
    $runSummary.updatedUtc = $now
    $runSummary.completedUtc = if ($Status -ne 'IN_PROGRESS') { $now } else { $null }
    Write-PaRuXThrottledSummary -Path $summaryPath -Summary $runSummary
}
function Assert-RunSource([string]$Stage) {
    try { Assert-PaRuXThrottledSourceUnchanged -Repo $repo -Expected $source }
    catch {
        Save-RunSummary 'FAIL' $Stage
        throw
    }
}
function Set-BatchResult($Row, $Proof, [bool]$Reused) {
    $Row.status = if ($Proof.Skipped -gt 0) { 'PASS_WITH_SKIPS' } else { 'PASS' }
    $Row.reused = $Reused
    $Row.passed = $Proof.Passed
    $Row.skipped = $Proof.Skipped
    $Row.total = $Proof.Total
}
Save-RunSummary 'IN_PROGRESS' 'cpu-preflight'
Write-Host "[PaRuX local validation] Diagnostic summary: $summaryPath"
function Write-Progressline([string]$text) { Add-Content -LiteralPath $log -Value ("{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $text) }
function Test-FreeMemory {
    $free = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
    if ($free -ge $MinFreeRamGiB) { return $true }
    Write-Progressline "STOP low memory ($([Math]::Round($free,1)) GiB free)"
    return $false
}

# Use only CPUs the current process is already allowed to run on. Keep
# thread/build limits inside that budget, even when -Cores is one.
try {
    $self = Get-Process -Id $PID
    $logical = [Environment]::ProcessorCount
    $cpu = Select-PaRuXThrottledCpuMask -AllowedMask ($self.ProcessorAffinity.ToInt64()) -Cores ([Math]::Min($Cores, $logical))
    $self.ProcessorAffinity = [IntPtr]$cpu.Mask
    $self.PriorityClass = 'BelowNormal'
} catch {
    Save-RunSummary 'FAIL' 'cpu-preflight'
    throw
}
$use = $cpu.Count
$threadsUsed = [Math]::Min($Threads, $use)
$buildNodes = [Math]::Min(2, $use)
$env:DOTNET_PROCESSOR_COUNT = "$use"
if ($null -ne $benchmark) {
    $runSummary.benchmark.cpuLimit = $use
    $runSummary.benchmark.testThreads = 1
}
Write-Progressline "START head=$($source.Commit) cores=$use/$logical threads=$threadsUsed pause=${PauseSeconds}s dirty=$(-not $source.Clean)"
if (-not (Test-FreeMemory)) { Save-RunSummary 'BLOCKED' 'build-memory'; exit 3 }
if ($null -ne $benchmark) {
    try {
        # The corpus and both databases are created under the test host's temp root.
        $tempRoot = [IO.Path]::GetPathRoot([IO.Path]::GetTempPath())
        if (-not $tempRoot -or ([IO.DriveInfo]::new($tempRoot)).AvailableFreeSpace -lt 4GB) {
            throw 'The benchmark requires at least 4 GiB free on the temporary-files volume.'
        }
    } catch {
        Save-RunSummary 'BLOCKED' 'benchmark-temp-space'
        throw
    }
}
if ($CorporateNamedSynthetic) {
    Save-RunSummary 'IN_PROGRESS' 'corporate-synthetic-preflight'
    try {
        $corporateFeatures = Get-PaRuXCorporateNamedSyntheticFeatures
    } catch {
        Save-RunSummary 'BLOCKED' 'corporate-synthetic-preflight'
        Write-Host 'BLOCKED: a non-elevated native Windows x64 process and ordinary local NTFS temp are required.'
        exit 3
    }
    $runSummary.corporateNamedSynthetic.offlineFixture = [bool]$corporateFeatures.Offline
    $runSummary.corporateNamedSynthetic.reparseFixture = [bool]$corporateFeatures.Reparse
    [Environment]::SetEnvironmentVariable($corporateVariables[0], '1')
    if ($corporateFeatures.Offline) { [Environment]::SetEnvironmentVariable($corporateVariables[1], '1') }
    if ($corporateFeatures.Reparse) { [Environment]::SetEnvironmentVariable($corporateVariables[2], '1') }
}
Save-RunSummary 'IN_PROGRESS' 'build'

dotnet build $project -c $Configuration @platformProperties @restoreArgs --nologo -v q "-m:$buildNodes" /p:UseSharedCompilation=false | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Progressline 'BUILD FAILED'; Save-RunSummary 'FAIL' 'build'; exit 1 }
Assert-RunSource $runSummary.stage

# Use VSTest's machine-readable FQNs, not localized display names or
# a precomputed list of letters. A zero-match execution cannot earn a pass.
Save-RunSummary 'IN_PROGRESS' 'discovery'
$target = @(dotnet msbuild $project -nologo "-p:Configuration=$Configuration" @platformProperties -getProperty:TargetPath)
if ($LASTEXITCODE -ne 0 -or $target.Count -ne 1 -or -not [IO.Path]::IsPathFullyQualified($target[0]) -or
    -not (Test-Path -LiteralPath $target[0] -PathType Leaf)) { Save-RunSummary 'FAIL' 'discovery'; throw 'Could not identify the built test assembly.' }
$inventory = Join-Path $out ("discovery-" + [Guid]::NewGuid().ToString('N') + '.txt')
try {
    if ($DedicatedGpuMemory) { [Environment]::SetEnvironmentVariable($script:PaRuXDedicatedGpuVariable, $gpuSpec.Vendor) }
    dotnet vstest $target[0] /ListFullyQualifiedTests "/ListTestsTargetPath:$inventory" *> (Join-Path $out 'discovery.log')
    $discoveryCode = $LASTEXITCODE
    if ($DedicatedGpuMemory) { [Environment]::SetEnvironmentVariable($script:PaRuXDedicatedGpuVariable, $null) }
    if ($discoveryCode -ne 0) { throw 'Fully qualified test discovery failed.' }
    $info = Get-Item -LiteralPath $inventory -ErrorAction Stop
    if ($info.Length -lt 1 -or $info.Length -gt 16MB) { throw 'Invalid test discovery inventory size.' }
    $names = [IO.File]::ReadAllLines($inventory)
    $batches = @(if ($null -ne $benchmark) {
        Get-PaRuXSemanticBenchmarkBatch -Spec $benchmark -Discovered $names
    } elseif ($CorporateNamedSynthetic) {
        Get-PaRuXCorporateNamedSyntheticBatches -Names $names -Features $corporateFeatures
    } elseif ($DedicatedGpuMemory) {
        Get-PaRuXDedicatedGpuBatch -Spec $gpuSpec -Names $names
    } else { Get-PaRuXThrottledBatches -Names $names })
    $distinct = ($batches | Measure-Object Expected -Sum).Sum
    Write-Progressline "DISCOVERED distinctMethods=$distinct nonEmptyBatches=$($batches.Count)"
    $rows = @{}
    $runSummary.batches = @(foreach ($batch in $batches) {
        $row = [ordered]@{ name = $batch.Name; expectedMethods = $batch.Expected; status = 'NOT RUN'
            reused = $false; passed = $null; skipped = $null; total = $null }
        if ($CorporateNamedSynthetic) { $row.trxSha256 = $null }
        $rows[$batch.Name] = $row
        $row
    })
    Save-RunSummary 'IN_PROGRESS' 'results'
} catch {
    Save-RunSummary 'FAIL' 'discovery'
    throw
} finally {
    if ([IO.File]::Exists($inventory)) { [IO.File]::Delete($inventory) }
}
Assert-RunSource $runSummary.stage

$heartbeat = Start-ThreadJob -ArgumentList $log, (Join-Path $out 'current-batch.txt') -ScriptBlock {
    param($log, $current)
    while ($true) {
        $os = Get-CimInstance Win32_OperatingSystem
        $cpu = (Get-CimInstance Win32_Processor | Measure-Object LoadPercentage -Average).Average
        $batch = if (Test-Path $current) { Get-Content $current -Raw } else { '-' }
        Add-Content -LiteralPath $log -Value ("{0:HH:mm:ss}   hb batch={1} freeRamGiB={2:N1} cpu={3}%" -f (Get-Date), $batch.Trim(), ($os.FreePhysicalMemory / 1MB), $cpu)
        Start-Sleep -Seconds 10
    }
}

$failed = @()
try {
    foreach ($batch in $batches) {
        $done = Join-Path $out "$($batch.Name).passed.json"
        $report = Join-Path $out "$($batch.Name).trx"
        $row = $rows[$batch.Name]
        $reusedProof = $null
        Assert-RunSource $runSummary.stage
        if ($CorporateNamedSynthetic -and $batch.Blocked) {
            $row.status = 'BLOCKED'
            Write-Progressline "BATCH $($batch.Name) BLOCKED: existing $($batch.Feature) fixture policy or filesystem support unavailable."
            Save-RunSummary 'IN_PROGRESS' 'results'
            continue
        }
        if ($null -eq $benchmark -and $source.Clean -and -not $Restart -and
            -not $CorporateNamedSynthetic -and -not $DedicatedGpuMemory -and
            (Test-PaRuXThrottledCheckpoint -Marker $done -Report $report -Commit $source.Commit -Batch $batch -Proof ([ref]$reusedProof))) {
            Write-Progressline "BATCH $($batch.Name) reuse verified TRX"
            Set-BatchResult $row $reusedProof $true
            Save-RunSummary 'IN_PROGRESS' 'results'
            continue
        }
        if (-not (Test-FreeMemory)) { Save-RunSummary 'BLOCKED' 'batch-memory'; exit 3 }
        if ($needsParserPreflight) {
            try { Assert-PaRuXSemanticParserPrerequisitesUnchanged $benchmark $parserPrerequisites }
            catch {
                Save-RunSummary 'BLOCKED' 'benchmark-parser-prerequisites'
                Write-Host $_.Exception.Message
                exit 3
            }
        }
        foreach ($old in @($done, $report)) {
            if (Test-Path -LiteralPath $old -PathType Leaf) { Remove-Item -LiteralPath $old }
        }
        Set-Content -LiteralPath (Join-Path $out 'current-batch.txt') -Value $batch.Name
        Write-Progressline "BATCH $($batch.Name) begin"
        $row.status = 'RUNNING'
        Save-RunSummary 'IN_PROGRESS' 'results'
        $result = Join-Path $out "$($batch.Name).log"
        $hangTimeout = if ($null -ne $benchmark) { '45m' } else { '8m' }
        $invocationStart = [DateTimeOffset]::UtcNow
        if ($DedicatedGpuMemory) { [Environment]::SetEnvironmentVariable($script:PaRuXDedicatedGpuVariable, $gpuSpec.Vendor) }
        dotnet test $project -c $Configuration @platformProperties @restoreArgs --no-build --nologo --filter $batch.Filter --blame-hang-timeout $hangTimeout --results-directory $out `
            --logger "trx;LogFileName=$($batch.Name).trx" -- "xUnit.MaxParallelThreads=$threadsUsed" *> $result
        $code = $LASTEXITCODE
        if ($DedicatedGpuMemory) { [Environment]::SetEnvironmentVariable($script:PaRuXDedicatedGpuVariable, $null) }
        $invocationFinish = [DateTimeOffset]::UtcNow
        $summary = (Select-String -LiteralPath $result -Pattern 'Superato!|Non superato!|Passed!|Failed!' | Select-Object -Last 1).Line
        Write-Progressline "BATCH $($batch.Name) exit=$code $summary"
        Assert-RunSource $runSummary.stage
        $benchmarkDiagnostic = if ($code -eq 0) { 'TRX_UNAVAILABLE' } else { 'TEST_PROCESS_NONZERO' }
        $proof = if ($code -eq 0) {
            if ($null -ne $benchmark) {
                Read-PaRuXSemanticBenchmarkProof -Path $report -Spec $benchmark -InvocationStart $invocationStart `
                    -InvocationFinish $invocationFinish -Diagnostic ([ref]$benchmarkDiagnostic)
            }
            elseif ($CorporateNamedSynthetic) { Read-PaRuXCorporateNamedSyntheticProof -Path $report -Batch $batch }
            elseif ($DedicatedGpuMemory) { Read-PaRuXDedicatedGpuProof -Path $report -Spec $gpuSpec -InvocationStart $invocationStart -InvocationFinish $invocationFinish }
            else { Read-PaRuXThrottledReport -Path $report -Expected $batch.Expected -RequiredMethods $batch.Methods }
        }
        if ($null -ne $benchmark) {
            $runSummary.benchmark.evidenceDiagnostic = $benchmarkDiagnostic
            Write-Progressline "BENCHMARK evidence=$benchmarkDiagnostic"
        }
        if ($null -eq $proof) {
            $failed += $batch.Name
            $row.status = 'FAIL'
            Write-Progressline "BATCH $($batch.Name) no passing TRX evidence"
        } else {
            Set-BatchResult $row $proof $false
            if ($CorporateNamedSynthetic) { $row.trxSha256 = $proof.Digest }
            Write-Progressline "BATCH $($batch.Name) verified passed=$($proof.Passed) skipped=$($proof.Skipped) total=$($proof.Total)"
            if ($null -ne $benchmark) {
                $runSummary.benchmark.reportSha256 = $proof.Digest
                $runSummary.benchmark.metrics = $proof.Metrics
            } elseif ($DedicatedGpuMemory) {
                $runSummary.dedicatedGpuMemory.trxSha256 = $proof.Digest
            } elseif ($source.Clean -and -not $CorporateNamedSynthetic) {
                Write-PaRuXThrottledCheckpoint -Marker $done -Commit $source.Commit -Batch $batch -Proof $proof
            }
        }
        Save-RunSummary 'IN_PROGRESS' 'results'
        if ($batch.Name -ne $batches[-1].Name) { Start-Sleep -Seconds $PauseSeconds }
    }
}
catch {
    Save-RunSummary 'FAIL' 'results'
    throw
}
finally {
    Stop-Job $heartbeat -ErrorAction SilentlyContinue
    Remove-Job $heartbeat -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $out 'current-batch.txt') -ErrorAction SilentlyContinue
}
Write-Progressline "END failedBatches=$($failed -join ',')"
if ($failed.Count) { Save-RunSummary 'FAIL' 'results'; exit 1 }
if ($CorporateNamedSynthetic -and @($runSummary.batches | Where-Object { $_.status -eq 'BLOCKED' }).Count -gt 0) {
    Save-RunSummary 'BLOCKED' 'results'
    exit 3
}
$finalStatus = if (@($runSummary.batches | Where-Object { $_.status -eq 'PASS_WITH_SKIPS' }).Count -gt 0) { 'PASS_WITH_SKIPS' } else { 'PASS' }
Save-RunSummary $finalStatus 'results'
} finally {
    try {
        [Environment]::SetEnvironmentVariable($script:PaRuXDedicatedGpuVariable, $previousDedicatedGpuEnvironment)
        foreach ($variable in $previousCorporateEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($variable, $previousCorporateEnvironment[$variable])
        }
        foreach ($variable in $previousBenchmarkEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($variable, $previousBenchmarkEnvironment[$variable])
        }
    } finally {
        try { $runGate.ReleaseMutex() }
        finally { $runGate.Dispose() }
    }
}
