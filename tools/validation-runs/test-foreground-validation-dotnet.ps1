# Fixture only: no SDK build, native acceptance, launch or host affinity change.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'foreground-validation-dotnet.ps1')
function Get-FakePaRuXDotnetInvocation {
    [pscustomobject]@{ Arguments = @($args); ChildProcessors = $env:DOTNET_PROCESSOR_COUNT }
}
function Throw-FakePaRuXDotnetInvocation { throw 'Synthetic SDK error' }
$prior = [Environment]::GetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', 'Process')
try {
    [Environment]::SetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', '16', 'Process')
    foreach ($verb in @('restore', 'build', 'test')) {
        $call = Invoke-PaRuXForegroundDotnet -Dotnet 'Get-FakePaRuXDotnetInvocation' -Arguments @($verb, 'fixture.csproj')
        if ($call.Arguments[0] -cne $verb -or $call.Arguments[1] -cne 'fixture.csproj' -or
            $call.ChildProcessors -cnotin @('1', '2') -or $env:DOTNET_PROCESSOR_COUNT -cne '16' -or
            '-m:1' -cnotin $call.Arguments -or '-nr:false' -cnotin $call.Arguments -or
            '-p:UseSharedCompilation=false' -cnotin $call.Arguments -or
            (('--disable-parallel' -cin $call.Arguments) -ne ($verb -ceq 'restore'))) {
            throw 'An SDK lane did not preserve the agreed processor cap and scope.'
        }
    }
    $version = Invoke-PaRuXForegroundDotnet -Dotnet 'Get-FakePaRuXDotnetInvocation' -Arguments @('--version')
    if ($version.ChildProcessors -cne '16' -or $version.Arguments.Count -ne 1) {
        throw 'A read-only SDK command changed environment or arguments.'
    }
    [Environment]::SetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', '1', 'Process')
    $small = Invoke-PaRuXForegroundDotnet -Dotnet 'Get-FakePaRuXDotnetInvocation' -Arguments @('test', 'fixture.csproj')
    if ($small.ChildProcessors -cne '1' -or $env:DOTNET_PROCESSOR_COUNT -cne '1') {
        throw 'A stricter user cap was widened.'
    }
    [Environment]::SetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', $null, 'Process')
    $failed = $false
    try { Invoke-PaRuXForegroundDotnet -Dotnet 'Throw-FakePaRuXDotnetInvocation' -Arguments @('build', 'fixture.csproj') }
    catch {
        if ($_.Exception.Message -cne 'Synthetic SDK error') { throw }
        $failed = $true
    }
    if (-not $failed -or [Environment]::GetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', 'Process')) {
        throw 'SDK error did not restore the originally unset processor cap.'
    }
    Write-Host 'Six foreground SDK limit fixtures passed; native Windows validation NOT RUN.'
} finally { [Environment]::SetEnvironmentVariable('DOTNET_PROCESSOR_COUNT', $prior, 'Process') }
