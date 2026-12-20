# Shared fixed-local peer and bounded response helpers for owner-operated read-only validation.
function Test-ShortlistInt($value) { $value -is [long] -or $value -is [int] }

function Get-ShortlistUtc($value) {
    if ($value -isnot [string] -or $value -cnotmatch '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:[.]\d{1,7})?(?:Z|[+]00:00)$') { return $null }
    $parsed = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse($value, [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::None, [ref]$parsed) -and $parsed -gt [DateTimeOffset]::UnixEpoch) { return $parsed }
    return $null
}

function Convert-ShortlistJsonValue([Text.Json.JsonElement]$node) {
    switch ($node.ValueKind) {
        Object {
            $result = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
            $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($property in $node.EnumerateObject()) {
                if (-not $keys.Add($property.Name)) { throw 'ambiguous-json-property' }
                $result.Add($property.Name, (Convert-ShortlistJsonValue $property.Value))
            }
            return ,$result
        }
        Array {
            $values = [Collections.Generic.List[object]]::new()
            foreach ($item in $node.EnumerateArray()) { $values.Add((Convert-ShortlistJsonValue $item)) }
            return ,($values.ToArray())
        }
        String { return $node.GetString() }
        Number {
            [long]$integral = 0
            if ($node.TryGetInt64([ref]$integral)) { return $integral }
            return $node.GetDouble()
        }
        True { return $true }
        False { return $false }
        Null { return $null }
        default { throw 'invalid-json-value' }
    }
}

function Convert-ShortlistJson([byte[]]$bytes) {
    $reader = [Text.UTF8Encoding]::new($false, $true)
    $text = $reader.GetString($bytes).TrimStart([char]0xFEFF)
    $options = [Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 12
    $document = [Text.Json.JsonDocument]::Parse($text, $options)
    try {
        if ($document.RootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'json-object-required' }
        return ,(Convert-ShortlistJsonValue $document.RootElement)
    } finally { $document.Dispose() }
}

function Get-FixedShortlistFile([string]$path) {
    if (-not [IO.Path]::IsPathFullyQualified($path) -or $path -notmatch '^[A-Za-z]:\\' -or $path.Substring(2).Contains(':')) {
        throw 'fixed-local-file-required'
    }
    $full = [IO.Path]::GetFullPath($path)
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($full)).DriveType -ne [IO.DriveType]::Fixed) { throw 'fixed-local-file-required' }
    $file = [IO.FileInfo]::new($full)
    $parents = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    for ($dir = $file.Directory; $null -ne $dir; $dir = $dir.Parent) { $parents.Push($dir) }
    while ($parents.Count) {
        $dir = $parents.Pop()
        if (-not $dir.Exists -or (([long]$dir.Attributes -band 0x00441400) -ne 0)) { throw 'fixed-local-file-required' }
    }
    if (-not $file.Exists -or (([long]$file.Attributes -band 0x00441400) -ne 0)) { throw 'fixed-local-file-required' }
    return $file
}

function Read-ReviewedShortlistPeer([string]$bootstrapPath, [string]$coreExecutable) {
    $file = Get-FixedShortlistFile $bootstrapPath
    $expectedImage = Get-FixedShortlistFile $coreExecutable
    if ($file.Name -ine 'bootstrap.json' -or $expectedImage.Name -ine 'PaRuX.Server.exe') { throw 'unrecognized-core-files' }
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 2 -or $stream.Length -gt 4096) { throw 'invalid-bootstrap' }
        $bytes = [byte[]]::new([int]$stream.Length)
        $stream.ReadExactly($bytes, 0, $bytes.Length)
        if ($stream.ReadByte() -ne -1) { throw 'invalid-bootstrap' }
        $boot = Convert-ShortlistJson $bytes
    } finally { $stream.Dispose() }
    $endpoint = $boot['endpoint']
    $credential = $boot['token']
    $bootTime = Get-ShortlistUtc $boot['startedUtc']
    $processId = $boot['processId']
    if ($endpoint -isnot [string] -or $endpoint -cnotmatch '^http://127[.]0[.]0[.]1:[0-9]{2,5}/?$' -or
        $credential -isnot [string] -or $credential -cnotmatch '^[A-Za-z0-9._-]{16,512}$' -or
        -not (Test-ShortlistInt $processId) -or $processId -le 0 -or $processId -gt [int]::MaxValue -or
        $null -eq $bootTime -or $bootTime -gt [DateTimeOffset]::UtcNow) { throw 'invalid-local-core' }
    $uri = [uri]$endpoint
    if ($uri.Port -le 0) { throw 'invalid-local-core' }
    $started = [PaRuX.LocalValidation.ReviewedShortlistAttestedPeer]::CaptureStartUtcTicks(
        [int]$processId, $bootTime.Ticks, $expectedImage.FullName)
    return @{ uri = $uri; token = $credential; pid = $processId; start = $started
        published = $bootTime.Ticks; image = $expectedImage.FullName }
}

function Test-SameShortlistPeer($before, $after) {
    $null -ne $before -and $null -ne $after -and $before.uri.AbsoluteUri -ceq $after.uri.AbsoluteUri -and
        $before.token -ceq $after.token -and $before.pid -eq $after.pid -and
        $before.start -eq $after.start -and $before.published -eq $after.published -and $before.image -ieq $after.image
}

function Read-ShortlistResponseEnvelope([Net.Http.HttpResponseMessage]$response, [Threading.CancellationToken]$ct, [int]$max = (16 * 1024)) {
    if ($response.StatusCode -ne [Net.HttpStatusCode]::OK) { throw 'local-read-not-admitted' }
    $type = $response.Content.Headers.ContentType
    if ($response.Headers.NonValidated.Contains('Content-Range') -or
        $response.Content.Headers.NonValidated.Contains('Content-Range') -or
        $response.Headers.NonValidated.Contains('Content-Length') -or
        $response.Content.Headers.NonValidated.Contains('Content-Encoding') -or
        $null -eq $type -or $type.MediaType -ine 'application/json' -or
        ($type.CharSet -and $type.CharSet -ine 'utf-8')) { throw [IO.InvalidDataException]::new('invalid-local-response') }
    $lengths = [Net.Http.Headers.HeaderStringValues]::new()
    $expectedBytes = $null
    if ($response.Content.Headers.NonValidated.TryGetValues('Content-Length', [ref]$lengths)) {
        [long]$value = 0
        if ($lengths.Count -ne 1 -or -not [long]::TryParse($lengths.ToString(), [Globalization.NumberStyles]::None,
                [Globalization.CultureInfo]::InvariantCulture, [ref]$value) -or $value -lt 2 -or $value -gt $max) { throw [IO.InvalidDataException]::new('invalid-local-response') }
        $expectedBytes = $value
    }
    $stream = $response.Content.ReadAsStreamAsync($ct).GetAwaiter().GetResult()
    try {
        # Read one byte beyond the limit; never buffer an unbounded reply.
        $buffer = [byte[]]::new($max + 1)
        $count = 0
        while ($count -le $max) {
            $read = $stream.ReadAsync($buffer, $count, $buffer.Length - $count, $ct).GetAwaiter().GetResult()
            if ($read -eq 0) { break }
            $count += $read
        }
        if ($count -lt 2 -or $count -gt $max -or ($null -ne $expectedBytes -and $count -ne $expectedBytes)) {
            throw [IO.InvalidDataException]::new('invalid-local-response')
        }
        try { $parsed = Convert-ShortlistJson $buffer[0..($count - 1)] }
        catch { throw [IO.InvalidDataException]::new('invalid-local-response') }
        return ,$parsed
    } finally { $stream.Dispose() }
}
