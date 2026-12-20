param([string]$Harness = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'scripts/test-msi.ps1'))
$ErrorActionPreference = 'Stop'
# Import exactly the payload functions, never the Windows/elevation or lifecycle entry point.
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($Harness, [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count) { throw 'MSI harness failed syntax parsing.' }
foreach ($name in @('Get-MsiObservedPayload', 'Test-MsiAvailablePayloadMetadata', 'Assert-OrdinaryMsiPayloadParents', 'Assert-Installed', 'Assert-Uninstalled')) {
    $function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    # Allow replaying the prior harness as a differential control.
    if (-not $function -and $name -in @('Get-MsiObservedPayload', 'Test-MsiAvailablePayloadMetadata', 'Assert-OrdinaryMsiPayloadParents')) { continue }
    if (-not $function) { throw "Missing MSI evidence function: $name" }
    Invoke-Expression $function.Extent.Text
}

# These stubs avoid registry and installer access. The only paths read by the
# production functions below belong to the newly allocated fixture directory.
function Assert-CliPathInstalled { $script:installedPathChecks++ }
function Assert-CliPathRemoved { $script:removedPathChecks++ }
function Assert-Sentinel {
    if ([IO.File]::ReadAllText($sentinel) -cne 'fixture owner state') { throw 'Fixture owner state changed.' }
}
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('px-msi-payload-fixture-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($fixture) | Out-Null
try {
    $appExe = Join-Path $fixture 'app.exe'
    $serverExe = Join-Path $fixture 'server.exe'
    $serverDll = Join-Path $fixture 'server.dll'
    $cliExe = Join-Path $fixture 'cli.exe'
    $licenseFile = Join-Path $fixture 'LICENSE.txt'
    $noticesFile = Join-Path $fixture 'THIRD_PARTY_NOTICES.md'
    $cudaNoticeFile = Join-Path $fixture 'CUDA_NOTICE.txt'
    $startMenuShortcut = Join-Path $fixture 'shortcut.lnk'
    $updateHelperExe = Join-Path $fixture 'helper.exe'
    $cudaBaselineFiles = @((Join-Path $fixture 'llama.exe'), (Join-Path $fixture 'cuda.dll'))
    $owned = @($appExe, $serverExe, $serverDll, $cliExe, $licenseFile, $noticesFile, $cudaNoticeFile,
        $startMenuShortcut, $updateHelperExe) + $cudaBaselineFiles
    $sentinel = Join-Path $fixture 'owner-sentinel.txt'
    [IO.File]::WriteAllText($sentinel, 'fixture owner state')

    function Assert-Proof([string]$Name, [scriptblock]$Action, [bool]$ShouldPass) {
        $succeeded = $true
        try { & $Action }
        catch { $succeeded = $false }
        if ($ShouldPass -ne $succeeded) { $script:payloadFailures.Add($Name) }
        else { $script:payloadPasses++ }
    }
    $script:payloadFailures = [Collections.Generic.List[string]]::new()
    $script:payloadPasses = 0
    $script:installedPathChecks = 0
    $script:removedPathChecks = 0

    Assert-Proof 'no owned residue with owner sentinel and directory present' { Assert-Uninstalled } $true
    foreach ($path in $owned) {
        [IO.File]::WriteAllText($path, 'inert fixture')
        Assert-Proof ('file residue: ' + [IO.Path]::GetFileName($path)) { Assert-Uninstalled } $false
        [IO.File]::Delete($path)
        [IO.Directory]::CreateDirectory($path) | Out-Null
        Assert-Proof ('directory at owned slot: ' + [IO.Path]::GetFileName($path)) { Assert-Uninstalled } $false
        [IO.Directory]::Delete($path)
    }
    # Preserve the baseline-specific helper exception, without exempting any other payload.
    foreach ($path in $owned) { [IO.File]::WriteAllText($path, 'inert payload') }
    Assert-Proof 'current payload present' { Assert-Installed } $true
    foreach ($path in $owned) {
        $checksBefore = $script:installedPathChecks
        [IO.File]::WriteAllText($path, '')
        Assert-Proof ('empty installed slot: ' + [IO.Path]::GetFileName($path)) { Assert-Installed } $false
        Assert-Proof ('empty slot stopped before PATH: ' + [IO.Path]::GetFileName($path)) {
            if ($script:installedPathChecks -ne $checksBefore) { throw 'Unconfirmed payload reached the next check.' }
        } $true
        [IO.File]::WriteAllText($path, 'inert payload')
    }

    # Overlay only metadata on the FileInfo returned for one inert fixture.
    # No link creation privilege or filesystem attribute modification is needed.
    $script:flaggedPath = $cliExe
    $script:leafChecks = 0
    function Get-Item {
        param([string]$LiteralPath, [switch]$Force)
        if ($LiteralPath -ceq $appExe) { $script:leafChecks++ }
        $item = Microsoft.PowerShell.Management\Get-Item -LiteralPath $LiteralPath -Force:$Force -ErrorAction SilentlyContinue
        if ($null -ne $item -and $LiteralPath -ceq $script:flaggedPath) {
            $item | Add-Member -NotePropertyName Attributes -NotePropertyValue ($item.Attributes -bor $script:flag) -Force
        }
        $item
    }
    $unavailableFlags = @([IO.FileAttributes]::ReparsePoint, [IO.FileAttributes]::Offline, [IO.FileAttributes]::Device, 0x00040000, 0x00400000)
    foreach ($script:flag in $unavailableFlags) {
        Assert-Proof ("unavailable installed slot: $script:flag") { Assert-Installed } $false
    }
    $script:flaggedPath = $fixture
    foreach ($script:flag in $unavailableFlags) {
        $priorLeafReads = $script:leafChecks
        Assert-Proof ("unavailable installed ancestor: $script:flag") { Assert-Installed } $false
        Assert-Proof ("unavailable ancestor prevented first leaf read: $script:flag") {
            if ($script:leafChecks -ne $priorLeafReads) { throw 'A leaf was probed through an unconfirmed ancestor.' }
        } $true
    }
    $script:flaggedPath = $null
    Assert-Proof 'all ordinary payload slots still pass after refused metadata' { Assert-Installed } $true
    [IO.File]::Delete($updateHelperExe)
    Assert-Proof 'baseline without helper' { Assert-Installed $false } $true
    Assert-Proof 'current without helper' { Assert-Installed } $false
    [IO.File]::Delete($noticesFile)
    Assert-Proof 'baseline without notices' { Assert-Installed $false } $false
    [IO.File]::WriteAllText($sentinel, 'changed fixture state')
    foreach ($path in $owned) { [IO.File]::Delete($path) }
    Assert-Proof 'sentinel still checked on uninstall' { Assert-Uninstalled } $false

    foreach ($failure in $script:payloadFailures) { Write-Output "FAIL: $failure" }
    $total = $script:payloadPasses + $script:payloadFailures.Count
    Write-Output "Synthetic MSI payload evidence: $script:payloadPasses/$total"
    if ($script:payloadFailures.Count -gt 0) { throw 'One or more MSI payload evidence cases failed.' }
}
finally {
    [IO.Directory]::Delete($fixture, $true)
}
