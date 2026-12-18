# Synthetic held-file inputs for the BIC-16 native acceptance harness.
# Dot-source and call only from trusted local validation code. No production model,
# settings, client, server, or network is touched by this fixture.
function Invoke-PaRuXReviewedCandidateFileFixtures {
    [CmdletBinding()]
    param([Parameter(Mandatory)][scriptblock]$Exercise)

    $root = [IO.Directory]::CreateTempSubdirectory('parux-candidate-custody-').FullName
    $directories = @('reviewed', 'changed', 'held')
    $leaf = 'fixture.gguf'
    $writer = $null
    try {
        $contents = [byte[]]::new(4096)
        $contents[0] = 81
        $expectedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($contents)).ToLowerInvariant()
        $utc = [DateTime]::new(2026, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
        foreach ($variant in $directories) {
            $folder = [IO.Directory]::CreateDirectory((Join-Path $root $variant)).FullName
            $path = Join-Path $folder $leaf
            $file = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try {
                # Change one byte, not the name, length, or assigned write time.
                $contents[0] = if ($variant -ceq 'changed') { 82 } else { 81 }
                $file.Write($contents, 0, $contents.Length)
            } finally { $file.Dispose() }
            [IO.File]::SetLastWriteTimeUtc($path, $utc)
        }

        $reviewed = Join-Path $root "reviewed/$leaf"
        $changed = Join-Path $root "changed/$leaf"
        $held = Join-Path $root "held/$leaf"
        foreach ($path in @($reviewed, $changed, $held)) {
            $info = [IO.FileInfo]::new($path)
            if ($info.Length -ne $contents.Length -or $info.LastWriteTimeUtc -ne $utc) {
                throw 'Fixture filesystem did not preserve the synthetic metadata.'
            }
        }
        $writer = [IO.File]::Open($held, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]::None)
        # Keep the writer leased only for the synchronous callback. The paths, bytes and
        # hash are opaque test inputs, not evidence that any PaRuX route was exercised.
        & $Exercise ([pscustomobject]@{
            ReviewedPath = $reviewed
            ChangedPath = $changed
            HeldPath = $held
            ExpectedSha256 = $expectedHash
            ExpectedBytes = $contents.Length
            ExpectedWriteTimeUtc = $utc
        })
    } finally {
        if ($null -ne $writer) { $writer.Dispose() }
        foreach ($variant in $directories) {
            $folder = Join-Path $root $variant
            if ([IO.Directory]::Exists($folder)) {
                [IO.File]::Delete((Join-Path $folder $leaf))
                [IO.Directory]::Delete($folder, $false)
            }
        }
        [IO.Directory]::Delete($root, $false)
    }
}
