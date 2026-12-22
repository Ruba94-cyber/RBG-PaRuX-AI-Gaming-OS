# Review owner-recorded native FlaUI evidence without changing the monitor or running the app.
[CmdletBinding(DefaultParameterSetName = 'Matrix')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Matrix', Position = 0)][string]$Scale100Trx,
    [Parameter(Mandatory, ParameterSetName = 'Matrix', Position = 1)][string]$Scale125Trx,
    [Parameter(Mandatory, ParameterSetName = 'Matrix', Position = 2)][string]$Scale150Trx,
    [Parameter(ParameterSetName = 'Matrix')][string[]]$CaptureReceipts,
    [Parameter(ParameterSetName = 'Matrix')][ValidatePattern('^[0-9a-f]{40}$')][string]$ExactCaptureSourceCommit,
    [Parameter(ParameterSetName = 'Matrix')][string]$CaptureNotBeforeUtc,
    [Parameter(Mandatory, ParameterSetName = 'SingleScale')]
    [ValidateSet('100', '125', '150')][string]$SingleScale,
    [Parameter(Mandatory, ParameterSetName = 'SingleScale')][string]$ScaleTrx
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'read-trx-evidence.ps1')

$expectedCases = @{
    Every_workspace_is_reachable_by_mouse_and_keyboard_at_each_window_size = @{
        Cases = @{ narrow = '560x560'; compact = '800x720'; wide = '1400x900' }
        Phases = @('after initial resize', 'after advanced resize', 'after keyboard traversal')
    }
    Collapsed_navigation_pane_keeps_every_workspace_reachable_and_can_be_reopened = @{
        Cases = @{ tiny = '420x480'; compact = '800x720' }
        Phases = @('after initial resize', 'after focusing composer', 'after focusing history search', 'after reopening pane')
        LegacyPhases = @('after initial resize', 'after reopening pane')
        FocusPhaseIndex = 3
    }
    Corporate_workspaces_are_reachable_in_the_same_window_matrix = @{
        Cases = @{ narrow = '560x560'; compact = '800x720'; wide = '1400x900' }
        Phases = @('after Corporate resize', 'after Corporate keyboard traversal')
    }
}
$boundedTrxBytes = 2MB
$numberOfCases = 8

function Read-DpiEvidenceGuid([string]$Text) {
    $id = [Guid]::Empty
    if ($Text.Length -ne 36 -or ![Guid]::TryParseExact($Text, 'D', [ref]$id) -or $id -eq [Guid]::Empty) {
        throw 'Missing or invalid native DPI report identity.'
    }
    return $id
}

# TRX producer wall-clock times are consistently interpreted by their
# explicit offset, never the timezone of the machine reading the report.
function Read-DpiEvidenceTime([string]$Text) {
    $time = [DateTimeOffset]::MinValue
    if ($Text -cnotmatch '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z' -or
        $Text.EndsWith('-00:00', [StringComparison]::Ordinal) -or
        -not [DateTimeOffset]::TryParse($Text, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None, [ref]$time)) {
        throw 'Missing or invalid timezone-qualified native DPI timestamp.'
    }
    return $time
}

function Assert-DpiTimingFields([Xml.XmlElement]$Element, [string[]]$Names) {
    foreach ($attribute in $Element.Attributes) {
        if ($attribute.LocalName -iin $Names -and
            ($attribute.Name -cnotin $Names -or $attribute.NamespaceURI -cne '')) {
            throw 'Ambiguous native DPI timing field.'
        }
    }
}

