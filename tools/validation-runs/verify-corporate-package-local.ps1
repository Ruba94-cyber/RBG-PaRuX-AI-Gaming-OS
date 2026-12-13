# Runs ONLY Corporate Lite's existing strict package harness on a disposable Windows host.
[CmdletBinding()]
param(
    [string]$ZipPath,
    [string]$ExpectedZipSha256,
    [string]$ExpectedSourceCommit,
    [string]$WorkspaceParent,
    [switch]$AuthorizeDisposableCorporateHost,
    [ValidateRange(60, 14400)][int]$TimeoutSeconds = 3600
)

function Assert-PaRuXCorporateInvocation([bool]$Windows, [bool]$X64, [bool]$Authorized,
    [string]$Zip, [string]$Sha, [string]$Commit, [string]$Parent) {
    if (-not $Windows -or -not $X64) { throw 'BLOCKED: this lane requires Windows x64.' }
    if (-not $Authorized) { throw 'BLOCKED: authorize a dedicated disposable Windows host before running the package.' }
    if ([string]::IsNullOrWhiteSpace($Zip) -or [string]::IsNullOrWhiteSpace($Parent) -or
        $Sha -cnotmatch '^[0-9a-f]{64}$' -or $Commit -cnotmatch '^[0-9a-f]{40}$') {
        throw 'BLOCKED: provide the explicit local ZIP, expected lowercase ZIP SHA-256 and full source commit, and local workspace parent.'
    }
}

function Get-PaRuXPlainCorporatePath([string]$Path, [bool]$Directory, [bool]$Windows) {
    if ($Path -match '[\x00-\x1f]' -or ($Windows -and
        ($Path -notmatch '^[A-Za-z]:[\\/]' -or $Path.Substring(2).Contains(':'))) -or
        (-not $Windows -and -not $Path.StartsWith('/'))) { throw 'An explicit local absolute path is required.' }

    $full = [IO.Path]::GetFullPath($Path)
    $rootPath = [IO.Path]::GetPathRoot($full)
    if ($Windows -and [IO.DriveInfo]::new($rootPath).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'Only a local fixed volume is admitted for this package run.'
    }
    $item = Get-Item -LiteralPath $rootPath -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'A non-plain volume root is not permitted.'
    }
    $components = @($full.Substring($rootPath.Length) -split '[\\/]' | Where-Object { $_ })
    for ($index = 0; $index -lt $components.Count; $index++) {
        $item = Get-Item -LiteralPath (Join-Path $item.FullName $components[$index]) -Force -ErrorAction Stop
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (($index -lt $components.Count - 1) -and -not $item.PSIsContainer)) {
            throw 'Linked or non-plain path components are not permitted.'
        }
    }
    if ([bool]$item.PSIsContainer -ne $Directory -or
        (-not $Directory -and $item -isnot [IO.FileInfo])) { throw 'The required plain file or directory was not found.' }
    return $item
}

function ConvertTo-PaRuXCorporateChildCommand(
    [string]$Harness, [string]$Zip, [string]$Sha, [string]$Commit, [string]$Work, [string]$Results) {
    function Quote-Literal([string]$Text) { return "'" + $Text.Replace("'", "''") + "'" }
    return ('try { & ' + (Quote-Literal $Harness) + ' -ZipPath ' + (Quote-Literal $Zip) +
        ' -ExpectedZipSha256 ' + (Quote-Literal $Sha) + ' -ExpectedSourceCommit ' + (Quote-Literal $Commit) +
        ' -WorkRoot ' + (Quote-Literal $Work) + ' -ResultsDir ' + (Quote-Literal $Results) +
        ' -EnforceAcceptance -UnicodeSpacesPath -ReadOnlyDataRoot; exit 0 } catch { Write-Error $_; exit 1 }')
}

function Test-PaRuXExactCorporateText($Actual, [string]$Expected) {
    return $Actual -is [string] -and $Actual -ceq $Expected
}

function Test-PaRuXCanonicalCorporateKeys($Actual, [string[]]$Required) {
    if ($Actual -isnot [pscustomobject]) { return $false }
    # PowerShell's member/property lookup ignores case. Establish the exact
    # decoded names first so that a differently spelled field cannot count.
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($property in $Actual.PSObject.Properties) { $null = $names.Add($property.Name) }
    foreach ($key in $Required) { if (-not $names.Contains($key)) { return $false } }
    return $true
}

