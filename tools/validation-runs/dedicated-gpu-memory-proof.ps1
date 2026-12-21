# The only two native targets: the existing physical DXGI/PDH observations.
$script:PaRuXDedicatedGpuVariable = 'PARUX_TEST_DEDICATED_GPU_MEMORY'

function Get-PaRuXDedicatedGpuSpec {
    param([Parameter(Mandatory)][ValidateSet('AMD', 'Intel')][string]$Vendor)
    $name = $Vendor.ToLowerInvariant()
    [pscustomobject]@{
        Vendor = $name
        Method = "PaRuX.Server.Tests.DiscreteGpuMemoryAcceptanceTests.Native_${name}_dedicated_memory_is_observed_twice"
    }
}

function Get-PaRuXDedicatedGpuBatch {
    param([Parameter(Mandatory)]$Spec, [Parameter(Mandatory)][string[]]$Names)
    if ($Names.Count -gt 150000 -or @($Names -ceq $Spec.Method).Count -ne 1) {
        throw 'The requested physical dedicated-memory test was not discovered exactly once.'
    }
    [pscustomobject]@{
        Name = "dedicated-gpu-$($Spec.Vendor)"; Filter = "FullyQualifiedName=$($Spec.Method)"
        Expected = 1; Methods = [string[]]@($Spec.Method)
    }
}

function Read-PaRuXDedicatedGpuObservations {
    param([string]$Text, [string]$Vendor, [DateTimeOffset]$Start, [DateTimeOffset]$Finish)
    if ($Text.Length -gt 8192 -or $Vendor -cnotin @('amd', 'intel')) { return $null }
    $lines = @($Text -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })
    # VSTest/xUnit may place its fixed Output: heading before captured lines.
    if ($lines.Count -eq 3 -and $lines[0] -ceq 'Output:') { $lines = @($lines[1], $lines[2]) }
    if ($lines.Count -ne 2) { return $null }
    $fields = @('vendor', 'SampledUtc', 'DedicatedBytes', 'BudgetBytes', 'CurrentUsageBytes', 'SystemDedicatedUsageBytes')
    $priorAt = $null
    [long]$priorCapacity = 0
    foreach ($line in $lines) {
        $json = [Text.Json.JsonDocument]::Parse($line)
        try {
            if ($json.RootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) { return $null }
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            $values = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
            foreach ($member in $json.RootElement.EnumerateObject()) {
                if ($member.Name -cnotin $fields -or -not $seen.Add($member.Name)) { return $null }
                if ($member.Name -cin @('vendor', 'SampledUtc')) {
                    if ($member.Value.ValueKind -ne [Text.Json.JsonValueKind]::String) { return $null }
                    $values.Add($member.Name, $member.Value.GetString())
                } else {
                    [long]$bytes = 0
                    if ($member.Value.ValueKind -ne [Text.Json.JsonValueKind]::Number -or
                        -not $member.Value.TryGetInt64([ref]$bytes)) { return $null }
                    $values.Add($member.Name, $bytes)
                }
            }
            if ($seen.Count -ne $fields.Count -or $values['vendor'] -cne $Vendor) { return $null }
            $stamp = $values['SampledUtc']
            $instant = [DateTimeOffset]::MinValue
            if ($stamp -cnotmatch '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?Z\z' -or
                -not [DateTimeOffset]::TryParseExact($stamp,
                    [string[]]@("yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"),
                    [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$instant) -or
                $instant -lt $Start -or $instant -gt $Finish -or ($null -ne $priorAt -and $instant -le $priorAt)) {
                return $null
            }
            # Mirror the assertions of the native test. The OS budget is not
            # assumed to equal capacity or system-wide usage. Preserve zero.
            $capacity = $values['DedicatedBytes']
            $processUsage = $values['CurrentUsageBytes']
            $systemUsage = $values['SystemDedicatedUsageBytes']
            if ($capacity -le 2GB -or ($null -ne $priorAt -and $capacity -ne $priorCapacity) -or
                $values['BudgetBytes'] -le 0 -or $processUsage -lt 0 -or $systemUsage -lt $processUsage -or
                $systemUsage -gt $capacity) { return $null }
            $priorCapacity = $capacity
            $priorAt = $instant
        } finally { $json.Dispose() }
    }
    return $true
}

