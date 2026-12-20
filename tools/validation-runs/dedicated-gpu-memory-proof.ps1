# The only two native targets: the existing physical DXGI/PDH observations.
$script:PaRuXDedicatedGpuVariable = 'PARUX_TEST_DEDICATED_GPU_MEMORY'

function Get-PaRuXDedicatedGpuSpec {
    param([Parameter(Mandatory)][ValidateSet('AMD', 'Intel')][string]$Vendor)
    $name = $Vendor.ToLowerInvariant()
    [pscustomobject]@{
        Vendor = $name
        Method = "PaRuX.Server.Tests.DiscreteGpuMemoryAcceptanceTests.Native_${name}_dedicated_memory_is_observed_twice"
    }
}

function Get-PaRuXDedicatedGpuBatch {
    param([Parameter(Mandatory)]$Spec, [Parameter(Mandatory)][string[]]$Names)
    if ($Names.Count -gt 150000 -or @($Names -ceq $Spec.Method).Count -ne 1) {
        throw 'The requested physical dedicated-memory test was not discovered exactly once.'
    }
    [pscustomobject]@{
        Name = "dedicated-gpu-$($Spec.Vendor)"; Filter = "FullyQualifiedName=$($Spec.Method)"
        Expected = 1; Methods = [string[]]@($Spec.Method)
    }
}

function Read-PaRuXDedicatedGpuProof {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Spec,
        [Parameter(Mandatory)][DateTimeOffset]$InvocationStart,
        [Parameter(Mandatory)][DateTimeOffset]$InvocationFinish)
    try { $writtenUtc = [DateTimeOffset](Get-Item -LiteralPath $Path -ErrorAction Stop).LastWriteTimeUtc }
    catch { return $null }
    if ($InvocationStart -ge $InvocationFinish -or $writtenUtc -lt $InvocationStart -or $writtenUtc -gt $InvocationFinish) {
        return $null
    }
    $proof = Read-PaRuXThrottledReport -Path $Path -Expected 1 -RequiredMethods @($Spec.Method)
    if ($null -eq $proof -or $proof.Total -ne 1 -or $proof.Passed -ne 1 -or $proof.Skipped -ne 0) { return $null }
    return $proof
}
