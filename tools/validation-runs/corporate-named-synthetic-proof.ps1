# The runner has already required a native Windows x64 process and OS.
# This probe touches only a newly-created disposable local temp directory.
function Get-PaRuXCorporateNamedSyntheticFeatures {
    if ($PSVersionTable.PSVersion -lt [version]'7.4') {
        throw 'Corporate synthetic acceptance requires PowerShell 7.4 or newer.'
    }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Run this Corporate acceptance lane from a non-elevated Windows process.'
        }
    } finally { $identity.Dispose() }

    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $root = [IO.Path]::GetPathRoot($temp)
    if ($root -cnotmatch '^[A-Za-z]:\\$') { throw 'A local, fixed NTFS temporary filesystem is required.' }
    $drive = [IO.DriveInfo]::new($root)
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -cne 'NTFS') {
        throw 'A local, fixed NTFS temporary filesystem is required.'
    }
    $chain = [Collections.Generic.Stack[string]]::new()
    for ($dir = [IO.Path]::TrimEndingDirectorySeparator($temp); $null -ne $dir; $dir = [IO.Path]::GetDirectoryName($dir)) {
        $chain.Push($dir)
    }
    # Reparse, device, offline and recall attributes: never inspect a descendant of a flagged ancestor.
    while ($chain.Count -gt 0) {
        $attributes = [IO.File]::GetAttributes($chain.Pop())
        if (($attributes -band [IO.FileAttributes]::Directory) -eq 0 -or ([int]$attributes -band 0x00441440) -ne 0) {
            throw 'A materialized, non-redirected local temporary directory is required.'
        }
    }

    $features = [ordered]@{ Offline = $false; Reparse = $false }
    $probe = [IO.Directory]::CreateTempSubdirectory('parux-corporate-native-fixture-')
    $leaf = Join-Path $probe.FullName 'local-fixture'
    $fileLink = Join-Path $probe.FullName 'fixture-file-link'
    $dirLink = Join-Path $probe.FullName 'fixture-dir-link'
    $targetDir = Join-Path $probe.FullName 'fixture-dir'
    $fileCreated = $false
    $dirCreated = $false
    try {
        [IO.File]::WriteAllBytes($leaf, [byte[]]@(0))
        [void][IO.Directory]::CreateDirectory($targetDir)
        $original = [IO.File]::GetAttributes($leaf)
        $changed = $false
        try {
            [IO.File]::SetAttributes($leaf, ($original -bor [IO.FileAttributes]::Offline))
            $changed = $true
            $features.Offline = ([IO.File]::GetAttributes($leaf) -band [IO.FileAttributes]::Offline) -ne 0
        } catch { $features.Offline = $false }
        finally { if ($changed) { [IO.File]::SetAttributes($leaf, $original) } }

        try {
            [void][IO.File]::CreateSymbolicLink($fileLink, $leaf)
            $fileCreated = $true
            [void][IO.Directory]::CreateSymbolicLink($dirLink, $targetDir)
            $dirCreated = $true
            $features.Reparse = (([IO.File]::GetAttributes($fileLink) -band [IO.FileAttributes]::ReparsePoint) -ne 0) -and
                (([IO.File]::GetAttributes($dirLink) -band [IO.FileAttributes]::ReparsePoint) -ne 0)
        } catch { $features.Reparse = $false }
    } finally {
        # Unlink exact known leaves, never recursively delete through a junction.
        if ($dirCreated) { [IO.Directory]::Delete($dirLink, $false) }
        if ($fileCreated) { [IO.File]::Delete($fileLink) }
        if ([IO.File]::Exists($leaf)) { [IO.File]::Delete($leaf) }
        if ([IO.Directory]::Exists($targetDir)) { [IO.Directory]::Delete($targetDir, $false) }
        $probe.Delete($false)
    }
    [pscustomobject]$features
}

function Get-PaRuXCorporateNamedSyntheticBatches {
    param([Parameter(Mandatory)][string[]]$Names, [Parameter(Mandatory)]$Features)
    if ($Names.Count -lt 1 -or $Names.Count -gt 150000) { throw 'Missing or oversized test discovery inventory.' }
    $class = 'PaRuX.Server.Tests.CorporateNamedAccountReviewTests'
    $cases = @(
        @{ Name = 'corporate-native-identity'; Method = 'NativeSyntheticProtectedInstallUsesDpapiAndRefusesWrongOwnerOrSharedAcl'; Feature = '' }
        @{ Name = 'corporate-native-lifecycle'; Method = 'NativeSyntheticNamedAccountLifecycleUsesReviewedRoutesAcrossCoreRestart'; Feature = '' }
        @{ Name = 'corporate-native-operator'; Method = 'NativeSyntheticNamedOperatorChecksHeldMiniLmAssetAndRevocationRefuses'; Feature = '' }
        @{ Name = 'corporate-native-chat-starter'; Method = 'NativeSyntheticNamedOperatorChecksOnlyConfiguredOfflineChatStarter'; Feature = '' }
        @{ Name = 'corporate-native-offline'; Method = 'NativeSyntheticHeldMiniLmProbeRefusesOfflineAttributedFile'; Feature = 'Offline' }
        @{ Name = 'corporate-native-reparse'; Method = 'NativeSyntheticHeldMiniLmProbeRefusesLeafAndAncestorReparse'; Feature = 'Reparse' }
    )
    foreach ($case in $cases) {
        $method = "$class.$($case.Method)"
        $blocked = $case.Feature -and -not $Features.($case.Feature)
        if (-not $blocked -and @($Names -ceq $method).Count -ne 1) {
            throw 'A required exact Corporate synthetic test method was not uniquely discovered.'
        }
        [pscustomobject]@{
            Name = $case.Name; Filter = "FullyQualifiedName=$method"; Expected = 1; Methods = [string[]]@($method)
            Blocked = [bool]$blocked; Feature = $case.Feature
        }
    }
}

function Read-PaRuXCorporateNamedSyntheticProof {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Batch)
    if ($Batch.Blocked -or $Batch.Expected -ne 1 -or $Batch.Methods.Count -ne 1) { return $null }
    $proof = Read-PaRuXThrottledReport -Path $Path -Expected 1 -RequiredMethods $Batch.Methods
    if ($null -eq $proof -or $proof.Total -ne 1 -or $proof.Passed -ne 1 -or $proof.Skipped -ne 0) { return $null }
    return $proof
}