function Read-PaRuXCorporateLaneReceipt([string]$Directory, [string]$Sha, [string]$Commit,
    [DateTime]$StartedUtc, [DateTime]$FinishedUtc, [bool]$Windows) {
    $folder = Get-PaRuXPlainCorporatePath $Directory $true $Windows
    $candidates = @(Get-ChildItem -LiteralPath $folder.FullName -Filter 'corporate-lite-measurements-*.json' -Force | Select-Object -First 2)
    if ($candidates.Count -ne 1) { throw 'Expected exactly one Corporate harness summary in the new reports folder.' }
    $file = Get-PaRuXPlainCorporatePath $candidates[0].FullName $false $Windows
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -le 0 -or $stream.Length -gt 64KB) { throw 'Corporate harness summary size is invalid.' }
        $buffer = [byte[]]::new([int]$stream.Length)
        $offset = 0
        while ($offset -lt $buffer.Length) {
            $read = $stream.Read($buffer, $offset, $buffer.Length - $offset)
            if ($read -eq 0) { throw 'Corporate harness summary changed length.' }
            $offset += $read
        }
        if ($stream.ReadByte() -ne -1) { throw 'Corporate harness summary changed length.' }
    } finally { $stream.Dispose() }
    $shaEngine = [Security.Cryptography.SHA256]::Create()
    try { $summaryHash = [BitConverter]::ToString($shaEngine.ComputeHash($buffer)).Replace('-', '').ToLowerInvariant() }
    finally { $shaEngine.Dispose() }
    $raw = [Text.UTF8Encoding]::new($false, $true).GetString($buffer).TrimStart([char]0xfeff)
    $item = ConvertFrom-Json -InputObject $raw -ErrorAction Stop
    if (-not (Test-PaRuXCanonicalCorporateKeys $item @('schemaVersion', 'runId', 'scope', 'status', 'acceptanceFailureCount', 'package', 'stages')) -or
        ($item.schemaVersion -isnot [int] -and $item.schemaVersion -isnot [long]) -or
        $item.schemaVersion -ne 1 -or
        -not (Test-PaRuXExactCorporateText $item.scope 'synthetic-corpus offline package; clean-machine certification is separate')) {
        throw 'Corporate harness summary schema or scope is not recognized.'
    }
    if ($item.runId -isnot [string] -or $item.runId -cnotmatch '^[0-9]{8}T[0-9]{6}Z-[0-9a-f]{32}$' -or
        $item.runId.EndsWith(('-' + ('0' * 32)), [StringComparison]::Ordinal)) { throw 'Corporate harness run ID is invalid.' }
    $stamp = $item.runId.Substring(0, 16)
    $declared = [DateTime]::MinValue
    if (-not [DateTime]::TryParseExact($stamp, "yyyyMMdd'T'HHmmss'Z'", [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$declared) -or
        $file.Name -cne ('corporate-lite-measurements-' + $item.runId + '.json') -or
        $declared -lt $StartedUtc.AddSeconds(-1) -or $declared -gt $FinishedUtc.AddSeconds(1)) {
        throw 'Corporate harness summary is stale or outside the current run window.'
    }
    if (-not (Test-PaRuXCanonicalCorporateKeys $item.package @('bindingStatus', 'exactArtifactVerified', 'sha256', 'manifestSourceCommit', 'memberHashesVerified')) -or
        -not (Test-PaRuXExactCorporateText $item.package.bindingStatus 'PASS') -or
        $item.package.exactArtifactVerified -isnot [bool] -or -not $item.package.exactArtifactVerified -or
        -not (Test-PaRuXExactCorporateText $item.package.sha256 $Sha) -or
        -not (Test-PaRuXExactCorporateText $item.package.manifestSourceCommit $Commit)) {
        throw 'Corporate harness summary does not bind to the expected ZIP and source.'
    }
    $memberEvidence = $item.package.PSObject.Properties['memberHashesVerified']
    if ($null -eq $memberEvidence -or $memberEvidence.Value -isnot [bool] -or -not $memberEvidence.Value) {
        throw 'Corporate harness summary does not confirm individual ZIP member hashes.'
    }
    if (-not (Test-PaRuXExactCorporateText $item.status 'PASS') -or
        ($item.acceptanceFailureCount -isnot [int] -and $item.acceptanceFailureCount -isnot [long]) -or
        $item.acceptanceFailureCount -ne 0) { throw 'The strict Corporate harness did not pass.' }
    $stages = [ordered]@{}
    $requiredStages = @('portable_stage_killrecovery', 'portable_stage_unicode', 'portable_stage_readonly', 'portable_stage_lowmemory')
    if (-not (Test-PaRuXCanonicalCorporateKeys $item.stages $requiredStages)) {
        throw 'Corporate harness summary does not contain the exact required stage names.'
    }
    foreach ($key in $requiredStages) {
        $state = $item.stages.PSObject.Properties[$key].Value
        if (-not (Test-PaRuXExactCorporateText $state 'PASS')) { throw "Required Corporate stage did not pass: $key." }
        $stages[$key] = 'PASS'
    }
    return [ordered]@{ runId = $item.runId; summaryFile = $file.Name; summarySha256 = $summaryHash; stages = $stages }
}

