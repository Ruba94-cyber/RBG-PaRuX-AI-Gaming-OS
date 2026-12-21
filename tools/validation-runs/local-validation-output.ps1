# Read-only report-root admission for verify-main-local.ps1. This is a path
# observation, not an atomic directory lease or a test of sync software.
function Assert-PaRuXLocalValidationPathSyntax([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or $Path -match '[\x00-\x1f"<>|*?]' -or
        $Path -match '^[\\/]' -or ($Path.Contains(':') -and $Path -cnotmatch '^[A-Za-z]:[\\/][^:]*$')) {
        throw 'Validation results require a literal local drive path or an ordinary relative path.'
    }
    $local = $Path -replace '^[A-Za-z]:[\\/]', ''
    foreach ($piece in ($local -split '[\\/]')) {
        if ($piece -cin @('', '.', '..')) { continue }
        if ($piece -match '[ .]$' -or
            $piece -match '^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)') {
            throw 'Validation results refuse device names and ambiguous path components.'
        }
    }
}

function Assert-PaRuXOrdinaryValidationOutputTree([string]$Path, [switch]$AllowMissing) {
    $directories = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    for ($dir = [IO.DirectoryInfo]::new($Path); $null -ne $dir; $dir = $dir.Parent) { $directories.Push($dir) }
    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor [IO.FileAttributes]::Device -bor 0x00440000
    while ($directories.Count -gt 0) {
        try {
            $attributes = [IO.File]::GetAttributes($directories.Pop().FullName)
        } catch [IO.DirectoryNotFoundException], [IO.FileNotFoundException] {
            if ($AllowMissing) { return }
            throw 'The previously selected local validation results directory no longer exists.'
        } catch {
            throw 'A local validation results directory is unreadable.'
        }
        if ($attributes -band $unavailable -or -not ($attributes -band [IO.FileAttributes]::Directory)) {
            throw 'Validation results refuse redirected, offline or non-directory path components.'
        }
    }
}

function Resolve-PaRuXLocalValidationOutput([string]$Path, [switch]$AllowMissing) {
    Assert-PaRuXLocalValidationPathSyntax $Path
    try {
        $full = [IO.Path]::GetFullPath($Path)
        $drive = [IO.Path]::GetPathRoot($full)
        if ($drive -cnotmatch '^[A-Za-z]:\\$' -or [IO.DriveInfo]::new($drive).DriveType -ne [IO.DriveType]::Fixed) {
            throw 'Unsupported drive.'
        }
    } catch {
        throw 'Validation results require an ordinary fixed local Windows drive.'
    }
    Assert-PaRuXLocalValidationPathSyntax $full
    Assert-PaRuXOrdinaryValidationOutputTree $full -AllowMissing:$AllowMissing
    return $full
}
