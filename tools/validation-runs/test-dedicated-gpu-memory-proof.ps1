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
    $start = [DateTimeOffset]::UtcNow.AddSeconds(-10)
    $finish = $start.AddSeconds(1)
    function Put([string]$Text, [DateTimeOffset]$Time) {
        [IO.File]::WriteAllText($report, $Text)
        [IO.File]::SetLastWriteTimeUtc($report, $Time.UtcDateTime)
    }
    function New-GpuLine([DateTimeOffset]$At, [long]$Capacity = 8GB, [long]$Budget = 8GB,
        [long]$Process = 0, [long]$System = 0, [string]$Vendor = 'amd') {
        # The actual native producer uses System.Text.Json and UTC DateTime,
        # not a local-time offset or strings for byte counts.
        $row = [ordered]@{
            vendor = $Vendor; SampledUtc = $At.UtcDateTime
            DedicatedBytes = $Capacity; BudgetBytes = $Budget
            CurrentUsageBytes = $Process; SystemDedicatedUsageBytes = $System
        }
        ConvertTo-Json -InputObject $row -Compress
    }
    $first = New-GpuLine $start.AddMilliseconds(200)
    $second = New-GpuLine $start.AddMilliseconds(325) -Budget 9GB -Process 128MB -System 256MB
    $rowText = "$first`n$second"
    $passed = @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results><UnitTestResult outcome="Passed" testName="$($amd.Method)" testId="01"><Output><StdOut>$rowText</StdOut></Output></UnitTestResult></Results>
  <TestDefinitions><UnitTest id="01"><TestMethod className="$class" name="$method" /></UnitTest></TestDefinitions>
  <ResultSummary outcome="Completed">
    <Counters total="1" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" notExecuted="0" />
  </ResultSummary>
</TestRun>
"@
    function Read-Proof([string]$Text, $ExpectedSpec = $amd) {
        Put $Text $start.AddMilliseconds(500)
        Read-PaRuXDedicatedGpuProof -Path $report -Spec $ExpectedSpec -InvocationStart $start -InvocationFinish $finish
    }
    $observed = Read-Proof $passed
    Check ($null -ne $observed -and $observed.Passed -eq 1 -and $observed.Digest -ceq (Get-FileHash -LiteralPath $report).Hash) 'exact fresh AMD proof and captured-byte digest'
    Check ($null -eq (Read-Proof $passed.Replace("<Output><StdOut>$rowText</StdOut></Output>", ''))) 'no captured rows'
    Check ($null -eq (Read-Proof $passed $intel)) 'AMD method/stream is not transferable'
    $intelTrx = $passed.Replace($amd.Method, $intel.Method).Replace("name=`"$method`"", 'name="Native_intel_dedicated_memory_is_observed_twice"')
    Check ($null -eq (Read-Proof $intelTrx $intel)) 'exact Intel method still cannot use AMD samples'
    Check ($null -ne (Read-Proof $intelTrx.Replace('"vendor":"amd"', '"vendor":"intel"') $intel)) 'exact Intel output can certify its own result'
    $header = $passed.Replace($rowText, "Output:`n$rowText`n")
    Check ($null -ne (Read-Proof $header)) 'bounded SDK heading and trailing newline remain valid'
    $cdata = $passed.Replace($rowText, '<![CDATA[' + $rowText + ']]>')
    Check ($null -ne (Read-Proof $cdata)) 'CDATA preserves literal output'
    $fullUse = New-GpuLine $start.AddMilliseconds(325) -Process 128MB -System 8GB
    Check ($null -ne (Read-Proof $passed.Replace($second, $fullUse))) 'measured exhaustion remains valid'
    $when = $start.AddMilliseconds(325)
    foreach ($case in @(
        @{ Label = 'only one capture'; Text = $passed.Replace($rowText, $first) }
        @{ Label = 'competing third capture'; Text = $passed.Replace($rowText, "$rowText`n$second") }
        @{ Label = 'nonmonotonic samples'; Text = $passed.Replace($rowText, "$second`n$first") }
        @{ Label = 'equal timestamps'; Text = $passed.Replace($second, $first) }
        @{ Label = 'old sample in fresh TRX'; Text = $passed.Replace($first, (New-GpuLine $start.AddMilliseconds(-1))) }
        @{ Label = 'future sample in fresh TRX'; Text = $passed.Replace($second, (New-GpuLine $finish.AddMilliseconds(1))) }
        @{ Label = 'UTC offset is not native DateTime wire'; Text = $passed.Replace('Z"', '+00:00"') }
        @{ Label = 'wrong native vendor'; Text = $passed.Replace($second, (New-GpuLine $when -Vendor intel)) }
        @{ Label = 'unknown counter'; Text = $passed.Replace('"SystemDedicatedUsageBytes":0', '"SystemDedicatedUsageBytes":null') }
        @{ Label = 'numeric string counter'; Text = $passed.Replace('"SystemDedicatedUsageBytes":0', '"SystemDedicatedUsageBytes":"0"') }
        @{ Label = 'duplicate counter'; Text = $passed.Replace('"SystemDedicatedUsageBytes":0', '"SystemDedicatedUsageBytes":1,"SystemDedicatedUsageBytes":0') }
        @{ Label = 'case alias counter'; Text = $passed.Replace('"CurrentUsageBytes":0', '"currentUsageBytes":0') }
        @{ Label = 'unrequested device identity'; Text = $passed.Replace('"vendor":"amd"', '"vendor":"amd","Luid":17') }
        @{ Label = 'no dedicated capacity'; Text = $passed.Replace($first, (New-GpuLine $start.AddMilliseconds(200) -Capacity 2GB)) }
        @{ Label = 'changed dedicated capacity'; Text = $passed.Replace($second, (New-GpuLine $when -Capacity 12GB)) }
        @{ Label = 'zero untrusted budget'; Text = $passed.Replace($second, (New-GpuLine $when -Budget 0)) }
        @{ Label = 'process without attributed system usage'; Text = $passed.Replace($second, (New-GpuLine $when -Process 128MB -System 0)) }
        @{ Label = 'system exceeds physical pool'; Text = $passed.Replace($second, (New-GpuLine $when -System 9GB)) }
        @{ Label = 'wrong stdout casing'; Text = $passed.Replace('StdOut', 'stdout') }
        @{ Label = 'output outside the selected result'; Text = $passed.Replace("<Output><StdOut>$rowText</StdOut></Output>", '').Replace('</Results>', "</Results><Output><StdOut>$rowText</StdOut></Output>") }
        @{ Label = 'markup inside stdout'; Text = $passed.Replace($first, "<Nested>$first</Nested>") }
        @{ Label = 'hidden error under pass'; Text = $passed.Replace('</Output>', '<ErrorInfo/><' + '/Output>') }
        @{ Label = 'duplicate capture node'; Text = $passed.Replace('</StdOut>', "</StdOut><StdOut>$rowText</StdOut>") }
        @{ Label = 'wrong display result'; Text = $passed.Replace("testName=`"$($amd.Method)`"", 'testName="unrelated"') }
        @{ Label = 'oversized stdout'; Text = $passed.Replace($rowText, ('x' * 9000)) }
    )) {
        Check ($null -eq (Read-Proof $case.Text)) $case.Label
    }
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