# Inspect attributes from the local volume root downward, before opening
# any candidate bytes. A leaf-only check would follow a linked parent.
function Get-PlainDpiEvidenceFile([string]$Path) {
    $location = $ExecutionContext.SessionState.Path.CurrentFileSystemLocation
    $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
    if ($Path -match '[\x00-\x1f]' -or $Path.StartsWith('\\') -or $Path.StartsWith('//') -or
        ($windows -and $Path -match '^[A-Za-z]:(?![\\/])')) {
        throw 'A plain local TRX path is required.'
    }
    $full = [IO.Path]::GetFullPath($Path, $location.ProviderPath)
    if ($windows -and ($full -notmatch '^[A-Za-z]:[\\/]' -or $full.Substring(2).Contains(':'))) {
        throw 'A plain local TRX path is required.'
    }
    $root = [IO.Path]::GetPathRoot($full)
    if ($windows -and [IO.DriveInfo]::new($root).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'A plain local TRX path is required.'
    }
    $unavailable = [IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor 0x00440000
    $parents = [Collections.Generic.Stack[string]]::new()
    for ($parent = [IO.DirectoryInfo]::new($full).Parent; $null -ne $parent; $parent = $parent.Parent) {
        $parents.Push($parent.FullName)
    }
    while ($parents.Count -gt 0) {
        $item = Get-Item -LiteralPath ($parents.Pop()) -Force -ErrorAction Stop
        if ($item -isnot [IO.DirectoryInfo] -or ($item.Attributes -band $unavailable)) {
            throw 'Linked, unavailable or non-directory TRX input ancestor.'
        }
    }
    $item = Get-Item -LiteralPath $full -Force -ErrorAction Stop
    if ($item -isnot [IO.FileInfo] -or ($item.Attributes -band $unavailable)) {
        throw 'Linked, unavailable or non-file TRX input.'
    }
    return $item
}

# Capture receipts are bounded declarations from the owner-run wrapper.
# Read exactly one held local JSON snapshot per reviewed scale.
function Read-DpiCaptureJson([string]$Path) {
    $file = Get-PlainDpiEvidenceFile $Path
    if ($file.Extension -ine '.json' -or $file.Length -lt 1 -or $file.Length -gt 16KB) {
        throw 'Expected an ordinary bounded DPI capture receipt.'
    }
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $length = $stream.Length
        if ($length -ne $file.Length -or $length -gt 16KB) { throw 'DPI capture receipt changed.' }
        $bytes = [byte[]]::new([int]$length)
        for ($offset = 0; $offset -lt $bytes.Length; $offset += $read) {
            $read = $stream.Read($bytes, $offset, $bytes.Length - $offset)
            if ($read -le 0) { throw 'DPI capture receipt ended before its declared length.' }
        }
        if ($stream.ReadByte() -ne -1 -or $stream.Length -ne $length) { throw 'DPI capture receipt changed.' }
        $text = [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
        $options = [System.Text.Json.JsonDocumentOptions]::new()
        $options.MaxDepth = 8
        return [System.Text.Json.JsonDocument]::Parse($text, $options)
    } finally { $stream.Dispose() }
}

function Get-DpiCaptureMembers([System.Text.Json.JsonElement]$Element, [string[]]$Expected) {
    if ($Element.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) {
        throw 'Expected a DPI capture receipt object.'
    }
    $fields = [Collections.Generic.Dictionary[string,System.Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
    foreach ($pair in $Element.EnumerateObject()) {
        if ($pair.Name -cnotin $Expected -or -not $fields.TryAdd($pair.Name, $pair.Value)) {
            throw 'Unexpected or ambiguous DPI capture receipt field.'
        }
    }
    if ($fields.Count -ne $Expected.Count) { throw 'Incomplete DPI capture receipt.' }
    return ,$fields
}

function Get-DpiCaptureDigest([System.Text.Json.JsonElement]$Item) {
    $value = $Item.GetString()
    if ($value -cnotmatch '\A[0-9a-f]{64}\z') { throw 'Invalid DPI capture file digest.' }
    return $value
}

function Assert-DpiExactCaptureStack([string[]]$Paths, [string]$Commit, [string]$NotBeforeUtc, [object[]]$Records) {
    if ($null -eq $Paths -or $Paths.Count -ne 3 -or $Commit -cnotmatch '\A[0-9a-f]{40}\z') {
        throw 'Provide three scale capture receipts and the independently reviewed source commit.'
    }
    $notBefore = Read-DpiEvidenceTime $NotBeforeUtc
    $now = [DateTimeOffset]::UtcNow
    $seen = [Collections.Generic.HashSet[int]]::new()
    $common = $null
    foreach ($path in $Paths) {
        $document = Read-DpiCaptureJson $path
        try {
            $receipt = Get-DpiCaptureMembers $document.RootElement @(
                'schemaVersion', 'status', 'matrix', 'cleanSourceCommitObservedBeforeAndAfter',
                'artifactSourceIndependentlyAttested', 'scaleReceipt', 'prebuiltUiAssemblySha256', 'prebuiltCoreFiles')
            if ($receipt['schemaVersion'].GetInt32() -ne 2 -or
                $receipt['status'].GetString() -cne 'SINGLE_SCALE_EVIDENCE_REVIEWED' -or
                $receipt['matrix'].GetString() -cne 'NOT RUN' -or
                $receipt['artifactSourceIndependentlyAttested'].ValueKind -ne [System.Text.Json.JsonValueKind]::False -or
                $receipt['cleanSourceCommitObservedBeforeAndAfter'].GetString() -cne $Commit) {
                throw 'DPI capture must declare the exact reviewed source and scoped capture status.'
            }
            $case = Get-DpiCaptureMembers $receipt['scaleReceipt'] @(
                'observedDesktopFiles', 'scalePercent', 'observedDpi', 'cases', 'trxSha256',
                'historySearchFocusCases', 'runStartedUtc', 'runFinishedUtc')
            $scale = $case['scalePercent'].GetInt32()
            $scaleMatches = @($Records | Where-Object { $_.scalePercent -eq $scale })
            if ($scaleMatches.Count -ne 1 -or -not $seen.Add($scale)) { throw 'Missing or repeated DPI capture scale.' }
            $record = $scaleMatches[0]
            if ((Read-DpiEvidenceTime $record.runStartedUtc) -lt $notBefore -or
                (Read-DpiEvidenceTime $record.runFinishedUtc) -gt $now) {
                throw 'A DPI capture falls outside the reviewed acceptance window.'
            }
            $desktop = Get-DpiCaptureMembers $case['observedDesktopFiles'] @('executableSha256', 'assemblySha256')
            if ($case['observedDpi'].GetInt32() -ne $record.observedDpi -or $case['cases'].GetInt32() -ne $record.cases -or
                $case['historySearchFocusCases'].GetInt32() -ne $record.historySearchFocusCases -or
                (Get-DpiCaptureDigest $case['trxSha256']) -cne $record.trxSha256 -or
                (Read-DpiEvidenceTime $case['runStartedUtc'].GetString()) -ne (Read-DpiEvidenceTime $record.runStartedUtc) -or
                (Read-DpiEvidenceTime $case['runFinishedUtc'].GetString()) -ne (Read-DpiEvidenceTime $record.runFinishedUtc) -or
                (Get-DpiCaptureDigest $desktop['executableSha256']) -cne $record.observedDesktopFiles.executableSha256 -or
                (Get-DpiCaptureDigest $desktop['assemblySha256']) -cne $record.observedDesktopFiles.assemblySha256) {
                throw 'DPI capture receipt does not match the reviewed TRX scope, bytes or timing.'
            }
            $fields = @('executableSha256', 'assemblySha256', 'depsSha256', 'runtimeConfigSha256')
            $core = Get-DpiCaptureMembers $receipt['prebuiltCoreFiles'] $fields
            $digests = @((Get-DpiCaptureDigest $receipt['prebuiltUiAssemblySha256']))
            foreach ($field in $fields) { $digests += Get-DpiCaptureDigest $core[$field] }
            $stack = $digests -join ':'
            if ($null -eq $common) { $common = $stack }
            elseif ($common -cne $stack) { throw 'DPI capture receipts mix declared Core or UI test artifacts.' }
        } finally { $document.Dispose() }
    }
    if ($seen.Count -ne $Records.Count) { throw 'DPI capture inventory does not cover the matrix.' }
}

function Read-ScaleDpiEvidence([string]$Path, [int]$Scale, [int]$ExpectedDpi,
    [Collections.Generic.HashSet[Guid]]$SeenRuns,
    [Collections.Generic.HashSet[Guid]]$SeenExecutions) {
    $file = Get-PlainDpiEvidenceFile $Path
    if ($file.Length -lt 1 -or $file.Length -gt $boundedTrxBytes) { throw 'Invalid bounded TRX input.' }
    # Take one byte-bounded snapshot under a read lease. The result
    # counters, phase observations and digest all refer to these bytes.
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $length = $stream.Length
        if ($length -lt 1 -or $length -gt $boundedTrxBytes) { throw 'Invalid bounded TRX snapshot.' }
        $bytes = [byte[]]::new([int]$length)
        for ($offset = 0; $offset -lt $bytes.Length; $offset += $read) {
            $read = $stream.Read($bytes, $offset, $bytes.Length - $offset)
            if ($read -le 0) { throw 'TRX evidence ended while reading.' }
        }
        if ($stream.ReadByte() -ne -1) { throw 'TRX evidence changed while reading.' }
    } finally { $stream.Dispose() }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $digest = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }

    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.MaxCharactersInDocument = $boundedTrxBytes
    $buffer = [IO.MemoryStream]::new($bytes, $false)
    try {
        $reader = [Xml.XmlReader]::Create($buffer, $settings)
        try {
            $doc = [Xml.XmlDocument]::new()
            $doc.XmlResolver = $null
            $doc.Load($reader)
        } finally { $reader.Dispose() }
    } finally { $buffer.Dispose() }

    $proof = Read-PaRuXTrxEvidenceDocument -Document $doc -RequiredClasses @('NavigationLayoutReachabilityTests')
    if ($proof.status -cne 'PASS' -or $proof.total -ne $numberOfCases -or $proof.passed -ne $numberOfCases -or
        $proof.notExecuted -ne 0) { throw 'Expected exactly eight passing native DPI case rows.' }

    $ns = [Xml.XmlNamespaceManager]::new($doc.NameTable)
    $ns.AddNamespace('trx', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
    # Correlate three declared test executions, not just three files. Rewriting
    # scale output in a copied report cannot make its execution ID independent.
    # This evidence is self-reported: do not expose the ID or attest the host.
    $run = $doc.SelectSingleNode('/trx:TestRun', $ns)
    if ($null -ne $run) { Assert-PaRuXTrxCanonicalAttributes $run @('id') }
    $id = [Guid]::Empty
    if ($null -eq $run -or ![Guid]::TryParseExact($run.GetAttribute('id'), 'D', [ref]$id) -or
        $id -eq [Guid]::Empty -or !$SeenRuns.Add($id)) {
        throw 'Missing, invalid or reused native DPI test run identity.'
    }
    $records = $doc.SelectNodes('/trx:TestRun/trx:Results/trx:UnitTestResult[@outcome="Passed"]', $ns)
    $times = $run.SelectNodes('trx:Times', $ns)
    foreach ($child in $run.ChildNodes) {
        if ($child -is [Xml.XmlElement] -and $child.LocalName -ieq 'Times' -and
            ($child.LocalName -cne 'Times' -or $child.NamespaceURI -cne $ns.LookupNamespace('trx'))) {
            throw 'Ambiguous native DPI run times.'
        }
    }
    if ($times.Count -gt 1) { throw 'Duplicate native DPI run times.' }
    $declaredStart = $null
    $declaredFinish = $null
    if ($times.Count -eq 1) {
        Assert-DpiTimingFields $times[0] @('start', 'finish')
        # VSTest writes creation/queuing when it creates the report; those
        # fields need not precede the actual recorded start of the run.
        $declaredStart = Read-DpiEvidenceTime ($times[0].GetAttribute('start'))
        $declaredFinish = Read-DpiEvidenceTime ($times[0].GetAttribute('finish'))
        if ($declaredStart -ge $declaredFinish) { throw 'Invalid native DPI run interval.' }
    }
    $declaredHost = $null
    $hostCases = 0
    $caseIntervals = [Collections.Generic.List[object]]::new()
    foreach ($row in $records) {
        Assert-DpiTimingFields $row @('startTime', 'endTime')
        # The TRX row owns the reported test host. It is not necessarily the
        # report writer's computer or an independently attested machine.
        foreach ($attribute in $row.Attributes) {
            if ($attribute.LocalName -ieq 'computerName' -and
                ($attribute.Name -cne 'computerName' -or $attribute.NamespaceURI -cne '')) {
                throw 'Ambiguous declared native DPI test host field.'
            }
        }
        if ($row.HasAttribute('computerName')) {
            $name = $row.GetAttribute('computerName')
            if ($name -cnotmatch '\A[\p{L}\p{Nd}_](?:[\p{L}\p{Nd}_.-]{0,253}[\p{L}\p{Nd}_])?\z') {
                throw 'Invalid declared native DPI test host.'
            }
            if ($null -ne $declaredHost -and ![string]::Equals($declaredHost, $name, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'Native DPI cases report different test hosts.'
            }
            $declaredHost = $name
            $hostCases++
        }
        if ($null -eq $declaredStart) {
            if ($row.HasAttribute('startTime') -or $row.HasAttribute('endTime')) {
                throw 'Partial native DPI timing evidence.'
            }
            continue
        }
        $caseStart = Read-DpiEvidenceTime ($row.GetAttribute('startTime'))
        $caseFinish = Read-DpiEvidenceTime ($row.GetAttribute('endTime'))
        if ($caseStart -lt $declaredStart -or $caseStart -ge $caseFinish -or $caseFinish -gt $declaredFinish) {
            throw 'Native DPI case timing must be positive and within its run interval.'
        }
        $caseIntervals.Add([pscustomobject]@{ StartUtc = $caseStart.UtcTicks; FinishUtc = $caseFinish.UtcTicks })
    }

    # The FlaUI cases share a non-parallel test collection and the desktop.
    # TRX file order is not execution order, but two distinct cases cannot
    # claim the same or overlapping wall-clock interval on this desktop.
    $orderedCases = @($caseIntervals | Sort-Object -Property StartUtc)
    for ($i = 1; $i -lt $orderedCases.Count; $i++) {
        if ($orderedCases[$i].StartUtc -lt $orderedCases[$i - 1].FinishUtc) {
            throw 'Native DPI cases overlap within one declared run.'
        }
    }

    if ($hostCases -ne 0 -and $hostCases -ne $numberOfCases) {
        throw 'Native DPI run mixes case rows with and without a declared test host.'
    }

    # VSTest writes a declared method and an execution entry independently
    # of the result's display name. Require a consistent join in this snapshot.
    $matrixClass = 'PaRuX.UITests.Tests.NavigationLayoutReachabilityTests'
    $trxNamespace = $ns.LookupNamespace('trx')
    # The independent method/execution join and stdout only use the exact
    # TRX vocabulary. A second alias cannot silently contradict those rows.
    Assert-PaRuXTrxCanonicalChildren $run @('TestDefinitions', 'TestEntries') $trxNamespace
    $definitionSets = $run.SelectNodes('trx:TestDefinitions', $ns)
    $entrySets = $run.SelectNodes('trx:TestEntries', $ns)
    if ($definitionSets.Count -ne 1 -or $entrySets.Count -ne 1) {
        throw 'Native DPI method definitions or test entries are absent or ambiguous.'
    }
    $definitions = [Collections.Generic.Dictionary[Guid, object]]::new()
    $definitionRows = $definitionSets[0].SelectNodes('*')
    if ($definitionRows.Count -lt 1 -or $definitionRows.Count -gt $numberOfCases) {
        throw 'Unexpected native DPI method definition inventory.'
    }
    foreach ($definition in $definitionRows) {
        Assert-PaRuXTrxCanonicalAttributes $definition @('id')
        Assert-PaRuXTrxCanonicalChildren $definition @('TestMethod', 'Execution') $trxNamespace
        $methods = $definition.SelectNodes('trx:TestMethod', $ns)
        $executions = $definition.SelectNodes('trx:Execution', $ns)
        if ($definition.LocalName -cne 'UnitTest' -or $definition.NamespaceURI -cne $ns.LookupNamespace('trx') -or
            $methods.Count -ne 1 -or $executions.Count -ne 1 -or $methods[0].GetAttribute('className') -cne $matrixClass) {
            throw 'Invalid native DPI method definition.'
        }
        Assert-PaRuXTrxCanonicalAttributes $methods[0] @('className', 'name')
        Assert-PaRuXTrxCanonicalAttributes $executions[0] @('id')
        $testId = Read-DpiEvidenceGuid ($definition.GetAttribute('id'))
        $definitionExecution = Read-DpiEvidenceGuid ($executions[0].GetAttribute('id'))
        if (!$definitions.TryAdd($testId, @{
            Name = $methods[0].GetAttribute('name')
            Execution = $definitionExecution
        })) { throw 'Duplicate native DPI method definition.' }
    }

    $entries = [Collections.Generic.Dictionary[Guid, Guid]]::new()
    $entryRows = $entrySets[0].SelectNodes('*')
    if ($entryRows.Count -ne $numberOfCases) { throw 'Unexpected native DPI test entry inventory.' }
    foreach ($entry in $entryRows) {
        if ($entry.LocalName -cne 'TestEntry' -or $entry.NamespaceURI -cne $ns.LookupNamespace('trx')) {
            throw 'Unexpected native DPI test entry.'
        }
        Assert-PaRuXTrxCanonicalAttributes $entry @('testId', 'executionId')
        $entryTestId = Read-DpiEvidenceGuid ($entry.GetAttribute('testId'))
        $entryExecutionId = Read-DpiEvidenceGuid ($entry.GetAttribute('executionId'))
        if (!$definitions.ContainsKey($entryTestId) -or !$entries.TryAdd($entryExecutionId, $entryTestId)) {
            throw 'Undefined or duplicate native DPI test entry.'
        }
    }
    foreach ($definition in $definitions.GetEnumerator()) {
        # The logger keeps one definition per test ID. If several results use
        # that ID, the definition's own execution must belong to one of them.
        $declaredTest = [Guid]::Empty
        if (!$entries.TryGetValue($definition.Value.Execution, [ref]$declaredTest) -or $declaredTest -ne $definition.Key) {
            throw 'Native DPI method definition is disconnected from its execution entry.'
        }
    }

    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $artifact = $null
    $artifactCases = 0
    $focusCases = 0
    # The pinned xUnit adapter includes the theory argument names and values.
    # An otherwise complete matrix of stdout dimensions cannot stand in for
    # a missing theory row or be attached to a different case.
    $theoryName = '^PaRuX\.UITests\.Tests\.NavigationLayoutReachabilityTests\.([A-Za-z_]+)\(label: "([a-z]+)", width: ([1-9][0-9]{2,3}), height: ([1-9][0-9]{2,3})\)$'
    foreach ($row in $records) {
        $test = $row.GetAttribute('testName')
        if ($test -cnotmatch $theoryName) {
            throw 'Unexpected result outside the selected native DPI cases.'
        }
        $method = $Matches[1]
        if ($method -cnotin $expectedCases.Keys) { throw 'Unknown native DPI method.' }
        $label = $Matches[2]
        $configuredBounds = $Matches[3] + 'x' + $Matches[4]
        $case = $expectedCases[$method]
        if ($label -cnotin $case.Cases.Keys -or $configuredBounds -cne $case.Cases[$label]) {
            throw 'Unexpected native DPI theory label or configured dimensions.'
        }
        # These xUnit theories are flat executions. Valid outer counters and
        # stdout must not hide a different nested result or a row error.
        Assert-PaRuXTrxCanonicalChildren $row @('Output', 'InnerResults') $trxNamespace
        $output = $row.SelectNodes('trx:Output', $ns)
        if ($output.Count -ne 1 -or $null -ne $row.SelectSingleNode('trx:InnerResults', $ns) -or
            $null -ne $output[0].SelectSingleNode('trx:ErrorInfo', $ns)) {
            throw 'Unexpected nested result or inconsistent native DPI result output.'
        }
        Assert-PaRuXTrxCanonicalChildren $output[0] @('StdOut', 'ErrorInfo') $trxNamespace
        $outputs = $output[0].SelectNodes('trx:StdOut', $ns)
        if ($outputs.Count -ne 1) { throw 'Native DPI window observations are absent.' }
        # VSTest supplies character data. InnerText would otherwise flatten
        # element contents and hide nested diagnostics or join split evidence.
        foreach ($node in $outputs[0].ChildNodes) {
            if ($node.NodeType -notin @([Xml.XmlNodeType]::Text, [Xml.XmlNodeType]::CDATA,
                [Xml.XmlNodeType]::Whitespace, [Xml.XmlNodeType]::SignificantWhitespace)) {
                throw 'Native DPI stdout must contain only character data.'
            }
        }
        # Classify phase-like lines before validating their payload. Matching
        # only well-formed lines would hide a contradictory malformed duplicate.
        $phaseRecords = [Collections.Generic.List[Text.RegularExpressions.Match]]::new()
        $caseArtifact = $null
        $focusObserved = $false
        foreach ($line in ($outputs[0].InnerText -split '\r?\n')) {
            if ($line.TrimStart().StartsWith('Native DPI history search focus', [StringComparison]::OrdinalIgnoreCase)) {
                if (!$case.ContainsKey('FocusPhaseIndex') -or $focusObserved -or
                    $phaseRecords.Count -ne $case.FocusPhaseIndex -or
                    $line.Trim() -cne 'Native DPI history search focus: Ctrl+F; exact Edit; keyboard focus; inside owned window; draft unchanged') {
                    throw 'Invalid, duplicate or unscoped native DPI keyboard focus observation.'
                }
                $focusObserved = $true
                continue
            }
            if ($line -match '^[ \t]*Native DPI artifact(?:[ \t]*:|[ \t]*$)') {
                if ($null -ne $caseArtifact -or $line -cnotmatch '\A[ \t]*Native DPI artifact: executableSha256=([a-f0-9]{64}); assemblySha256=([a-f0-9]{64})[ \t]*\z') {
                    throw 'Invalid or ambiguous native DPI artifact observation.'
                }
                $caseArtifact = @{ executableSha256 = $Matches[1]; assemblySha256 = $Matches[2] }
                continue
            }
            if ($line -match '^[ 	]*Native DPI acceptance NOT RUN:') {
                throw 'Native DPI window observations contradict an unconfigured run.'
            }
            if ($line -notmatch 'owned Per-Monitor V2 window|^[ \t]*after [^:]*:[ \t]*(?:DPI[ \t]*=|test-host bounds[ \t]*=)') {
                continue
            }
            $phase = [regex]::Match($line,
                '^[ \t]*(after [A-Za-z ]+): owned Per-Monitor V2 window; DPI=([0-9]{2,3}); test-host bounds=([0-9]{2,4}x[0-9]{2,4})[ \t]*$')
            if (!$phase.Success) { throw 'Malformed native DPI window observation.' }
            if ($phaseRecords.Count -ge $case.Phases.Count) { throw 'Unexpected extra native DPI window observation.' }
            $phaseRecords.Add($phase)
        }
        if ($null -ne $caseArtifact) {
            $artifactCases++
            if ($null -eq $artifact) { $artifact = $caseArtifact }
            elseif ($caseArtifact.executableSha256 -cne $artifact.executableSha256 -or
                $caseArtifact.assemblySha256 -cne $artifact.assemblySha256) {
                throw 'Native DPI cases do not report matching desktop artifact files.'
            }
        }
        $requiredPhases = $case.Phases
        if ($case.ContainsKey('FocusPhaseIndex') -and !$focusObserved) {
            # Previous navigation receipts remain readable, but cannot count as keyboard-focus evidence.
            $requiredPhases = $case.LegacyPhases
        }
        if ($phaseRecords.Count -ne $requiredPhases.Count) { throw 'Incomplete native DPI window or keyboard focus observations.' }
        for ($i = 0; $i -lt $phaseRecords.Count; $i++) {
            $entry = $phaseRecords[$i].Groups
            if ($entry[1].Value -cne $requiredPhases[$i] -or [int]$entry[2].Value -ne $ExpectedDpi -or
                $entry[3].Value -cne $configuredBounds) {
                throw 'Native DPI case changed scale, phase or window dimensions.'
            }
        }
        if ($focusObserved) { $focusCases++ }
        if (-not $seen.Add("$method/$label")) { throw 'Duplicate native DPI method and bounds case.' }
        # A fresh TestRun ID does not make a copied result an independent
        # observation. Use the logger's per-result execution ID, not testId:
        # the same test case is intentionally run at each scale.
        $executionId = Read-DpiEvidenceGuid ($row.GetAttribute('executionId'))
        $resultTestId = Read-DpiEvidenceGuid ($row.GetAttribute('testId'))
        $declaredTest = [Guid]::Empty
        if (!$entries.TryGetValue($executionId, [ref]$declaredTest) -or $declaredTest -ne $resultTestId) {
            throw 'Native DPI result does not match its test entry.'
        }
        $declaredName = $definitions[$resultTestId].Name
        # The adapter's fully qualified name may be the bare method or the
        # exact theory case name. Neither can identify a different case.
        if ($declaredName -cne $method -and $declaredName -cne $test.Substring($matrixClass.Length + 1)) {
            throw 'Native DPI result does not match its method definition.'
        }
        if (!$SeenExecutions.Add($executionId)) {
            throw 'Reused native DPI result execution identity.'
        }
    }

    if ($seen.Count -ne $numberOfCases) { throw 'Native DPI case inventory is incomplete.' }
    if ($artifactCases -ne 0 -and $artifactCases -ne $seen.Count) {
        throw 'Native DPI run mixes bound and unbound desktop artifact observations.'
    }
    [pscustomobject]@{
        declaredHost = $declaredHost
        observedDesktopFiles = $artifact
        scalePercent = $Scale; observedDpi = $ExpectedDpi; cases = $seen.Count; trxSha256 = $digest
        historySearchFocusCases = $focusCases
        runStartedUtc = if ($null -ne $declaredStart) { $declaredStart.UtcDateTime.ToString('o', [Globalization.CultureInfo]::InvariantCulture) } else { $null }
        runFinishedUtc = if ($null -ne $declaredFinish) { $declaredFinish.UtcDateTime.ToString('o', [Globalization.CultureInfo]::InvariantCulture) } else { $null }
    }
}

try {
    $seenRuns = [Collections.Generic.HashSet[Guid]]::new()
    $seenExecutions = [Collections.Generic.HashSet[Guid]]::new()
    if ($PSCmdlet.ParameterSetName -ceq 'SingleScale') {
        $dpi = switch -CaseSensitive ($SingleScale) { '100' { 96 } '125' { 120 } '150' { 144 } }
        $record = Read-ScaleDpiEvidence -Path $ScaleTrx -Scale ([int]$SingleScale) -ExpectedDpi $dpi `
            -SeenRuns $seenRuns -SeenExecutions $seenExecutions
        $complete = $null -ne $record.runStartedUtc -and $null -ne $record.runFinishedUtc -and
            $null -ne $record.observedDesktopFiles -and $null -ne $record.declaredHost -and $record.historySearchFocusCases -eq 2
        $record.PSObject.Properties.Remove('declaredHost')
        [ordered]@{
            schemaVersion = 1
            status = if ($complete) { 'SINGLE_SCALE_EVIDENCE_REVIEWED' } else { 'INCOMPLETE_SINGLE_SCALE_EVIDENCE' }
            scope = 'BIC-06 diagnostic evidence for one independently configured scale'
            matrix = 'NOT RUN'
            nativeExecutionIndependentlyAttested = $false
            artifactSourceIndependentlyAttested = $false
            scale = $record
        } | ConvertTo-Json -Depth 4
        if (!$complete) { exit 2 }
        exit 0
    }
    $records = @(
        Read-ScaleDpiEvidence -Path $Scale100Trx -Scale 100 -ExpectedDpi 96 -SeenRuns $seenRuns -SeenExecutions $seenExecutions
        Read-ScaleDpiEvidence -Path $Scale125Trx -Scale 125 -ExpectedDpi 120 -SeenRuns $seenRuns -SeenExecutions $seenExecutions
        Read-ScaleDpiEvidence -Path $Scale150Trx -Scale 150 -ExpectedDpi 144 -SeenRuns $seenRuns -SeenExecutions $seenExecutions
    )
    $dated = @($records | Where-Object { $null -ne $_.runStartedUtc } | Sort-Object -Property runStartedUtc)
    if ($dated.Count -ne 0 -and $dated.Count -ne $records.Count) {
        throw 'The native DPI matrix mixes dated and undated runs.'
    }
    for ($i = 1; $i -lt $dated.Count; $i++) {
        # Normalized UTC round-trip strings all have the same ordering as
        # their instants. Scale order is intentionally not prescribed.
        if ([string]::CompareOrdinal($dated[$i].runStartedUtc, $dated[$i - 1].runFinishedUtc) -lt 0) {
            throw 'Native DPI scale runs overlap.'
        }
    }
    $bound = @($records | Where-Object { $null -ne $_.observedDesktopFiles })
    if ($bound.Count -ne 0 -and $bound.Count -ne $records.Count) {
        throw 'The native DPI matrix mixes runs with and without desktop artifact observations.'
    }
    if ($bound.Count -ne 0) {
        $wanted = $bound[0].observedDesktopFiles
        foreach ($record in $bound) {
            if ($record.observedDesktopFiles.executableSha256 -cne $wanted.executableSha256 -or
                $record.observedDesktopFiles.assemblySha256 -cne $wanted.assemblySha256) {
                throw 'Native DPI runs do not report matching desktop artifact files.'
            }
        }
    }
    $hosts = @($records | Where-Object { $null -ne $_.declaredHost })
    if ($hosts.Count -ne 0 -and $hosts.Count -ne $records.Count) {
        throw 'The native DPI matrix mixes runs with and without declared test hosts.'
    }
    if ($hosts.Count -ne 0) {
        $expectedHost = $hosts[0].declaredHost
        foreach ($record in $hosts) {
            if (![string]::Equals($record.declaredHost, $expectedHost, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'Native DPI runs report different test hosts.'
            }
        }
    }
    # Keep private host labels out of the evidence summary.
    foreach ($record in $records) { $record.PSObject.Properties.Remove('declaredHost') }
    $focusComplete = @($records | Where-Object { $_.historySearchFocusCases -eq 2 }).Count -eq $records.Count
    $complete = $dated.Count -ne 0 -and $bound.Count -ne 0 -and $focusComplete -and $hosts.Count -ne 0
    $exactStack = $PSBoundParameters.ContainsKey('CaptureReceipts') -or
        $PSBoundParameters.ContainsKey('ExactCaptureSourceCommit') -or $PSBoundParameters.ContainsKey('CaptureNotBeforeUtc')
    if ($exactStack) {
        if (!$complete) { throw 'Exact-stack review also requires complete native navigation diagnostics.' }
        Assert-DpiExactCaptureStack $CaptureReceipts $ExactCaptureSourceCommit $CaptureNotBeforeUtc $records
    }
    [ordered]@{
        schemaVersion = 2
        status = if ($dated.Count -eq 0) { 'INCOMPLETE_TIMELINE' }
            elseif ($bound.Count -eq 0) { 'INCOMPLETE_ARTIFACT_BINDING' }
            elseif (!$focusComplete) { 'INCOMPLETE_FOCUS_BINDING' }
            elseif ($hosts.Count -eq 0) { 'INCOMPLETE_HOST_BINDING' }
            elseif ($exactStack) { 'EXACT_STACK_EVIDENCE_REVIEWED' } else { 'EVIDENCE_COMPLETE' }
        scope = 'BIC-06 operator-recorded navigation and history search focus tests only'
        nativeExecutionIndependentlyAttested = $false
        artifactSourceIndependentlyAttested = $false
        recordedDesktopFiles = if ($bound.Count -eq 0) { 'NOT REPORTED' } else { 'MATCHING DECLARED FILE DIGESTS' }
        recordedTestHost = if ($hosts.Count -eq 0) { 'NOT REPORTED' } else { 'MATCHING DECLARED TEST HOST LABELS' }
        recordedHistorySearchFocus = if ($focusComplete) { 'COMPLETE' } else { 'INCOMPLETE OR NOT REPORTED' }
        recordedTimeline = if ($dated.Count -eq 0) { 'NOT REPORTED' } else { 'DISJOINT DECLARED WINDOWS' }
        recordedExactCaptureStack = if ($exactStack) { 'MATCHING DECLARED CAPTURE STACK' } else { 'NOT REVIEWED' }
        scales = $records
    } | ConvertTo-Json -Depth 4
    # Incomplete old receipts describe missing evidence, not a native UI failure.
    if ($dated.Count -eq 0 -or $bound.Count -eq 0 -or !$focusComplete -or $hosts.Count -eq 0) { exit 2 }
    exit 0
} catch {
    if ($PSCmdlet.ParameterSetName -ceq 'SingleScale') {
        throw 'The single-scale BIC-06 evidence is incomplete or inconsistent; no scale result was issued.'
    }
    throw 'The BIC-06 evidence is incomplete or inconsistent; no DPI matrix result was issued.'
}
