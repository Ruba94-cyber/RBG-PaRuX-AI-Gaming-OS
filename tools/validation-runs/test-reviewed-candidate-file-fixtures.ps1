# Local fixture check only: does not call PaRuX or establish any native acceptance result.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'reviewed-candidate-file-fixtures.ps1')

function Check([bool]$Condition, [string]$Label) {
    if (-not $Condition) { throw "Reviewed candidate fixture failed: $Label" }
}

$fixtureResult = Invoke-PaRuXReviewedCandidateFileFixtures -Exercise {
    param($Fixture)
    $positive = [IO.FileInfo]::new($Fixture.ReviewedPath)
    $changed = [IO.FileInfo]::new($Fixture.ChangedPath)
    $positiveHash = (Get-FileHash -LiteralPath $Fixture.ReviewedPath -Algorithm SHA256).Hash
    $changedHash = (Get-FileHash -LiteralPath $Fixture.ChangedPath -Algorithm SHA256).Hash
    Check ($positiveHash -ieq $Fixture.ExpectedSha256) 'known reviewed digest'
    Check ($changedHash -ine $Fixture.ExpectedSha256) 'changed digest'
    Check ($positive.Name -ceq $changed.Name -and $positive.Length -eq $Fixture.ExpectedBytes -and
        $changed.Length -eq $Fixture.ExpectedBytes) 'same name and byte count'
    Check ($positive.LastWriteTimeUtc -eq $Fixture.ExpectedWriteTimeUtc -and
        $changed.LastWriteTimeUtc -eq $Fixture.ExpectedWriteTimeUtc) 'same exact UTC metadata'
    # This assertion is only a same-process FileStream fixture check, not a native
    # sharing/custody result or evidence about the user's filesystem.
    $read = $null
    $blocked = $false
    try { $read = [IO.File]::OpenRead($Fixture.HeldPath) }
    catch [IO.IOException] { $blocked = $true }
    finally { if ($null -ne $read) { $read.Dispose() } }
    Check $blocked 'writer remains open during callback'
    $Fixture
}
Check (-not (Test-Path -LiteralPath (Split-Path (Split-Path $fixtureResult.HeldPath)))) 'cleanup after success'

$trace = [Collections.Generic.List[string]]::new()
$threw = $false
try {
    Invoke-PaRuXReviewedCandidateFileFixtures -Exercise {
        param($Fixture)
        $trace.Add((Split-Path (Split-Path $Fixture.HeldPath)))
        throw 'synthetic callback refusal'
    }
} catch {
    Check ($_.Exception.Message -ceq 'synthetic callback refusal') 'original callback error'
    $threw = $true
}
Check ($threw -and $trace.Count -eq 1 -and -not (Test-Path -LiteralPath $trace[0])) 'cleanup after refusal'
Write-Output 'Reviewed candidate synthetic fixtures: 8 checks PASS. Route and native acceptance NOT RUN.'