function Read-PaRuXDedicatedGpuProof {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Spec,
        [Parameter(Mandatory)][DateTimeOffset]$InvocationStart,
        [Parameter(Mandatory)][DateTimeOffset]$InvocationFinish)
    try {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        $writtenUtc = [DateTimeOffset]$item.LastWriteTimeUtc
        if ($item -isnot [IO.FileInfo] -or ($item.Attributes -band 0x00441440) -ne 0 -or
            $item.Length -lt 1 -or $item.Length -gt 1MB -or $InvocationStart -ge $InvocationFinish -or
            $writtenUtc -lt $InvocationStart -or $writtenUtc -gt $InvocationFinish) { return $null }
        # The test outcome, native rows and digest must come from the same
        # bounded snapshot, not multiple reopens of the expected TRX path.
        $stream = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            $inputReader = [IO.BinaryReader]::new($stream)
            try { $bytes = $inputReader.ReadBytes(1MB + 1) } finally { $inputReader.Dispose() }
        } finally { $stream.Dispose() }
        if ($bytes.Length -ne $item.Length -or $bytes.Length -gt 1MB) { return $null }
        $input = [IO.MemoryStream]::new($bytes, $false)
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        $settings.MaxCharactersInDocument = 1MB
        $reader = [Xml.XmlReader]::Create($input, $settings)
        try {
            $doc = [Xml.XmlDocument]::new()
            $doc.XmlResolver = $null
            $doc.Load($reader)
        } finally { $reader.Dispose(); $input.Dispose() }
        $proof = Read-PaRuXTrxEvidenceDocument -Document $doc -RequiredTests @($Spec.Method) -RequiredMethods @($Spec.Method)
        if ($proof.status -cne 'PASS' -or $proof.total -ne 1 -or $proof.passed -ne 1 -or $proof.notExecuted -ne 0) { return $null }

        $namespace = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
        $ns = [Xml.XmlNamespaceManager]::new($doc.NameTable)
        $ns.AddNamespace('trx', $namespace)
        $row = $doc.SelectSingleNode('/trx:TestRun/trx:Results/trx:UnitTestResult', $ns)
        Assert-PaRuXTrxCanonicalChildren $row @('Output', 'InnerResults') $namespace
        $output = $row.SelectNodes('trx:Output', $ns)
        if ($output.Count -ne 1 -or $null -ne $row.SelectSingleNode('trx:InnerResults', $ns)) { return $null }
        Assert-PaRuXTrxCanonicalChildren $output[0] @('StdOut', 'ErrorInfo') $namespace
        $stdout = $output[0].SelectNodes('trx:StdOut', $ns)
        if ($stdout.Count -ne 1 -or $null -ne $output[0].SelectSingleNode('trx:ErrorInfo', $ns)) { return $null }
        foreach ($node in $stdout[0].ChildNodes) {
            if ($node.NodeType -notin @([Xml.XmlNodeType]::Text, [Xml.XmlNodeType]::CDATA,
                [Xml.XmlNodeType]::Whitespace, [Xml.XmlNodeType]::SignificantWhitespace)) { return $null }
        }
        if (-not (Read-PaRuXDedicatedGpuObservations $stdout[0].InnerText $Spec.Vendor $InvocationStart $InvocationFinish)) { return $null }
        $after = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if ($after -isnot [IO.FileInfo] -or ($after.Attributes -band 0x00441440) -ne 0 -or
            $after.Length -ne $item.Length -or $after.LastWriteTimeUtc -ne $item.LastWriteTimeUtc -or
            $after.CreationTimeUtc -ne $item.CreationTimeUtc) { return $null }
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$bytes))
        [pscustomobject]@{ Digest = $digest; Total = 1; Passed = 1; Skipped = 0 }
    } catch { return $null }
}
