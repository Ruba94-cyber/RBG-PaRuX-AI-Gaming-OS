# Shared by intentional unsigned candidate builds. A receipt binds bytes, not signing or native acceptance.
# Both Windows unsigned builders use common project outputs. Use the same
# machine-wide name even from different checkouts and Windows sessions: path
# aliases and two Corporate profiles must not acquire independent guards.
function Enter-PaRuXCandidateBuild {
    # The optional override isolates the inert cross-process regression fixture.
    param([string]$MutexName = 'Global\PaRuX.UnsignedWindowsCandidate.v1')

    $mutex = $null
    $owned = $false
    try {
        try {
            $mutex = [Threading.Mutex]::new($false, $MutexName)
            $owned = $mutex.WaitOne(0)
        } catch [Threading.AbandonedMutexException] {
            # WaitOne transferred ownership. The ordinary output-preservation
            # checks still apply; a previous interrupted output is not valid.
            $owned = $true
        } catch {
            throw "Could not acquire the unsigned Windows candidate build guard. No outputs were touched."
        }
        if (-not $owned) {
            throw "An unsigned Windows candidate build is already active. Wait for it to finish; no outputs were touched."
        }
        return $mutex
    } finally {
        if (-not $owned -and $null -ne $mutex) { $mutex.Dispose() }
    }
}

function Assert-PaRuXCandidateSource {
    param([string]$RepoRoot, [string]$ExpectedCommit)

    if ($ExpectedCommit -cnotmatch '^[0-9a-f]{40}$') {
        throw "Unsigned candidate mode requires a lowercase 40-hex source commit."
    }
    $head = @(& git -C $RepoRoot rev-parse --verify 'HEAD^{commit}' 2>$null)
    if ($LASTEXITCODE -ne 0 -or $head.Count -ne 1 -or $head[0] -cne $ExpectedCommit) {
        throw "Unsigned candidate source does not match the requested exact Git HEAD."
    }
    # Index masks can hide different source bytes from an otherwise clean
    # porcelain status. A sparse/assumed checkout is not an exact-source
    # candidate, even if the masked files happen to contain expected bytes.
    $tracked = @(& git -C $RepoRoot -c core.fsmonitor=false ls-files -v --cached -- 2>$null)
    if ($LASTEXITCODE -ne 0) {
        throw "Unsigned candidate mode could not review tracked index flags."
    }
    foreach ($entry in $tracked) {
        # git ls-files -v emits S for skip-worktree and lower-case tags for
        # assume-unchanged. Do not expose source paths in failure output.
        if ($entry -cmatch '\A(?:S|[a-z]) ') {
            throw "Unsigned candidate mode refuses assumed-unchanged or skipped tracked files."
        }
    }
    $dirty = @(& git -C $RepoRoot -c core.fsmonitor=false status --porcelain=v1 --untracked-files=all --ignore-submodules=none 2>$null)
    if ($LASTEXITCODE -ne 0 -or $dirty.Count -ne 0) {
        throw "Unsigned candidate mode requires a clean tracked and untracked source tree."
    }
}

function Get-PaRuXResidentCandidateFile {
    param([string]$ArtifactPath, [string]$Extension)

    # The unsigned builders already name exact fully qualified outputs. Walk
    # their ordinary filesystem ancestors before inspecting the candidate leaf.
    $ordinaryAbsolute = if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
        $ArtifactPath -cmatch '^[A-Za-z]:[\\/]'
    } else {
        $ArtifactPath.StartsWith('/', [StringComparison]::Ordinal) -and
            -not $ArtifactPath.StartsWith('//', [StringComparison]::Ordinal)
    }
    if (-not $ordinaryAbsolute) {
        throw "Candidate artifact must use a fully qualified non-UNC filesystem path."
    }
    $path = [IO.Path]::GetFullPath($ArtifactPath)
    if ($path -eq [IO.Path]::GetPathRoot($path)) {
        throw "Candidate artifact is not a regular file of the expected distribution."
    }
    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor 0x00440000
    $ancestors = [Collections.Generic.Stack[string]]::new()
    for ($at = [IO.DirectoryInfo]::new($path).Parent; $null -ne $at; $at = $at.Parent) {
        $ancestors.Push($at.FullName)
    }
    while ($ancestors.Count -gt 0) {
        $directory = Get-Item -LiteralPath ($ancestors.Pop()) -Force -ErrorAction Stop
        if ($directory -isnot [IO.DirectoryInfo] -or ($directory.Attributes -band $unavailable)) {
            throw "Candidate artifact has a linked, unavailable or non-directory ancestor."
        }
    }

    $candidate = Get-Item -LiteralPath $path -Force -ErrorAction Stop
    if ($candidate -isnot [IO.FileInfo] -or $candidate.Extension -ine $Extension) {
        throw "Candidate artifact is not a regular file of the expected distribution."
    }
    if ($candidate.Attributes -band $unavailable) {
        throw "Candidate artifact is linked or unavailable."
    }
    # This observation is not a filesystem-identity lease or proof of native packaging.
    return $candidate
}

# Unsigned candidate outputs are never replaced, even if a separate writer
# occupies an output name after the builder's initial empty-slot check.
function Open-PaRuXUnsignedCandidateOutput {
    param([string]$Path)
    return [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
}

function Write-PaRuXUnsignedCandidateChecksum {
    param([string]$Path, [string]$Line)
    $stream = Open-PaRuXUnsignedCandidateOutput -Path $Path
    try {
        $bytes = [Text.Encoding]::ASCII.GetBytes($Line + [Environment]::NewLine)
        $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
}

function Write-PaRuXPreSigningReceipt {
    param(
        [ValidateSet('windows-msi', 'corporate-portable')] [string]$Kind,
        [string]$ArtifactPath,
        [string]$SourceCommit,
        [string]$ExpectedHash
    )

    if ($SourceCommit -cnotmatch '^[0-9a-f]{40}$' -or $ExpectedHash -cnotmatch '^[0-9a-f]{64}$') {
        throw "Invalid source commit or measured artifact hash."
    }
    $extension = if ($Kind -eq 'windows-msi') { '.msi' } else { '.zip' }
    $candidate = Get-PaRuXResidentCandidateFile -ArtifactPath $ArtifactPath -Extension $extension
    $destination = $candidate.FullName + '.pre-signing-receipt.json'
    if (Test-Path -LiteralPath $destination) { throw "Candidate receipt already exists; refusing to replace it." }
    $temporary = $destination + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $source = [IO.File]::Open($candidate.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $size = $source.Length
        if ($size -le 0) { throw "Candidate artifact is empty." }
        $algorithm = [Security.Cryptography.SHA256]::Create()
        try {
            $hash = [BitConverter]::ToString($algorithm.ComputeHash($source)).Replace('-', '').ToLowerInvariant()
        } finally { $algorithm.Dispose() }
        if ($hash -cne $ExpectedHash -or $size -ne $source.Length) {
            throw "Candidate artifact changed after the build measured it; receipt not written."
        }
        $receipt = [ordered]@{
            schemaVersion = 1
            kind = $Kind
            fileName = $candidate.Name
            sourceCommit = $SourceCommit
            sizeBytes = $size
            sha256 = $hash
        }
        [IO.File]::WriteAllText($temporary, ($receipt | ConvertTo-Json -Compress) + [Environment]::NewLine,
            [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temporary, $destination)
    } finally {
        $source.Dispose()
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
    }
    Write-Host "Pre-signing receipt: $destination"
}
