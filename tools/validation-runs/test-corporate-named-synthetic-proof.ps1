# Portable evidence fixtures only; never runs a native acceptance case.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')
. (Join-Path $PSScriptRoot 'throttled-batch-proof.ps1')
. (Join-Path $PSScriptRoot 'corporate-named-synthetic-proof.ps1')
function Check([bool]$Condition, [string]$Label) {
    if (-not $Condition) { throw "Corporate synthetic evidence fixture failed: $Label" }
}
$class = 'PaRuX.Server.Tests.CorporateNamedAccountReviewTests'
$method = 'NativeSyntheticProtectedInstallUsesDpapiAndRefusesWrongOwnerOrSharedAcl'
$lifecycle = "$class.NativeSyntheticNamedAccountLifecycleUsesReviewedRoutesAcrossCoreRestart"
$starter = "$class.NativeSyntheticNamedOperatorChecksOnlyConfiguredOfflineChatStarter"
$names = @("$class.$method", $lifecycle, "$class.NativeSyntheticNamedOperatorChecksHeldMiniLmAssetAndRevocationRefuses", $starter,
    "$class.NativeSyntheticHeldMiniLmProbeRefusesOfflineAttributedFile", "$class.NativeSyntheticHeldMiniLmProbeRefusesLeafAndAncestorReparse")
$allFeatures = [pscustomobject]@{ Offline = $true; Reparse = $true }
$ready = @(Get-PaRuXCorporateNamedSyntheticBatches -Names $names -Features $allFeatures)
$blocked = @(Get-PaRuXCorporateNamedSyntheticBatches -Names $names[0..3] -Features ([pscustomobject]@{ Offline = $false; Reparse = $false }))
Check ($ready.Count -eq 6 -and @($ready | Where-Object Blocked).Count -eq 0) 'six closed native methods'
Check (@($ready | Where-Object { $_.Filter -cne "FullyQualifiedName=$($_.Methods[0])" -or $_.Expected -ne 1 }).Count -eq 0) 'each batch selects one exact method'
Check ($blocked.Count -eq 6 -and @($blocked | Where-Object Blocked).Count -eq 2) 'unsupported filesystem features are blocked, not passed'
$refused = $false
try { $null = Get-PaRuXCorporateNamedSyntheticBatches -Names $names[0..4] -Features $allFeatures } catch { $refused = $true }
Check $refused 'missing available required case rejected'
Check (@($ready | Where-Object { $_.Name -ceq 'corporate-native-lifecycle' -and $_.Methods[0] -ceq $lifecycle -and -not $_.Blocked }).Count -eq 1) 'exact lifecycle case required'
$refused = $false
try { $null = Get-PaRuXCorporateNamedSyntheticBatches -Names @($names | Where-Object { $_ -cne $lifecycle }) -Features $allFeatures } catch { $refused = $true }
Check $refused 'missing native lifecycle method cannot earn proof'
Check (@($ready | Where-Object { $_.Name -ceq 'corporate-native-chat-starter' -and $_.Methods[0] -ceq $starter -and -not $_.Blocked }).Count -eq 1) 'exact Chat starter case required'
$refused = $false
try { $null = Get-PaRuXCorporateNamedSyntheticBatches -Names @($names | Where-Object { $_ -cne $starter }) -Features $allFeatures } catch { $refused = $true }
Check $refused 'missing native Chat starter method cannot earn proof'
$fixture = [IO.Directory]::CreateTempSubdirectory('parux-corporate-synthetic-proof-fixture-')
$report = Join-Path $fixture.FullName 'one.trx'
try {
    $passed = @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results><UnitTestResult outcome="Passed" testName="$class.$method" testId="01" /></Results>
  <TestDefinitions><UnitTest id="01"><TestMethod className="$class" name="$method" /></UnitTest></TestDefinitions>
  <ResultSummary outcome="Completed">
    <Counters total="1" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" notExecuted="0" />
  </ResultSummary>
</TestRun>
"@
    Set-Content -LiteralPath $report -Value $passed -Encoding utf8
    Check ($null -ne (Read-PaRuXCorporateNamedSyntheticProof -Path $report -Batch $ready[0])) 'exact pass row'
    Check ($null -eq (Read-PaRuXCorporateNamedSyntheticProof -Path $report -Batch $ready[1])) 'other case cannot certify this batch'
    Check ($null -eq (Read-PaRuXCorporateNamedSyntheticProof -Path $report -Batch $blocked[5])) 'blocked fixture cannot certify'
    Set-Content -LiteralPath $report -Value ($passed.Replace('outcome="Passed"', 'outcome="NotExecuted"').
        Replace('executed="1" passed="1"', 'executed="0" passed="0"').Replace('notExecuted="0"', 'notExecuted="1"')) -Encoding utf8
    Check ($null -eq (Read-PaRuXCorporateNamedSyntheticProof -Path $report -Batch $ready[0])) 'skipped test cannot certify'
} finally {
    [IO.File]::Delete($report)
    $fixture.Delete($false)
}
'PASS: Corporate synthetic batch selection and exact no-skip TRX proof fixtures (12 checks).'
