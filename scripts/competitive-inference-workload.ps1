# Shared, versioned finite-integer-sequence-v1 workload for v17 receipts.
# Preserve these rendered bytes for historical v17 receipt review.
# All approximate context labels share one fixed prefix, repeated unit and
# output instruction. The effective repetition count identifies the exact
# prompt bytes for this campaign, not an actual provider token count.
function Get-ReferenceSequenceLength([int]$outputLimit) {
    return [int][Math]::Max(12, [Math]::Floor($outputLimit / 5.0))
}

function Get-ContextPromptShape([int]$targetTokens, [int]$sequenceLength) {
    $prefix = 'PaRuX competitive long-context benchmark. Preserve beginning marker BEGIN-314159 and ending marker END-271828. '
    $unit = 'Local inference must preserve constraints, evidence, ordering and exact state across a long context. '
    $suffix = " END-271828. Write the integers from 1 through $sequenceLength, inclusive, in increasing order and stop after $sequenceLength. Use commas only as separators, with no spaces, prose or trailing comma."
    $targetChars = [Math]::Max(1024, [long]$targetTokens * 4)
    $available = $targetChars - $prefix.Length - $suffix.Length - 1
    $repetitions = [int][Math]::Max(0, [Math]::Floor($available / $unit.Length))
    return [pscustomobject]@{prefix=$prefix; unit=$unit; suffix=$suffix; repetitions=$repetitions}
}

function New-ContextPrompt([int]$targetTokens, [int]$sequenceLength) {
    $shape = Get-ContextPromptShape $targetTokens $sequenceLength
    $builder = New-Object System.Text.StringBuilder
    [void]$builder.Append($shape.prefix)
    for ($i=0; $i -lt $shape.repetitions; $i++) { [void]$builder.Append($shape.unit) }
    [void]$builder.Append($shape.suffix)
    return $builder.ToString()
}

function Assert-CompetitiveWorkloadSchedule([int[]]$contexts, [int[]]$parallelism, [int]$outputLimit) {
    if ($null -eq $contexts -or $contexts.Count -lt 1 -or $contexts.Count -gt 32 -or
        $null -eq $parallelism -or $parallelism.Count -lt 1 -or $parallelism.Count -gt 64) {
        throw 'Specify 1 to 32 context targets and 1 to 64 distinct concurrency levels.'
    }
    $contextLabels = [System.Collections.Generic.HashSet[int]]::new()
    $effectivePrompts = [System.Collections.Generic.HashSet[int]]::new()
    $sequenceLength = Get-ReferenceSequenceLength $outputLimit
    foreach ($context in $contexts) {
        if ($context -lt 1 -or $context -gt 1048576) {
            throw 'Each approximate context target must be from 1 through 1048576.'
        }
        if (-not $contextLabels.Add($context)) { throw "Duplicate context target: $context." }
        $shape = Get-ContextPromptShape $context $sequenceLength
        if (-not $effectivePrompts.Add($shape.repetitions)) {
            throw "Context target $context generates the same exact workload as an earlier target. Choose more widely spaced targets."
        }
    }
    $concurrencyLevels = [System.Collections.Generic.HashSet[int]]::new()
    foreach ($level in $parallelism) {
        if ($level -lt 1 -or $level -gt 64) { throw 'Each concurrency level must be from 1 through 64.' }
        if (-not $concurrencyLevels.Add($level)) { throw "Duplicate concurrency level: $level." }
    }
}

function Get-FrozenPromptDigests([int[]]$contexts, [int]$outputLimit) {
    $sequenceLength = Get-ReferenceSequenceLength $outputLimit
    $digests = @{}
    foreach ($context in $contexts) {
        $prompt = New-ContextPrompt $context $sequenceLength
        $digests[$context] = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData(
            [Text.Encoding]::UTF8.GetBytes($prompt))).ToLowerInvariant()
    }
    return $digests
}

# Only for validated HTTP(S) chat completion targets: no DNS or listener probe.
# Multiple paths or schemes at one canonical loopback address and effective
# port cannot attest distinct stacks. Keep exact URI comparison for other
# targets; even a distinct key proves targets, not separate runtimes.
function Get-CompetitiveTargetIdentity([Uri]$uri, [string]$canonicalPath) {
    $hostName = $uri.IdnHost.TrimEnd('.').ToLowerInvariant()
    $ip = $null
    if ([Net.IPAddress]::TryParse($hostName, [ref]$ip)) {
        if ($ip.IsIPv4MappedToIPv6) { $ip = $ip.MapToIPv4() }
        $hostName = if ([Net.IPAddress]::IsLoopback($ip)) { 'localhost' } else { $ip.ToString() }
    }
    if ($hostName -ceq 'localhost') { return "loopback-listener|$($uri.Port)" }
    return ($uri.Scheme, $hostName, $uri.Port, $canonicalPath -join '|')
}
