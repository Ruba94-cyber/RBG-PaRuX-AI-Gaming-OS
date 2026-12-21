# Shared metadata-only path admission for the Corporate package lanes.
function Test-PaRuXCorporateAvailableMetadata([int]$Attributes) {
    # ReparsePoint, Device, Offline, RecallOnOpen, RecallOnDataAccess.
    return ($Attributes -band 0x00441440) -eq 0
}

function Get-PaRuXPlainCorporatePath([string]$Path, [bool]$Directory, [bool]$Windows) {
    if ([string]::IsNullOrWhiteSpace($Path) -or $Path.StartsWith('//') -or $Path -match '[\x00-\x1f]' -or ($Windows -and
        ($Path -notmatch '^[A-Za-z]:[\\/]' -or $Path.Substring(2).Contains(':'))) -or
        (-not $Windows -and -not $Path.StartsWith('/'))) { throw 'An explicit local absolute path is required.' }

    $full = [IO.Path]::GetFullPath($Path)
    $rootPath = [IO.Path]::GetPathRoot($full)
    if ($Windows) {
        if ([IO.DriveInfo]::new($rootPath).DriveType -ne [IO.DriveType]::Fixed) {
            throw 'Only a local fixed volume is admitted for this package run.'
        }
    } else {
        $mount = [IO.DriveInfo]::GetDrives() | Where-Object {
            $name = $_.Name.TrimEnd('/') + '/'
            $full -ceq $_.Name -or $full.StartsWith($name, [StringComparison]::Ordinal)
        } | Sort-Object -Property { $_.Name.Length } -Descending | Select-Object -First 1
        if ($null -eq $mount -or $mount.DriveType -notin @([IO.DriveType]::Fixed, [IO.DriveType]::Ram)) {
            throw 'A local materialized volume is required.'
        }
    }
    $item = Get-Item -LiteralPath $rootPath -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or (-not (Test-PaRuXCorporateAvailableMetadata $item.Attributes))) {
        throw 'A non-plain or deferred volume root is not permitted.'
    }
    $components = @($full.Substring($rootPath.Length) -split '[\\/]' | Where-Object { $_ })
    for ($index = 0; $index -lt $components.Count; $index++) {
        $item = Get-Item -LiteralPath (Join-Path $item.FullName $components[$index]) -Force -ErrorAction Stop
        if ((-not (Test-PaRuXCorporateAvailableMetadata $item.Attributes)) -or
            (($index -lt $components.Count - 1) -and -not $item.PSIsContainer)) {
            throw 'Linked, non-plain or deferred path components are not permitted.'
        }
    }
    if ([bool]$item.PSIsContainer -ne $Directory -or
        (-not $Directory -and $item -isnot [IO.FileInfo])) { throw 'The required plain file or directory was not found.' }
    return $item
}
