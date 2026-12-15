# Hermetic planner/evidence checks. Never invokes the Corporate harness.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'verify-corporate-package-local.ps1')

$windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
$base = Join-Path ([IO.Path]::GetTempPath()) ('parux-corporate-evidence-fixture-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $base
$count = 0
function Check([bool]$Condition, [string]$Label) {
    if (-not $Condition) { throw "FAIL: $Label" }
    $script:count++
}
function Check-Rejected([scriptblock]$Operation, [string]$Label) {
    $rejected = $false
    try { $null = & $Operation } catch { $rejected = $true }
    Check $rejected $Label
}

try {
    $sha = 'a' * 64
    $commit = 'b' * 40
    Assert-PaRuXCorporateInvocation $true $true $true 'C:\fixture\candidate.zip' $sha $commit 'C:\fixture\parent'
    Check-Rejected { Assert-PaRuXCorporateInvocation $false $true $true '/tmp/package.zip' $sha $commit '/tmp' } 'non-Windows blocked'
    Check-Rejected { Assert-PaRuXCorporateInvocation $true $false $true 'C:\fixture\candidate.zip' $sha $commit 'C:\fixture' } 'non-x64 blocked'
    Check-Rejected { Assert-PaRuXCorporateInvocation $true $true $false 'C:\fixture\candidate.zip' $sha $commit 'C:\fixture' } 'missing consent'
    Check-Rejected { Assert-PaRuXCorporateInvocation $true $true $true 'C:\fixture\candidate.zip' '1234' $commit 'C:\fixture' } 'missing expected hash'
    Check-Rejected { Assert-PaRuXCorporateInvocation $true $true $true 'C:\fixture\candidate.zip' $sha '' 'C:\fixture' } 'missing full commit'
    Check-Rejected { Get-PaRuXPlainCorporatePath '\\host\share\file.zip' $false $true } 'UNC refused before lookup'
    Check-Rejected { Get-PaRuXPlainCorporatePath 'C:\fixture\file.zip:other' $false $true } 'alternate stream refused before lookup'
    if (-not $windows) {
        $linked = Join-Path $base 'linked'
        $null = New-Item -Path $linked -ItemType SymbolicLink -Target $base
        Check-Rejected { Get-PaRuXPlainCorporatePath $linked $true $false } 'link refused'
        Remove-Item -LiteralPath $linked
    }

    $child = ConvertTo-PaRuXCorporateChildCommand "C:\Repo's x\measure.ps1" 'C:\fixture\candidate.zip' $sha $commit 'C:\unique\work' 'C:\unique\reports'
    Check ($child.Contains("'C:\Repo''s x\measure.ps1'")) 'quoted literal child path'
    Check ($child.Contains('-EnforceAcceptance -UnicodeSpacesPath -ReadOnlyDataRoot')) 'strict argument set'
    Check (-not $child.Contains('ExecutionPolicy') -and -not $child.Contains('RunAs')) 'no policy bypass or elevation'

    $now = [DateTime]::UtcNow
    $id = $now.ToString('yyyyMMddTHHmmssZ') + '-' + ('c' * 32)
    $baseModel = [ordered]@{
        schemaVersion = 1; runId = $id; status = 'PASS'; scope = 'synthetic-corpus offline package; clean-machine certification is separate'
        package = [ordered]@{ sha256 = $sha; manifestSourceCommit = $commit; bindingStatus = 'PASS'; exactArtifactVerified = $true; memberHashesVerified = $true }
        stages = [ordered]@{ portable_stage_killrecovery = 'PASS'; portable_stage_unicode = 'PASS'; portable_stage_readonly = 'PASS'; portable_stage_lowmemory = 'PASS' }
        acceptanceFailureCount = 0
    }
    $file = Join-Path $base "corporate-lite-measurements-$id.json"
    $canonical = $baseModel | ConvertTo-Json -Depth 5
    function Read-Fixture { Read-PaRuXCorporateLaneReceipt $base $sha $commit $now.AddMinutes(-1) $now.AddMinutes(1) $windows }
    Check-Rejected { Read-Fixture } 'zero summaries rejected'
    $canonical | Set-Content -LiteralPath $file -Encoding UTF8
    $verified = Read-Fixture
    Check ($verified.runId -ceq $id -and $verified.stages.Count -eq 4) 'exact verified receipt'
    Check ($verified.summarySha256 -ceq (Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant()) 'summary digest of actual parsed bytes'

    # Use raw JSON so a property rename does not go through PowerShell's
    # case-insensitive property API before the production reader sees it.
    foreach ($key in @('schemaVersion', 'runId', 'scope', 'status', 'acceptanceFailureCount', 'package', 'stages',
        'bindingStatus', 'exactArtifactVerified', 'sha256', 'manifestSourceCommit', 'memberHashesVerified',
        'portable_stage_killrecovery', 'portable_stage_unicode', 'portable_stage_readonly', 'portable_stage_lowmemory')) {
        $aliased = $canonical.Replace('"' + $key + '"', '"' + $key.ToUpperInvariant() + '"')
        [IO.File]::WriteAllText($file, $aliased)
        Check-Rejected { Read-Fixture } "noncanonical evidence field: $key"
    }
    # Canonical spelling is tested after JSON string decoding. Ordinary
    # unrelated extension fields are compatible.
    $escaped = $canonical.Replace('"status"', '"st\u0061tus"').TrimEnd()
    $extended = $escaped.Substring(0, $escaped.Length - 1) + ', "future": {"version": 1}}'
    [IO.File]::WriteAllText($file, $extended)
    Check ((Read-Fixture).runId -ceq $id) 'decoded canonical name and independent extension accepted'
    $canonical | Set-Content -LiteralPath $file -Encoding UTF8

    # Do not let a later canonical PASS overwrite a conflicting decoded member.
    $duplicates = @(
        @{ Label = 'duplicate summary status'; Key = '"status"'; Replacement = '"status":"FAIL","status"' },
        @{ Label = 'duplicate package group'; Key = '"package"'; Replacement = '"package":{},"package"' },
        @{ Label = 'duplicate stages group'; Key = '"stages"'; Replacement = '"stages":{},"stages"' },
        @{ Label = 'duplicate package verification'; Key = '"memberHashesVerified"'; Replacement = '"memberHashesVerified":false,"memberHashesVerified"' },
        @{ Label = 'duplicate low-memory stage'; Key = '"portable_stage_lowmemory"'; Replacement = '"portable_stage_lowmemory":"NOT RUN","portable_stage_lowmemory"' },
        @{ Label = 'escaped duplicate summary status'; Key = '"status"'; Replacement = '"st\u0061tus":"FAIL","status"' },
        @{ Label = 'escaped duplicate package verification'; Key = '"memberHashesVerified"'; Replacement = '"memberHashesVerifi\u0065d":false,"memberHashesVerified"' },
        @{ Label = 'last escaped duplicate low-memory stage'; Key = '"portable_stage_lowmemory"'; Replacement = '"portable_stage_lowmemory":"NOT RUN","portable_stage_lowmem\u006fry"' },
        @{ Label = 'identical duplicate status'; Key = '"status"'; Replacement = '"status":"PASS","status"' }
    )
    foreach ($case in $duplicates) {
        [IO.File]::WriteAllText($file, $canonical.Replace($case.Key, $case.Replacement))
        Check-Rejected { Read-Fixture } $case.Label
    }
    [IO.File]::WriteAllText($file, "[$canonical]")
    Check-Rejected { Read-Fixture } 'singleton array is not a summary object'
    [IO.File]::WriteAllText($file, ([regex]::Replace($canonical, '("package"\s*:\s*)(\{[^{}]*\})', '$1[$2]')))
    Check-Rejected { Read-Fixture } 'package group must be one object'
    $deep = $canonical.TrimEnd()
    $deep = $deep.Substring(0, $deep.Length - 1) + ', "future":' + ('[' * 64) + '0' + (']' * 64) + '}'
    [IO.File]::WriteAllText($file, $deep)
    Check-Rejected { Read-Fixture } 'extension over bounded JSON depth'
    $independent = $canonical.TrimEnd()
    $independent = $independent.Substring(0, $independent.Length - 1) +
        ', "future": [{"status":"not a receipt","package":{"sha256":"unrelated"}},{"memberHashesVerified":false}]}'
    [IO.File]::WriteAllText($file, $independent)
    Check ((Read-Fixture).runId -ceq $id) 'same names in independent additive extension do not count as evidence'
    $canonical | Set-Content -LiteralPath $file -Encoding UTF8

    $extra = Join-Path $base 'corporate-lite-measurements-extra.json'
    $canonical | Set-Content -LiteralPath $extra -Encoding UTF8
    Check-Rejected { Read-Fixture } 'ambiguous summaries rejected'
    Remove-Item -LiteralPath $extra
    Check-Rejected { Read-PaRuXCorporateLaneReceipt $base $sha $commit $now.AddMinutes(1) $now.AddMinutes(2) $windows } 'stale timestamp'
    Check-Rejected { Read-PaRuXCorporateLaneReceipt $base ('d' * 64) $commit $now.AddMinutes(-1) $now.AddMinutes(1) $windows } 'wrong ZIP'
    Check-Rejected { Read-PaRuXCorporateLaneReceipt $base $sha ('d' * 40) $now.AddMinutes(-1) $now.AddMinutes(1) $windows } 'wrong source'
    (($canonical | ConvertFrom-Json) | ForEach-Object { $_.status = 'FAIL'; $_ }) | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file -Encoding UTF8
    Check-Rejected { Read-Fixture } 'failed result'
    (($canonical | ConvertFrom-Json) | ForEach-Object { $_.stages.portable_stage_lowmemory = 'NOT RUN'; $_ }) |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file -Encoding UTF8
    Check-Rejected { Read-Fixture } 'missing low-memory proof'
    (($canonical | ConvertFrom-Json) | ForEach-Object { $_.package.exactArtifactVerified = 'true'; $_ }) |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file -Encoding UTF8
    Check-Rejected { Read-Fixture } 'non-boolean exact binding'
    foreach ($value in @($null, $false, 'true', 1)) {
        $altered = $canonical | ConvertFrom-Json
        $altered.package.memberHashesVerified = $value
        $altered | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file -Encoding UTF8
        Check-Rejected { Read-Fixture } 'unverified or non-boolean member hash evidence'
    }
    $altered = $canonical | ConvertFrom-Json
    $altered.package.PSObject.Properties.Remove('memberHashesVerified')
    $altered | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file -Encoding UTF8
    Check-Rejected { Read-Fixture } 'older outer-only receipt'
    # PowerShell comparison operators filter arrays rather than returning a
    # scalar inequality. Arrays of only matching values could look like PASS.
    foreach ($field in @('scope', 'status', 'bindingStatus', 'sha256', 'manifestSourceCommit', 'portable_stage_lowmemory')) {
        foreach ($length in @(1, 2)) {
            $altered = $canonical | ConvertFrom-Json
            $object = if ($field -in @('scope', 'status')) { $altered }
                elseif ($field -eq 'portable_stage_lowmemory') { $altered.stages }
                else { $altered.package }
            $property = $object.PSObject.Properties[$field]
            $property.Value = @($property.Value) * $length
            $altered | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file -Encoding UTF8
            Check-Rejected { Read-Fixture } "array instead of exact scalar: $field ($length)"
        }
    }
    $altered = $canonical | ConvertFrom-Json
    $altered.runId = $now.ToString('yyyyMMddTHHmmssZ') + '-' + ('0' * 32)
    Remove-Item -LiteralPath $file
    $placeholderFile = Join-Path $base ('corporate-lite-measurements-' + $altered.runId + '.json')
    $altered | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $placeholderFile -Encoding UTF8
    Check-Rejected { Read-Fixture } 'placeholder execution identity'
    Remove-Item -LiteralPath $placeholderFile
    ('x' * 65537) | Set-Content -LiteralPath $file -Encoding UTF8
    Check-Rejected { Read-Fixture } 'oversized summary'
    $canonicalPrereq = '{"schemaVersion":2,"scope":"prerequisite inventory only","platform":"Win32NT","nativeTests":"NOT RUN","windows":{"architecture":"AMD64","nativeAmd64Runner":"OBSERVED NATIVE AMD64"}}'
    $validPrereq = New-PaRuXCorporatePrerequisiteEvidence $canonicalPrereq
    Assert-PaRuXCorporatePrerequisiteRecord $validPrereq.bytes
    foreach ($bad in @(
        $canonicalPrereq.Replace('"schemaVersion":2', '"schemaVersion":1'),
        $canonicalPrereq.Replace('"schemaVersion":2', '"schemaVersion":"2"'),
        $canonicalPrereq.Replace('"Win32NT"', '"Unix"'),
        $canonicalPrereq.Replace('"AMD64"', '"ARM64"'),
        $canonicalPrereq.Replace('"OBSERVED NATIVE AMD64"', '"NOT OBSERVED"'),
        $canonicalPrereq.Replace('"architecture":', '"Architecture":'),
        $canonicalPrereq.Replace('"architecture":"AMD64"', '"architecture":"AMD64","architecture":"AMD64"'),
        $canonicalPrereq.Replace('"nativeTests":"NOT RUN"', '"nativeTests":"PASS"')
    )) {
        $badEvidence = New-PaRuXCorporatePrerequisiteEvidence $bad
        Check-Rejected { Assert-PaRuXCorporatePrerequisiteRecord $badEvidence.bytes } 'incompatible or ambiguous prerequisite evidence rejected'
    }

    foreach ($extension in @(
        '{"valid":true}',
        '{"":{"notRepresentable":true}}',
        '{"Label":1,"label":2}',
        (('[' * 32) + '"leaf"' + (']' * 32))
    )) {
        $raw = $canonicalPrereq.Insert(1, '"diagnostic":' + $extension + ',')
        $evidence = New-PaRuXCorporatePrerequisiteEvidence $raw
        if ($extension -ceq '{"valid":true}') { Assert-PaRuXCorporatePrerequisiteRecord $evidence.bytes }
        else { Check-Rejected { Assert-PaRuXCorporatePrerequisiteRecord $evidence.bytes } 'unrepresentable prerequisite diagnostic rejected' }
    }

    $inventoryText = '{"scope":"prerequisite inventory only","nativeTests":"NOT RUN","fixture":"è"}'
    $inventoryEvidence = New-PaRuXCorporatePrerequisiteEvidence $inventoryText
    $inventoryPath = Join-Path $base 'prerequisites.json'
    [IO.File]::WriteAllBytes($inventoryPath, $inventoryEvidence.bytes)
    Check (([IO.File]::ReadAllText($inventoryPath) -ceq $inventoryText)) 'prerequisite receipt retains exact UTF-8 contents'
    Check (((Get-FileHash -LiteralPath $inventoryPath).Hash.ToLowerInvariant() -ceq $inventoryEvidence.sha256)) 'prerequisite receipt binds written bytes'
    Check-Rejected { New-PaRuXCorporatePrerequisiteEvidence ('x' * 65537) } 'oversized prerequisite inventory rejected'
    Write-Host "PASS: $count Corporate package planner/receipt assertions."
} finally { Remove-Item -LiteralPath $base -Recurse -Force }
