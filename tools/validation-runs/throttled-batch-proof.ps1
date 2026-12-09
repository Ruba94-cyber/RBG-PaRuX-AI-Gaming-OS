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
    try {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
            $item.Length -lt 1 -or $item.Length -gt 128MB) { return $null }
        $before = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
        if ($RequiredMethods.Count -ne $Expected) { return $null }
        $proof = Read-PaRuXTrxEvidence -Path $Path -RequiredMethods $RequiredMethods
        $after = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
        if ($before -cne $after -or $proof.status -ne 'PASS' -or $proof.total -lt $Expected) { return $null }
        [pscustomobject]@{ Digest = $after; Total = $proof.total; Passed = $proof.passed; Skipped = $proof.notExecuted }
    } catch { return $null }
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