# Permit offline helper tests to import functions without running native work.
if ($MyInvocation.InvocationName -eq '.') { return }

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'require-native-windows-amd64.ps1')
Assert-PaRuXNativeWindowsAmd64
Assert-PaRuXCorporateInvocation $true $true ([bool]$AuthorizeDisposableCorporateHost) $ZipPath $ExpectedZipSha256 $ExpectedSourceCommit $WorkspaceParent
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'BLOCKED: rerun from a non-elevated, 64-bit PowerShell session on the authorized disposable host.'
    }
} finally { $identity.Dispose() }
$zip = Get-PaRuXPlainCorporatePath $ZipPath $false $true
if ($zip.Extension -ine '.zip' -or $zip.Length -le 0) { throw 'Expected a nonempty local ZIP.' }
$parent = Get-PaRuXPlainCorporatePath $WorkspaceParent $true $true
$run = New-Item -ItemType Directory -Path (Join-Path $parent.FullName ('parux-corporate-' + [Guid]::NewGuid().ToString('N'))) -ErrorAction Stop
$run = Get-PaRuXPlainCorporatePath $run.FullName $true $true
$work = New-Item -ItemType Directory -Path (Join-Path $run.FullName 'work')
$reports = New-Item -ItemType Directory -Path (Join-Path $run.FullName 'reports')
$work = Get-PaRuXPlainCorporatePath $work.FullName $true $true
$reports = Get-PaRuXPlainCorporatePath $reports.FullName $true $true
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$harness = Get-PaRuXPlainCorporatePath (Join-Path $root 'tests/corporate/measure-corporate-lite.ps1') $false $true
$inventory = Get-PaRuXPlainCorporatePath (Join-Path $PSScriptRoot 'get-acceptance-prerequisites.ps1') $false $true
$receipt = [ordered]@{
    schemaVersion = 1; scope = 'strict Windows Corporate synthetic package only'; status = 'BLOCKED'
    hostAttestation = 'OPERATOR ATTESTED DISPOSABLE HOST; CLEANLINESS NOT INDEPENDENTLY VERIFIED'
    prereqFile = $null
    expectedZipSha256 = $ExpectedZipSha256; expectedSourceCommit = $ExpectedSourceCommit
    byteIdentity = 'NOT RUN'; corporate = $null
    otherLanes = @{ msi = 'NOT RUN'; windowsDevelopment = 'NOT RUN'; physicalGaming = 'NOT RUN'; android = 'NOT RUN'; signing = 'NOT RUN' }
    releaseReadiness = 'NOT EVALUATED'; failure = $null
}

try {
    $inventoryJson = (& $inventory.FullName) -join "`n"
    $prereqs = ConvertFrom-Json -InputObject $inventoryJson
    if ($prereqs.scope -cne 'prerequisite inventory only' -or $prereqs.nativeTests -cne 'NOT RUN') {
        throw 'The Windows prerequisite inventory did not produce its expected diagnostic record.'
    }
    $inventoryJson | Set-Content -LiteralPath (Join-Path $run.FullName 'prerequisites.json') -Encoding UTF8
    $receipt.prereqFile = 'prerequisites.json'
    # Hold a read-only sharing lease across the independent check and the harness run.
    # The existing harness repeats hash/manifest verification on its own held stream.
    $lease = [IO.File]::Open($zip.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $actual = (Get-FileHash -InputStream $lease -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -cne $ExpectedZipSha256) { throw 'The local Corporate ZIP does not match the expected SHA-256.' }
        $receipt.byteIdentity = 'PASS'
        $command = ConvertTo-PaRuXCorporateChildCommand $harness.FullName $zip.FullName $ExpectedZipSha256 $ExpectedSourceCommit $work.FullName $reports.FullName
        $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
        $hostExe = if ($PSVersionTable.PSEdition -eq 'Desktop') { 'powershell.exe' } else { 'pwsh.exe' }
        $started = [DateTime]::UtcNow
        $receipt.status = 'FAIL'
        $child = Start-Process -FilePath (Join-Path $PSHOME $hostExe) -ArgumentList @('-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded) -PassThru `
            -RedirectStandardOutput (Join-Path $run.FullName 'corporate.stdout.log') -RedirectStandardError (Join-Path $run.FullName 'corporate.stderr.log')
        try {
            $null = $child.Handle
            if (-not $child.WaitForExit($TimeoutSeconds * 1000)) {
                # Only the launcher we started is ours to terminate. Do not sweep the host or
                # delete the run folder when the child's own packaged-process cleanup is unproven.
                if (-not $child.HasExited) {
                    try { $child.Kill() } catch { }
                }
                throw 'Corporate harness timed out. Cleanup is unconfirmed: stop using this disposable host and restore its snapshot before retrying.'
            }
            if ($child.ExitCode -ne 0) { throw 'Corporate harness failed. Inspect its local logs and restore the disposable snapshot if cleanup is uncertain.' }
        } finally { $child.Dispose() }
        $receipt.corporate = Read-PaRuXCorporateLaneReceipt $reports.FullName $ExpectedZipSha256 $ExpectedSourceCommit $started ([DateTime]::UtcNow) $true
        $receipt.status = 'PASS'
    } finally { $lease.Dispose() }
} catch {
    # Native details remain in the private logs; the normalized receipt is not a path dump.
    $receipt.failure = 'This requested lane is blocked or failed; review the local console and harness logs.'
    throw
} finally {
    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run.FullName 'corporate-package-lane.json') -Encoding UTF8
    Write-Host ("Corporate package lane: " + $receipt.status + ". Evidence: " + $run.FullName)
}
