# Inert report/runner fixtures. Does not launch dotnet or a native probe.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
. (Join-Path $PSScriptRoot 'throttled-batch-proof.ps1')
. (Join-Path $PSScriptRoot 'dedicated-gpu-memory-proof.ps1')
$count = 0
function Check([bool]$Condition, [string]$Label) {
    if (-not $Condition) { throw "Dedicated GPU evidence fixture failed: $Label" }
    $script:count++
}
function Refuses([scriptblock]$Block) {
    try { $null = & $Block; return $false } catch { return $true }
}

$amd = Get-PaRuXDedicatedGpuSpec -Vendor AMD
$intel = Get-PaRuXDedicatedGpuSpec -Vendor Intel
$methods = @($amd.Method, $intel.Method)
$count = 0
Check ($amd.Vendor -ceq 'amd' -and $intel.Vendor -ceq 'intel') 'canonical vendor environment'
Check (Refuses { Get-PaRuXDedicatedGpuSpec -Vendor NVIDIA }) 'no unreviewed alternate vendor'
foreach ($spec in @($amd, $intel)) {
    $batches = @(Get-PaRuXDedicatedGpuBatch -Spec $spec -Names $methods)
    Check ($batches.Count -eq 1 -and $batches[0].Filter -ceq "FullyQualifiedName=$($spec.Method)") 'single exact vendor case'
    Check (Refuses { Get-PaRuXDedicatedGpuBatch -Spec $spec -Names @($spec.Method, $spec.Method) }) 'duplicate exact method'
    Check (Refuses { Get-PaRuXDedicatedGpuBatch -Spec $spec -Names @($spec.Method.ToUpperInvariant()) }) 'case alias not exact'
}
Check (Refuses { Get-PaRuXDedicatedGpuBatch -Spec $intel -Names @($amd.Method) }) 'missing selected vendor cannot pass'

$fixture = [IO.Directory]::CreateTempSubdirectory('parux-dedicated-gpu-proof-')
$report = Join-Path $fixture.FullName 'one.trx'
try {
    $class, $method = $amd.Method -split '\.(?=[^.]+$)'
    $passed = @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results><UnitTestResult outcome="Passed" testName="$($amd.Method)" testId="01" /></Results>
  <TestDefinitions><UnitTest id="01"><TestMethod className="$class" name="$method" /></UnitTest></TestDefinitions>
  <ResultSummary outcome="Completed">
    <Counters total="1" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" notExecuted="0" />
  </ResultSummary>
</TestRun>
"@
    $start = [DateTimeOffset]::UtcNow.AddSeconds(-10)
    $finish = $start.AddSeconds(1)
    function Put([string]$Text, [DateTimeOffset]$Time) {
        [IO.File]::WriteAllText($report, $Text)
        [IO.File]::SetLastWriteTimeUtc($report, $Time.UtcDateTime)
    }
    Put $passed $start.AddMilliseconds(500)
    $observed = Read-PaRuXDedicatedGpuProof -Path $report -Spec $amd -InvocationStart $start -InvocationFinish $finish
    Check ($null -ne $observed -and $observed.Passed -eq 1 -and $observed.Digest -cmatch '^[A-F0-9]{64}$') 'exact fresh AMD one-case proof'
    Check ($null -eq (Read-PaRuXDedicatedGpuProof -Path $report -Spec $intel -InvocationStart $start -InvocationFinish $finish)) 'vendor result is not transferable'
    foreach ($outside in @($start.AddMilliseconds(-500), $finish.AddMilliseconds(500))) {
        Put $passed $outside
        Check ($null -eq (Read-PaRuXDedicatedGpuProof -Path $report -Spec $amd -InvocationStart $start -InvocationFinish $finish)) 'old/future proof refused'
    }
    Put ($passed.Replace('outcome="Passed"', 'outcome="NotExecuted"').
        Replace('executed="1" passed="1"', 'executed="0" passed="0"').Replace('notExecuted="0"', 'notExecuted="1"')) $start.AddMilliseconds(500)
    Check ($null -eq (Read-PaRuXDedicatedGpuProof -Path $report -Spec $amd -InvocationStart $start -InvocationFinish $finish)) 'skip cannot certify physical memory'
    [IO.File]::Delete($report)
    Check ($null -eq (Read-PaRuXDedicatedGpuProof -Path $report -Spec $amd -InvocationStart $start -InvocationFinish $finish)) 'missing proof refused'
} finally {
    [IO.File]::Delete($report)
    $fixture.Delete($false)
}

$tokens = $errors = $null
$path = Join-Path $PSScriptRoot 'run-server-tests-throttled.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
Check ($errors.Count -eq 0) 'runner parses'
$guard = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.IfStatementAst] -and
    $node.Extent.Text.Contains("throw 'Select only one opt-in throttled lane.'") }, $true)
$selected = $guard.Clauses[0].Item1.Extent.Text
foreach ($case in @(@($false, '', '', $false), @($true, '', '', $false), @($false, 'Legacy', '', $false),
    @($false, '', 'AMD', $false), @($true, 'Legacy', '', $true), @($true, '', 'Intel', $true),
    @($false, 'Legacy', 'AMD', $true))) {
    $CorporateNamedSynthetic, $SemanticIndex50k, $DedicatedGpuMemory, $expected = $case
    Check ((& ([scriptblock]::Create($selected))) -eq $expected) 'existing and mutually exclusive new lane switches'
}
$text = $ast.Extent.Text
Check ($text.Contains('-not $CorporateNamedSynthetic -and -not $DedicatedGpuMemory -and') -and
    $text.Contains('dedicated-gpu-memory/$($gpuSpec.Vendor)-') -and
    $text.Contains('[Environment]::SetEnvironmentVariable($script:PaRuXDedicatedGpuVariable, $previousDedicatedGpuEnvironment)')) 'fresh directory, no reuse, restore ambient variable'
"PASS: dedicated GPU runner batch, fresh no-skip TRX and existing lane isolation ($count checks)."
