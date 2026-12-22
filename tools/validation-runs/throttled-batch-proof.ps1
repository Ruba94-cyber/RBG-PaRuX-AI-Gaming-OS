# Evidence is diagnostic; only an exact, matching clean-source report is reusable.
function Get-PaRuXThrottledBatches {
    param([Parameter(Mandatory)][string[]]$Names)
    if ($Names.Count -lt 1 -or $Names.Count -gt 150000) { throw 'Missing or oversized test discovery inventory.' }
    $prefixes = @([char[]](65..90) | ForEach-Object { "PaRuX.Server.Tests.$_" })
    $methods = [object[]]::new($prefixes.Count + 1)
    for ($i = 0; $i -lt $methods.Count; $i++) {
        $methods[$i] = [Collections.Generic.List[string]]::new()
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $Names) {
        if ([string]::IsNullOrWhiteSpace($name) -or $name.Length -gt 1024 -or
            $name -cne $name.Trim() -or [regex]::IsMatch($name, '[\x00-\x1f\x7f]')) {
            throw 'Invalid fully qualified test method.'
        }
        # Adapters may list a theory method more than once. The inventory is
        # a lower bound on cases, not a prediction of theory cardinality.
        if (-not $seen.Add($name)) { continue }
        $slot = $prefixes.Count
        for ($i = 0; $i -lt $prefixes.Count; $i++) {
            if ($name.IndexOf($prefixes[$i], [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
            if ($slot -ne $prefixes.Count) { throw 'Ambiguous test method batch.' }
            $slot = $i
        }
        $methods[$slot].Add($name)
    }
    for ($i = 0; $i -lt $prefixes.Count; $i++) {
        if ($methods[$i].Count -gt 0) {
            [pscustomobject]@{ Name = [string][char](65 + $i); Filter = "FullyQualifiedName~$($prefixes[$i])"; Expected = $methods[$i].Count; Methods = $methods[$i].ToArray() }
        }
    }
    if ($methods[-1].Count -gt 0) {
        $filter = ($prefixes | ForEach-Object { "FullyQualifiedName!~$_" }) -join '&'
        [pscustomobject]@{ Name = 'other-namespaces'; Filter = $filter; Expected = $methods[-1].Count; Methods = $methods[-1].ToArray() }
    }
}

function Read-PaRuXThrottledReport {
    param([Parameter(Mandatory)][string]$Path, [ValidateRange(1, 150000)][int]$Expected,
        [Parameter(Mandatory)][string[]]$RequiredMethods)
    if ($RequiredMethods.Count -ne $Expected) { return $null }
    $stream = $null; $algorithm = $null; $hashed = $null; $reader = $null
    try {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        # Reject redirected and storage-provider deferred reports before opening.
        if ($item.PSIsContainer -or ([int]$item.Attributes -band 0x00441400) -ne 0 -or
            $item.Length -lt 1 -or $item.Length -gt 128MB) { return $null }
        $stream = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $length = $stream.Length
        if ($length -ne $item.Length -or $length -gt 128MB) { return $null }

        # Parse and hash through the same stream. A digest from a separate
        # pathname lookup doesn't tell us which bytes supplied the XML rows.
        # Avoid allocating a separate copy of a potentially large report.
        $algorithm = [Security.Cryptography.SHA256]::Create()
        $hashed = [Security.Cryptography.CryptoStream]::new(
            $stream, $algorithm, [Security.Cryptography.CryptoStreamMode]::Read, $true)
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        $settings.MaxCharactersInDocument = $length
        $reader = [Xml.XmlReader]::Create($hashed, $settings)
        $doc = [Xml.XmlDocument]::new()
        $doc.XmlResolver = $null
        $doc.Load($reader)
        $reader.Dispose()
        $reader = $null
        if ($hashed.ReadByte() -ne -1 -or $stream.Position -ne $length -or $stream.Length -ne $length) { return $null }
        $digest = [BitConverter]::ToString($algorithm.Hash).Replace('-', '')

        $proof = Read-PaRuXTrxEvidenceDocument -Document $doc -RequiredMethods $RequiredMethods
        if ($proof.status -ne 'PASS' -or $proof.total -lt $Expected) { return $null }
        [pscustomobject]@{ Digest = $digest; Total = $proof.total; Passed = $proof.passed; Skipped = $proof.notExecuted }
    } catch { return $null }
    finally {
        if ($null -ne $reader) { $reader.Dispose() }
        if ($null -ne $hashed) { $hashed.Dispose() }
        if ($null -ne $algorithm) { $algorithm.Dispose() }
        if ($null -ne $stream) { $stream.Dispose() }
    }
}

function Test-PaRuXThrottledCheckpoint {
    param([string]$Marker, [string]$Report, [string]$Commit, $Batch, [ref]$Proof)
    if ($null -ne $Proof) { $Proof.Value = $null }
    try {
        $item = Get-Item -LiteralPath $Marker -Force -ErrorAction Stop
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
            $item.Length -lt 1 -or $item.Length -gt 2048) { return $false }
        $receipt = Get-Content -LiteralPath $Marker -Raw | ConvertFrom-Json -AsHashtable
        if ($receipt.Count -ne 5 -or $receipt.version -ne 1 -or $receipt.commit -cne $Commit -or
            $receipt.batch -cne $Batch.Name -or $receipt.expected -ne $Batch.Expected -or
            $receipt.sha256 -cnotmatch '^[A-F0-9]{64}$') { return $false }
        $actual = Read-PaRuXThrottledReport -Path $Report -Expected $Batch.Expected -RequiredMethods $Batch.Methods
        if ($null -eq $actual -or $actual.Digest -cne $receipt.sha256) { return $false }
        if ($null -ne $Proof) { $Proof.Value = $actual }
        return $true
    } catch { return $false }
}

function Write-PaRuXThrottledCheckpoint {
    param([string]$Marker, [string]$Commit, $Batch, $Proof)
    if ($Commit -cnotmatch '^[a-f0-9]{40}$' -or $Proof.Digest -cnotmatch '^[A-F0-9]{64}$') {
        throw 'Cannot save an unverified throttled test checkpoint.'
    }
    $temp = $Marker + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        @{ version = 1; commit = $Commit; batch = $Batch.Name; expected = $Batch.Expected; sha256 = $Proof.Digest } |
            ConvertTo-Json -Compress | Set-Content -LiteralPath $temp -Encoding utf8
        [IO.File]::Move($temp, $Marker)
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}


function Write-PaRuXThrottledSummary {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Summary)
    $temp = $Path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        $Summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $temp -Encoding utf8
        [IO.File]::Move($temp, $Path, $true)
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

# Aggregate only the freshly completed, exact-source child diagnostic. Individual
# TRX files are checked by the throttled runner, not independently by this summary.
function Read-PaRuXCompletedThrottleSummary {
    param([Parameter(Mandatory)][string]$Text,
        [Parameter(Mandatory)][string]$ExpectedCommit,
        [Parameter(Mandatory)][DateTimeOffset]$NotBefore,
        [string]$ExpectedInvocationId)
    try {
        if ($Text.Length -gt 262144 -or $ExpectedCommit -cnotmatch '^[0-9a-f]{40}$') { return $null }
        $summary = ConvertFrom-Json -InputObject $Text -ErrorAction Stop
        if ($PSBoundParameters.ContainsKey('ExpectedInvocationId')) {
            $identity = @($summary.PSObject.Properties | Where-Object { $_.Name -ceq 'invocationId' })
            if ($ExpectedInvocationId -cnotmatch '^[0-9a-f]{32}$' -or $identity.Count -ne 1 -or
                $identity[0].Value -isnot [string] -or $identity[0].Value -cne $ExpectedInvocationId) { return $null }
        }
        if ($summary.schemaVersion -ne 1 -or $summary.kind -cne 'server-throttled-diagnostic' -or
            $summary.sourceCommit -cne $ExpectedCommit -or $summary.cleanSource -isnot [bool] -or -not $summary.cleanSource -or
            $summary.stage -cne 'results' -or $summary.status -cnotin @('PASS', 'PASS_WITH_SKIPS') -or
            $summary.nativeHardwareAcceptance -cne 'NOT RUN') { return $null }
        if ($null -eq $summary.startedUtc -or $null -eq $summary.completedUtc -or $null -eq $summary.updatedUtc) { return $null }
        $started = [DateTimeOffset]$summary.startedUtc
        $completed = [DateTimeOffset]$summary.completedUtc
        $updated = [DateTimeOffset]$summary.updatedUtc
        if ($started -lt $NotBefore -or $completed -lt $started -or $updated -ne $completed -or
            $completed -gt [DateTimeOffset]::UtcNow) { return $null }
        $rows = @($summary.batches)
        if ($rows.Count -lt 1 -or $rows.Count -gt 27) { return $null }
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        [long]$passed = 0; [long]$skipped = 0; [long]$total = 0; [long]$discovered = 0; [int]$reused = 0
        foreach ($row in $rows) {
            if ($row.name -cnotmatch '^([A-Z]|other-namespaces)$' -or -not $seen.Add($row.name) -or
                $row.reused -isnot [bool]) { return $null }
            foreach ($value in @($row.passed, $row.skipped, $row.total, $row.expectedMethods)) {
                if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 0 -or $value -gt [int]::MaxValue) {
                    return $null
                }
            }
            $rowStatus = if ($row.skipped -gt 0) { 'PASS_WITH_SKIPS' } else { 'PASS' }
            if ($row.expectedMethods -lt 1 -or $row.total -lt $row.expectedMethods -or
                [long]$row.passed + [long]$row.skipped -ne $row.total -or $row.status -cne $rowStatus) { return $null }
            $passed += $row.passed; $skipped += $row.skipped; $total += $row.total; $discovered += $row.expectedMethods
            if ($row.reused) { $reused++ }
        }
        $status = if ($skipped -gt 0) { 'PASS_WITH_SKIPS' } else { 'PASS' }
        if ($summary.status -cne $status) { return $null }
        return [pscustomobject]@{ status = $status; passed = $passed; skipped = $skipped; total = $total
            distinctDiscoveredMethods = $discovered; reusedBatches = $reused }
    } catch { return $null }
}
