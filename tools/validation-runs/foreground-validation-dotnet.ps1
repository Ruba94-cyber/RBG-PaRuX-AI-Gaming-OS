# Bound the SDK work preceding the separately throttled full Windows suite.
function Invoke-PaRuXForegroundDotnet {
    param([Parameter(Mandatory)][string]$Dotnet,
          [Parameter(Mandatory)][string[]]$Arguments)

    $command = $Arguments[0]
    if ($command -cnotin @('restore', 'build', 'test')) {
        & $Dotnet @Arguments
        return
    }

    $previous = [Environment]::GetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', 'Process')
    [int]$inherited = 0
    [void][int]::TryParse($previous, [ref]$inherited)
    $processors = if ($inherited -eq 1 -or [Environment]::ProcessorCount -eq 1) { '1' } else { '2' }
    $limited = $Arguments + @('-m:1', '-nr:false', '-p:UseSharedCompilation=false')
    if ($command -ceq 'restore') { $limited += '--disable-parallel' }
    try {
        [Environment]::SetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', $processors, 'Process')
        & $Dotnet @limited
    } finally {
        [Environment]::SetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', $previous, 'Process')
    }
}
