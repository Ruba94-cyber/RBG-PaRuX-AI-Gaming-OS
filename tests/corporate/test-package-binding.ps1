$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repoRoot 'scripts/corporate-package-member-policy.ps1')
. (Join-Path $repoRoot 'scripts/app-local-vc-runtime-roster.ps1')
. (Join-Path $repoRoot 'scripts/corporate-entrypoint-text.ps1')
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'measure-corporate-lite.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "Corporate runner does not parse: $errors" }
foreach ($name in @('Test-CorporateBindingRequested', 'Assert-CorporateBoundInventory', 'Assert-CorporateAppLocalVcRuntime', 'Assert-CorporateEntryPointText', 'Read-CorporateBoundManifest', 'Expand-CorporateHeldPackage', 'New-CorporateRunSummary')) {
    $function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if (-not $function) { throw "Missing helper: $name" }
    . ([scriptblock]::Create($function.Extent.Text))
}

$startupHelper = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -ceq 'Assert-CorporateOfflineStartupInventory'
}, $true)
if ($null -ne $startupHelper) { . ([scriptblock]::Create($startupHelper.Extent.Text)) }

$checked = 0
function Assert-Refused([scriptblock]$Operation, [string]$Expected) {
    $failure = $null
    try { & $Operation | Out-Null } catch { $failure = $_ }
    if ($null -eq $failure -or $failure.Exception.Message -notmatch $Expected) {
        throw "Expected refusal matching '$Expected'; got '$($failure.Exception.Message)'."
    }
    $script:checked++
}

$requiredPaths = @('PaRuX.exe','app/PaRuX.exe','app/PaRuX.Server/PaRuX.Server.exe',
    'app/parux.corporate','launchers/Start PaRuX Corporate Lite.cmd')

function New-InertManifest([string]$Source, [string[]]$Paths = $requiredPaths) {
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]@(1))).ToLowerInvariant()
    $rows = @($Paths | ForEach-Object { @{ path = $_; size = 1; sha256 = $hash } })
    return [ordered]@{
        sourceCommit = $Source; product = 'PaRuX Corporate Lite Offline'
        modelIncluded = $false; fileCount = $rows.Count; files = $rows
    }
}

function New-InertZip([string]$Manifest, [int]$Copies = 1, [string[]]$Paths = $requiredPaths,
    [hashtable]$Payloads = @{}) {
    $stream = [IO.MemoryStream]::new()
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        for ($i = 0; $i -lt $Copies; $i++) {
            $entry = $archive.CreateEntry('PaRuX-Corporate-Lite/docs/MANIFEST.json')
            $writer = [IO.StreamWriter]::new($entry.Open(), [Text.UTF8Encoding]::new($true))
            try { $writer.Write($Manifest) } finally { $writer.Dispose() }
        }
        foreach ($path in $Paths) {
            $entry = $archive.CreateEntry('PaRuX-Corporate-Lite/' + $path)
            $payload = $entry.Open()
            try {
                if ($Payloads.ContainsKey($path)) {
                    $bytes = $Payloads[$path]
                    $payload.Write($bytes, 0, $bytes.Length)
                } else { $payload.WriteByte(1) }
            } finally { $payload.Dispose() }
        }
    } finally { $archive.Dispose() }
    $stream.Position = 0
    return $stream
}

$source = '1' * 40
$otherSource = '2' * 40
$manifest = New-InertManifest $source | ConvertTo-Json -Depth 4 -Compress
if (-not (Test-CorporateBindingRequested $true $true 'candidate.zip') -or
    (Test-CorporateBindingRequested $false $false '')) { throw 'Incorrect opt-in parameter policy.' }
$checked++
Assert-Refused { Test-CorporateBindingRequested $false $true 'candidate.zip' } 'requires'
Assert-Refused { Test-CorporateBindingRequested $true $true '' } 'explicit'

$plain = [IO.MemoryStream]::new([Text.Encoding]::ASCII.GetBytes('not a ZIP'))
try {
    $identity = @{}
    Assert-Refused { Read-CorporateBoundManifest $plain ('a' * 64) $source $identity } 'SHA-256'
    if ($identity.bindingStatus -cne 'FAIL' -or $identity.sha256 -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Digest mismatch must refuse before opening the archive and preserve only observed identity.'
    }
} finally { $plain.Dispose() }

$zip = New-InertZip $manifest
try {
    $sha = (Get-FileHash -InputStream $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    $identity = @{}
    $read = Read-CorporateBoundManifest $zip $sha $source $identity
    if ($read.sourceCommit -cne $source -or $identity.bindingStatus -cne 'PASS' -or $zip.Position -ne 0) {
        throw 'Matched archive was not verified on the same reusable stream.'
    }
    $checked++
    # This fixture contains only invented metadata and inert single-byte entries.
    # No packaged program is invoked.
    $target = Join-Path ([IO.Path]::GetTempPath()) ('parux-preflight-fixture-' + [Guid]::NewGuid().ToString('N'))
    try {
        Expand-CorporateHeldPackage $zip $target
        $unpacked = Get-Content -Raw -LiteralPath (Join-Path $target 'PaRuX-Corporate-Lite/docs/MANIFEST.json')
        if ($unpacked -cne $manifest -or $zip.Position -ne 0) { throw 'Held archive extraction did not preserve the checked bytes.' }
        $checked++
    } finally { Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction SilentlyContinue }
    $hostInfo = @{ osVersion = 'fixture'; logicalCores = 1; ramGiB = 1 }
    $report = New-CorporateRunSummary @{} $hostInfo $identity 'fixture'
    if (-not $report.package.exactArtifactVerified -or -not $report.package.memberHashesVerified -or $report.status -cne 'NOT RUN') {
        throw 'Exact binding alone must not become native acceptance.'
    }
    $checked++
    Assert-Refused { Read-CorporateBoundManifest $zip $sha $otherSource $identity } 'source commit does not match'
    $report = New-CorporateRunSummary @{} $hostInfo $identity 'fixture'
    if ($report.status -cne 'FAIL' -or $report.package.exactArtifactVerified -or
        $report.package.manifestSourceCommit -cne $source) {
        throw 'Source mismatch must report a failed binding, with the observed source.'
    }
    $checked++
    $legacy = New-CorporateRunSummary @{ acceptance = @{ enforced = $true; passed = $true } } $hostInfo @{} 'fixture'
    if ($legacy.status -cne 'PASS' -or $legacy.package.exactArtifactVerified -or $legacy.package.memberHashesVerified -or
        $legacy.package.bindingStatus -cne 'NOT RUN') { throw 'Legacy acceptance scope or diagnostic binding changed.' }
    $checked++
} finally { $zip.Dispose() }

# A real package manifest lists a SHA-256 for every file (~240 KB for ~1,300 entries); it must bind, not hit the limit.
$largePaths = $requiredPaths + @(1..1400 | ForEach-Object { "app/file$_.dll" })
$large = New-InertManifest $source $largePaths | ConvertTo-Json -Depth 4 -Compress
if ($large.Length -le 64KB) { throw 'The realistic manifest fixture must be larger than the old 64 KB limit.' }
$zip = New-InertZip $large -Paths $largePaths
try {
    $sha = (Get-FileHash -InputStream $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    $identity = @{}
    $read = Read-CorporateBoundManifest $zip $sha $source $identity
    if ($read.sourceCommit -cne $source -or $identity.bindingStatus -cne 'PASS') { throw 'A full-inventory manifest must bind.' }
    $checked++
} finally { $zip.Dispose() }

foreach ($case in @(
    @{ text = $manifest; copies = 0; error = 'canonical manifest' },
    @{ text = $manifest; copies = 2; error = 'canonical manifest' },
    @{ text = (' ' * (4MB + 1)); copies = 1; error = 'read limit' },
    @{ text = "[$manifest]"; copies = 1; error = 'JSON object' },
    @{ text = '{"sourceCommit":"123"}'; copies = 1; error = 'valid full source commit' }
)) {
    $zip = New-InertZip $case.text $case.copies
    try {
        $sha = (Get-FileHash -InputStream $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        Assert-Refused { Read-CorporateBoundManifest $zip $sha $source @{} } $case.error
    } finally { $zip.Dispose() }
}

foreach ($scenario in @('edition','omitted','extra','size','collision','required','bad-hash','duplicate-row','count-type','file-directory')) {
    $paths = $requiredPaths + @('app/fixture.dll','app/second.dll')
    $metadata = New-InertManifest $source $paths
    $expected = 'inventory'
    switch ($scenario) {
        'edition' { $metadata.product = 'Generic fixture'; $expected = 'edition' }
        'omitted' { $metadata.files = @($metadata.files | Where-Object path -cne 'app/fixture.dll'); $metadata.fileCount-- }
        'extra' { $paths += 'app/extra.dll' }
        'size' { $metadata.files[-1].size = 2 }
        'collision' { $paths[-1] = 'app/FIXTURE.dll' }
        'required' {
            $paths = @($paths | Where-Object { $_ -cne 'app/parux.corporate' })
            $metadata = New-InertManifest $source $paths
        }
        'bad-hash' { $metadata.files[-1].sha256 = 'bogus' }
        'duplicate-row' { $metadata.files[-1] = $metadata.files[-2] }
        'count-type' { $metadata.fileCount = [string]$metadata.fileCount }
        'file-directory' {
            $paths += @('app/folder','app/folder/item.dll')
            $metadata = New-InertManifest $source $paths
        }
    }
    $zip = New-InertZip ($metadata | ConvertTo-Json -Depth 4 -Compress) -Paths $paths
    try {
        $sha = (Get-FileHash -InputStream $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        $observed = @{}
        Assert-Refused { Read-CorporateBoundManifest $zip $sha $source $observed } $expected
        if ($observed.bindingStatus -cne 'FAIL' -or $observed.sha256 -cne $sha -or $zip.Position -ne 0) {
            throw 'Inventory refusal must leave the measured ZIP identity and a reusable stream.'
        }
    } finally { $zip.Dispose() }
}

# The caller can match the outer ZIP exactly while a correct-length file disagrees with its producer manifest.
$zip = New-InertZip $manifest -Payloads @{ 'app/PaRuX.exe' = [byte[]]@(2) }
try {
    $sha = (Get-FileHash -InputStream $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    $observed = @{}
    Assert-Refused { Read-CorporateBoundManifest $zip $sha $source $observed } 'member SHA-256'
    if ($observed.bindingStatus -cne 'FAIL' -or $observed.memberHashesVerified -or $observed.sha256 -cne $sha -or $zip.Position -ne 0) {
        throw 'A content disagreement must remain a failed binding on a reusable stream.'
    }
} finally { $zip.Dispose() }

# Exact producer metadata does not make an empty required startup file usable.
foreach ($path in ($requiredPaths | Where-Object { $_ -cne 'app/parux.corporate' })) {
    $metadata = New-InertManifest $source
    $row = $metadata.files | Where-Object path -CEQ $path
    $empty = [byte[]]::new(0)
    $row.size = 0
    $row.sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($empty)).ToLowerInvariant()
    $zip = New-InertZip ($metadata | ConvertTo-Json -Depth 4 -Compress) -Payloads @{ $path = $empty }
    try {
        $sha = (Get-FileHash -InputStream $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        $observed = @{}
        Assert-Refused { Read-CorporateBoundManifest $zip $sha $source $observed } 'empty required startup'
        if ($observed.bindingStatus -cne 'FAIL' -or $observed.memberHashesVerified -or
            $observed.sha256 -cne $sha -or $observed.sourceCommit -cne $source -or $zip.Position -ne 0) {
            throw 'A matching but empty startup member must leave a failed binding on a reusable stream.'
        }
    } finally { $zip.Dispose() }
}

# Verify an entry spanning several reads, a zero-byte marker and a following small entry.
$paths = $requiredPaths + @('app/multichunk.dll', 'app/empty.txt', 'app/following.txt')
$metadata = New-InertManifest $source $paths
$big = [byte[]]::new(2MB + 73)
$big[0] = 3; $big[1MB] = 17; $big[-1] = 31
$payloads = @{ 'app/multichunk.dll' = $big; 'app/empty.txt' = [byte[]]::new(0);
    'app/parux.corporate' = [byte[]]::new(0) }
foreach ($row in $metadata.files) {
    if (!$payloads.ContainsKey($row.path)) { continue }
    $bytes = $payloads[$row.path]
    $row.size = $bytes.Length
    $row.sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}
$zip = New-InertZip ($metadata | ConvertTo-Json -Depth 4 -Compress) -Paths $paths -Payloads $payloads
try {
    $sha = (Get-FileHash -InputStream $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    $observed = @{}
    $null = Read-CorporateBoundManifest $zip $sha $source $observed
    if ($observed.bindingStatus -cne 'PASS' -or $zip.Position -ne 0) {
        throw 'Valid multi-read and empty payloads must bind on the held stream.'
    }
    $checked++
} finally { $zip.Dispose() }

# Strict startup prerequisites are verified in the same held ZIP, without
# native launch, extraction, fixtures from a real model, or private data.
$marker = 'PaRuXData/models/.corporate-default-model'
$gguf = 'PaRuXData/models/synthetic.gguf'
$cpu = 'PaRuXData/LocalAI/runtime/llama.cpp-fixture-cpu/llama-server.exe'
$retrieval = @('PaRuXData/settings.json', 'PaRuXData/ai-runtimes/embeddings/model.onnx',
    'PaRuXData/ai-runtimes/embeddings/vocab.txt', 'PaRuXData/ai-runtimes/embeddings/tokenizer_config.json',
    'PaRuXData/ai-runtimes/embeddings/config.json', 'PaRuXData/ai-runtimes/reranker/model.onnx',
    'PaRuXData/ai-runtimes/reranker/vocab.txt')
$ggufPayload = [byte[]]::new(65536)
[Text.Encoding]::ASCII.GetBytes('GGUF').CopyTo($ggufPayload, 0)
# Names alone must reject embedded machine state before any member hash
# can credit the archive. Keep valid lookalike names distinct.
$guidText = 'a' * 32
$reservedNames = @(
    'PaRuXData/server/synthetic-metadata.json',
    'PaRuXData/HISTORY/synthetic.json',
    'PaRuXData/Attachments/synthetic.bin',
    'PaRuXData/parux.db',
    'PaRuXData/parux.db.import-tmp',
    'PaRuXData/PARUX.DB-WAL',
    'app/PaRuX.Server/bootstrap.json',
    'docs/rag.db-shm',
    'app/knowledge.db',
    'app/CoRpOrAtE-HuMaNs/unknown-filename',
    "docs/corporate-humans.init-$guidText/unknown-filename",
    'docs/corporate-human-installation.v1',
    'docs/Corporate-Human-Installation.Lock',
    'app/corporate-human-accounts.db',
    'app/corporate-human-accounts.db-shm',
    'app/PaRuX.Server/corporate-human-accounts.db-journal',
    "docs/corporate-human-accounts.db.$guidText.init",
    "docs/corporate-human-accounts.db.$guidText.init-journal"
)
foreach ($reserved in $reservedNames) {
    $paths = $requiredPaths + @($reserved)
    $state = New-InertManifest $source $paths
    # Deliberately wrong member evidence alongside the forbidden path:
    # rejection must occur before the normal member hash loop can observe it.
    $state.files[0].sha256 = 'f' * 64
    $blob = New-InertZip ($state | ConvertTo-Json -Depth 4 -Compress) -Paths $paths
    try {
        $currentHash = (Get-FileHash -InputStream $blob -Algorithm SHA256).Hash.ToLowerInvariant()
        $observed = @{}
        Assert-Refused { Read-CorporateBoundManifest $blob $currentHash $source $observed } 'reserved machine-local state'
        if ($observed.bindingStatus -cne 'FAIL' -or $observed.memberHashesVerified) {
            throw 'A reserved machine-local member cannot yield verified inventory.'
        }
    } finally { $blob.Dispose() }
}
$lookalikes = @('PaRuXData/models/attachments-demo.gguf', 'docs/bootstrap.json.example', 'docs/corporate-human-accounts.db.guide.txt',
    'docs/corporate-humans-guide/README.txt', 'docs/knowledge.db-example', 'app/server-sample.json')
$ordinaryPaths = $requiredPaths + $lookalikes
$ordinary = New-InertZip (New-InertManifest $source $ordinaryPaths | ConvertTo-Json -Depth 4 -Compress) -Paths $ordinaryPaths
try {
    $ordinaryHash = (Get-FileHash -InputStream $ordinary -Algorithm SHA256).Hash.ToLowerInvariant()
    $observed = @{}
    $null = Read-CorporateBoundManifest $ordinary $ordinaryHash $source $observed
    if (-not $observed.memberHashesVerified) { throw 'Ordinary neighboring filenames must remain supported.' }
    $checked++
} finally { $ordinary.Dispose() }

$vulkanTag = 'b10549'
$vulkanName = "llama.cpp-$vulkanTag-vulkan"
$vulkanRoot = "PaRuXData/LocalAI/runtime/$vulkanName"
$vulkanExe = "$vulkanRoot/llama-server.exe"
$dllNames = @(Get-PaRuXAppLocalVcRuntimeNames)
$testRoster = @('vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'msvcp140_1.dll',
    'msvcp140_2.dll', 'msvcp140_atomic_wait.dll', 'msvcp140_codecvt_ids.dll')
if ($dllNames.Count -ne 7 -or ($dllNames -join '/') -cne ($testRoster -join '/')) {
    throw 'The packaged app-local CRT roster must be checked exactly, not by filename wildcard.'
}
$checked++
$crtFolders = @('app', 'app/PaRuX.Server', $cpu.Substring(0, $cpu.LastIndexOf('/')), $vulkanRoot)
$crtPaths = @(foreach ($folder in $crtFolders) { foreach ($dll in $dllNames) { "$folder/$dll" } })
$entryPointText = Get-PaRuXCorporateEntryPointText
$offlineLauncher = 'launchers/Start PaRuX Corporate Lite.cmd'
$cpuLauncher = 'launchers/Start PaRuX Corporate Lite (CPU only).cmd'
$downloadLauncher = 'launchers/Start PaRuX Corporate Model Downloads.cmd'
$editionMarker = 'app/parux.corporate'
$strictPaths = $requiredPaths + @($cpuLauncher, $downloadLauncher) + $retrieval + @($marker, $gguf, $cpu, $vulkanExe) + $crtPaths
$defects = @()
$badLauncherInspectionZip = $null
$inspectionZip = $null
$invalidInspectionZip = $null
$machineStateInspectionZip = $null
$missingRuntimeInspectionZip = $null
$validCases = @('valid', 'valid-crlf')
foreach ($case in @('valid', 'valid-crlf', 'missing-cpu-launcher', 'missing-download-launcher',
    'wrong-marker-text', 'offline-downloads-enabled', 'cpu-gpu-assignment-changed', 'download-opt-in-changed',
    'trailing-command', 'byte-substitution', 'missing-final-newline', 'mixed-line-endings', 'case-aliased-cpu-launcher',
    'missing-settings', 'empty-onnx', 'missing-reranker',
    'missing-cpu', 'short-cpu', 'multiple-cpu', 'missing-marker', 'invalid-utf8-marker',
    'marker-path', 'missing-pinned-member', 'case-aliased-pinned-member', 'short-model', 'wrong-gguf-header', 'string-flag',
    'missing-app-crt', 'missing-core-crt', 'missing-cpu-crt', 'missing-vulkan-crt', 'empty-crt', 'wrong-copy-crt',
    'case-aliased-crt', 'missing-vulkan', 'ambiguous-vulkan', 'wrong-declared-vulkan-root', 'nonstring-vulkan-root')) {
    $paths = $strictPaths
    $utf8 = [Text.UTF8Encoding]::new($true)
    $payloads = @{
        $marker = [byte[]]($utf8.GetPreamble() + $utf8.GetBytes("synthetic.gguf`r`n"))
        $gguf = $ggufPayload
        $cpu = [byte[]]::new(4096)
        $vulkanExe = [byte[]]::new(4096)
    }
    foreach ($name in $entryPointText.Keys) {
        $launcherLf = $entryPointText[$name].Replace("`r`n", "`n") + "`n"
        if ($case -ceq 'valid-crlf') { $launcherLf = $launcherLf.Replace("`n", "`r`n") }
        $payloads[$name] = [Text.Encoding]::ASCII.GetBytes($launcherLf)
    }
    switch ($case) {
        'missing-cpu-launcher' { $paths = @($paths | Where-Object { $_ -cne $cpuLauncher }) }
        'missing-download-launcher' { $paths = @($paths | Where-Object { $_ -cne $downloadLauncher }) }
        'wrong-marker-text' { $payloads[$editionMarker][0] = 88 }
        'offline-downloads-enabled' {
            $payloads[$offlineLauncher] = [Text.Encoding]::ASCII.GetBytes([Text.Encoding]::ASCII.GetString($payloads[$offlineLauncher]).Replace('DOWNLOADS=0', 'DOWNLOADS=1'))
        }
        'cpu-gpu-assignment-changed' {
            $payloads[$cpuLauncher] = [Text.Encoding]::ASCII.GetBytes([Text.Encoding]::ASCII.GetString($payloads[$cpuLauncher]).Replace('GPU=0', 'GPU=1'))
        }
        'download-opt-in-changed' {
            $payloads[$downloadLauncher] = [Text.Encoding]::ASCII.GetBytes([Text.Encoding]::ASCII.GetString($payloads[$downloadLauncher]).Replace('DOWNLOADS=1', 'DOWNLOADS=0'))
        }
        'trailing-command' { $payloads[$offlineLauncher] += [Text.Encoding]::ASCII.GetBytes("rem extra`n") }
        'byte-substitution' { $payloads[$offlineLauncher][0] = 255 }
        'missing-final-newline' { $payloads[$offlineLauncher] = [byte[]]$payloads[$offlineLauncher][0..($payloads[$offlineLauncher].Length - 2)] }
        'mixed-line-endings' { $payloads[$offlineLauncher] = [byte[]]($payloads[$offlineLauncher][0..8] + @(13) + $payloads[$offlineLauncher][9..($payloads[$offlineLauncher].Length - 1)]) }
        'case-aliased-cpu-launcher' { $paths = @($paths | ForEach-Object { if ($_ -ceq $cpuLauncher) { $_.ToUpperInvariant().Replace('LAUNCHERS/', 'launchers/') } else { $_ } }) }
        'missing-settings' { $paths = @($paths | Where-Object { $_ -cne $retrieval[0] }) }
        'empty-onnx' { $payloads[$retrieval[1]] = [byte[]]::new(0) }
        'missing-reranker' { $paths = @($paths | Where-Object { $_ -cne $retrieval[-2] }) }
        'missing-cpu' { $paths = @($paths | Where-Object { $_ -cne $cpu }) }
        'short-cpu' { $payloads[$cpu] = [byte[]]::new(4095) }
        'multiple-cpu' { $paths += 'PaRuXData/LocalAI/runtime/llama.cpp-other-cpu/llama-server.exe' }
        'missing-marker' { $paths = @($paths | Where-Object { $_ -cne $marker }) }
        'invalid-utf8-marker' { $payloads[$marker] = [byte[]]@(255, 0) }
        'marker-path' { $payloads[$marker] = $utf8.GetBytes('../synthetic.gguf') }
        'missing-pinned-member' { $payloads[$marker] = $utf8.GetBytes('missing.gguf') }
        'case-aliased-pinned-member' { $payloads[$marker] = $utf8.GetBytes('SYNTHETIC.gguf') }
        'short-model' { $payloads[$gguf] = [Text.Encoding]::ASCII.GetBytes('GGUF') }
        'wrong-gguf-header' { $payloads[$gguf] = [byte[]]::new(65536) }
        'missing-app-crt' { $paths = @($paths | Where-Object { $_ -cne "app/$($dllNames[0])" }) }
        'missing-core-crt' { $paths = @($paths | Where-Object { $_ -cne "app/PaRuX.Server/$($dllNames[1])" }) }
        'missing-cpu-crt' { $paths = @($paths | Where-Object { $_ -cne "$($crtFolders[2])/$($dllNames[2])" }) }
        'missing-vulkan-crt' { $paths = @($paths | Where-Object { $_ -cne "$vulkanRoot/$($dllNames[3])" }) }
        'empty-crt' { $payloads["app/$($dllNames[4])"] = [byte[]]::new(0) }
        'wrong-copy-crt' { $payloads["$vulkanRoot/$($dllNames[5])"] = [byte[]]@(2) }
        'case-aliased-crt' {
            $paths = @($paths | ForEach-Object {
                if ($_ -ceq "app/PaRuX.Server/$($dllNames[6])") { "app/PaRuX.Server/$($dllNames[6].ToUpperInvariant())" } else { $_ }
            })
        }
        'missing-vulkan' { $paths = @($paths | Where-Object { $_ -cne $vulkanExe }) }
        'ambiguous-vulkan' {
            $other = 'PaRuXData/LocalAI/runtime/llama.cpp-b12345-VULKAN/llama-server.exe'
            $paths += $other
            $payloads[$other] = [byte[]]::new(4096)
        }
    }
    $metadata = New-InertManifest $source $paths
    $metadata.modelIncluded = $true
    $metadata.embeddingIncluded = $true
    $metadata.rerankerIncluded = if ($case -ceq 'string-flag') { 'true' } else { $true }
    $metadata.vulkanRuntimeIncluded = $true
    $metadata.vulkanRuntimeTag = $vulkanTag
    $metadata.vulkanRuntimeFolder = switch ($case) {
        'wrong-declared-vulkan-root' { 'llama.cpp-b123-vulkan' }
        'nonstring-vulkan-root' { ,@($vulkanName) }
        default { $vulkanName }
    }
    foreach ($row in $metadata.files) {
        if (-not $payloads.ContainsKey($row.path)) { continue }
        $bytes = $payloads[$row.path]
        $row.size = $bytes.Length
        $row.sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    }
    $zip = New-InertZip ($metadata | ConvertTo-Json -Depth 4 -Compress) -Paths $paths -Payloads $payloads
    try {
        $sha = (Get-FileHash -InputStream $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($case -ceq 'valid') {
            $inspectionZip = $zip.ToArray()
            $reserved = 'docs/corporate-human-accounts.db-journal'
            $withState = New-InertManifest $source ($paths + @($reserved))
            $withState.modelIncluded = $withState.embeddingIncluded = $withState.rerankerIncluded = $true
            $withState.vulkanRuntimeIncluded = $true
            $withState.vulkanRuntimeTag = $vulkanTag
            $withState.vulkanRuntimeFolder = $vulkanName
            foreach ($row in $withState.files) {
                if (-not $payloads.ContainsKey($row.path)) { continue }
                $row.size = $payloads[$row.path].Length
                $row.sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($payloads[$row.path])).ToLowerInvariant()
            }
            $withStateArchive = New-InertZip ($withState | ConvertTo-Json -Depth 4 -Compress) -Paths ($paths + @($reserved)) -Payloads $payloads
            try { $machineStateInspectionZip = $withStateArchive.ToArray() } finally { $withStateArchive.Dispose() }
        }
        elseif ($case -ceq 'offline-downloads-enabled') { $badLauncherInspectionZip = $zip.ToArray() }
        elseif ($case -ceq 'wrong-gguf-header') { $invalidInspectionZip = $zip.ToArray() }
        elseif ($case -ceq 'missing-vulkan-crt') { $missingRuntimeInspectionZip = $zip.ToArray() }
        $diagnostic = @{}
        $null = Read-CorporateBoundManifest $zip $sha $source $diagnostic
        if ($diagnostic.bindingStatus -cne 'PASS') { throw 'Identity-only verification was changed.' }
        $identity = @{}
        try {
            $null = Read-CorporateBoundManifest $zip $sha $source $identity -RequireOfflineStartup
            if ($case -cnotin $validCases) { $defects += $case }
            elseif ($identity.bindingStatus -cne 'PASS' -or -not $identity.memberHashesVerified) {
                throw 'Valid strict package inventory did not bind.'
            }
        } catch {
            if ($case -cin $validCases -or $_.Exception.Message -cnotlike 'Strict Corporate *' -or
                $identity.bindingStatus -cne 'FAIL' -or $identity.memberHashesVerified) { throw }
        }
        if ($zip.Position -ne 0) { throw 'Checking startup members left the archive stream displaced.' }
        $checked++
    } finally { $zip.Dispose() }
}
if ($defects.Count) { throw ('Strict startup fixture cases were incorrectly accepted: ' + ($defects -join ', ')) }

# Exercise the actual command line in its non-executing mode. The inert ZIP
# contains fixture bytes, not any Windows executable or usable model.
$inspectionRoot = [IO.Directory]::CreateTempSubdirectory('parux-corporate-inspection-fixture-')
try {
    $package = Join-Path $inspectionRoot.FullName 'private fixture.zip'
    $invalid = Join-Path $inspectionRoot.FullName 'invalid startup.zip'
    $machineState = Join-Path $inspectionRoot.FullName 'private machine state.zip'
    $wrongLauncher = Join-Path $inspectionRoot.FullName 'private wrong launcher.zip'
    $incompleteRuntime = Join-Path $inspectionRoot.FullName 'private incomplete runtime.zip'
    $noResults = Join-Path $inspectionRoot.FullName 'must-not-write'
    [IO.File]::WriteAllBytes($package, $inspectionZip)
    [IO.File]::WriteAllBytes($invalid, $invalidInspectionZip)
    [IO.File]::WriteAllBytes($machineState, $machineStateInspectionZip)
    [IO.File]::WriteAllBytes($incompleteRuntime, $missingRuntimeInspectionZip)
    [IO.File]::WriteAllBytes($wrongLauncher, $badLauncherInspectionZip)
    $digest = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash.ToLowerInvariant()
    $badDigest = (Get-FileHash -LiteralPath $invalid -Algorithm SHA256).Hash.ToLowerInvariant()
    $machineStateDigest = (Get-FileHash -LiteralPath $machineState -Algorithm SHA256).Hash.ToLowerInvariant()
    $wrongLauncherDigest = (Get-FileHash -LiteralPath $wrongLauncher -Algorithm SHA256).Hash.ToLowerInvariant()
    $incompleteRuntimeDigest = (Get-FileHash -LiteralPath $incompleteRuntime -Algorithm SHA256).Hash.ToLowerInvariant()
    $runner = Join-Path $PSScriptRoot 'measure-corporate-lite.ps1'
    $shell = (Get-Process -Id $PID).Path
    function Assert-Inspection([int]$Exit, [string]$Status, [string]$Label, [string[]]$Arguments) {
        $raw = (& $shell -NoProfile -File $runner -InspectArchiveOnly @Arguments 2>&1) -join "`n"
        if ($LASTEXITCODE -ne $Exit) { throw "Archive inspection returned an unexpected exit for $Label." }
        $result = ConvertFrom-Json -InputObject $raw
        if ($result.archiveValidation -cne $Status -or $result.nativeAcceptance -cne 'NOT RUN' -or
            $result.signing -cne 'NOT RUN' -or $result.releaseReadiness -cne 'NOT EVALUATED' -or
            $raw -match 'private fixture|invalid startup|synthetic.gguf|parux-corporate-inspection-fixture|must-not-write|private machine state|corporate-human-accounts|private incomplete runtime|msvcp140|private wrong launcher|DOWNLOADS=1') {
            throw "Archive inspection reported incorrect or non-redacted evidence for $Label."
        }
        if ($Status -ceq 'PASS' -and ($result.sha256 -cne $digest -or $result.expectedSourceCommit -cne $source -or
            $result.sizeBytes -ne $inspectionZip.Length)) { throw 'Archive inspection did not bind the exact ZIP.' }
        $script:checked++
    }

    Assert-Inspection 1 'FAIL' 'changed offline launcher' @('-ZipPath', $wrongLauncher, '-ExpectedZipSha256', $wrongLauncherDigest, '-ExpectedSourceCommit', $source)
    Assert-Inspection 0 'PASS' 'exact inert package' @('-ZipPath', $package, '-ExpectedZipSha256', $digest, '-ExpectedSourceCommit', $source)
    Assert-Inspection 1 'FAIL' 'bad outer digest' @('-ZipPath', $package, '-ExpectedZipSha256', ('f' * 64), '-ExpectedSourceCommit', $source)
    Assert-Inspection 1 'FAIL' 'different declared source' @('-ZipPath', $package, '-ExpectedZipSha256', $digest, '-ExpectedSourceCommit', $otherSource)
    Assert-Inspection 1 'FAIL' 'bound archive missing valid strict startup' @('-ZipPath', $invalid, '-ExpectedZipSha256', $badDigest, '-ExpectedSourceCommit', $source)
    Assert-Inspection 1 'FAIL' 'bound held archive with named machine state' @('-ZipPath', $machineState, '-ExpectedZipSha256', $machineStateDigest, '-ExpectedSourceCommit', $source)
    Assert-Inspection 1 'FAIL' 'digest-bound ZIP with incomplete app-local CRT' @('-ZipPath', $incompleteRuntime, '-ExpectedZipSha256', $incompleteRuntimeDigest, '-ExpectedSourceCommit', $source)
    Assert-Inspection 1 'BLOCKED' 'missing exact inputs' @('-ZipPath', $package)
    Assert-Inspection 1 'BLOCKED' 'mixed report path' @('-ZipPath', $package, '-ExpectedZipSha256', $digest, '-ExpectedSourceCommit', $source, '-ResultsDir', $noResults)
    Assert-Inspection 1 'BLOCKED' 'mixed runtime option' @('-ZipPath', $package, '-ExpectedZipSha256', $digest, '-ExpectedSourceCommit', $source, '-EnforceAcceptance')
    Assert-Inspection 1 'BLOCKED' 'relative artifact' @('-ZipPath', 'private fixture.zip', '-ExpectedZipSha256', $digest, '-ExpectedSourceCommit', $source)
    Assert-Inspection 1 'BLOCKED' 'dotted artifact alias' @('-ZipPath', ($inspectionRoot.FullName + '/./private fixture.zip'), '-ExpectedZipSha256', $digest, '-ExpectedSourceCommit', $source)
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        $link = Join-Path $inspectionRoot.FullName 'linked.zip'
        $null = [IO.File]::CreateSymbolicLink($link, $package)
        try {
            Assert-Inspection 1 'BLOCKED' 'symbolic alias' @('-ZipPath', $link, '-ExpectedZipSha256', $digest, '-ExpectedSourceCommit', $source)
        } finally { [IO.File]::Delete($link) }
    }
    $stage = Join-Path $inspectionRoot.FullName 'private stage fixture'
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    $heldZip = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        $packagePrefix = 'PaRuX-Corporate-Lite/'
        foreach ($entry in $heldZip.Entries) {
            $relative = $entry.FullName.Substring($packagePrefix.Length)
            $target = Join-Path $stage $relative
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target)
        }
    } finally { $heldZip.Dispose() }
    $ownerModel = Join-Path $stage 'PaRuXData/models/ordinary-owner-file.gguf'
    $ownerSettings = Join-Path $stage 'PaRuXData/settings.json'
    [IO.File]::WriteAllText($ownerModel, 'unlisted synthetic owner file')
    [IO.File]::WriteAllText($ownerSettings, 'changed synthetic owner settings')
    function Assert-Staged([string]$Root, [string]$Expected, [int]$Exit, [string]$Hash = $digest) {
        $raw = (& $shell -NoProfile -File $runner -InspectArchiveOnly -ZipPath $package -ExpectedZipSha256 $Hash -ExpectedSourceCommit $source -StagedPayloadRoot $Root 2>&1) -join "`n"
        if ($LASTEXITCODE -ne $Exit) { throw "Staged payload inspection returned unexpected exit: $Expected." }
        $result = ConvertFrom-Json -InputObject $raw
        if ($result.stagedPayload.status -cne $Expected -or $result.upgradeLifecycle -cne 'NOT RUN' -or
            $result.nativeAcceptance -cne 'NOT RUN' -or $result.releaseReadiness -cne 'NOT EVALUATED' -or
            $result.archiveValidation -cne $(if ($Hash -ceq $digest) { 'PASS' } else { 'FAIL' }) -or
            $raw -match 'private stage fixture|ordinary-owner-file|[\\/]LocalAI|synthetic.gguf|owner settings') {
            throw "Unexpected or non-redacted staged payload result: $Expected."
        }
        if ($Expected -ceq 'MATCH' -and ($result.stagedPayload.matched -lt 9 -or
            $result.stagedPayload.unavailable -ne 0 -or $result.stagedPayload.mismatch -ne 0)) { throw 'Matching payload counts are wrong.' }
        if ($Expected -ceq 'MISMATCH' -and $result.stagedPayload.mismatch -ne 1) { throw 'Wrong mismatching member count.' }
        $script:checked++
        return $result.stagedPayload
    }
    # On a positive control even access to these unrelated files is unavailable.
    $ownerLocks = @([IO.File]::Open($ownerModel, 'Open', 'ReadWrite', 'None'),
        [IO.File]::Open($ownerSettings, 'Open', 'ReadWrite', 'None'))
    try { $null = Assert-Staged $stage 'MATCH' 0 }
    finally { foreach ($lock in $ownerLocks) { $lock.Dispose() } }
    $runtime = Join-Path $stage $cpu
    $starter = Join-Path $stage $gguf
    foreach ($path in @($runtime, $starter)) {
        $original = [IO.File]::ReadAllBytes($path)
        $replaced = [byte[]]$original.Clone()
        $replaced[-1] = $replaced[-1] -bxor 1
        [IO.File]::WriteAllBytes($path, $replaced)
        $null = Assert-Staged $stage 'MISMATCH' 1
        if ([IO.File]::ReadAllBytes($path)[-1] -ne $replaced[-1]) { throw 'Inspection rewrote a staged file.' }
        [IO.File]::WriteAllBytes($path, $original)
    }
    # Old-only runtime folder no longer satisfies candidate's exact startup inventory.
    $oldRuntime = (Split-Path (Split-Path $runtime)) + '/llama.cpp-b1-cpu'
    Move-Item -LiteralPath (Split-Path $runtime) -Destination $oldRuntime
    if ((Assert-Staged $stage 'UNCONFIRMED' 1).unavailable -lt 1) { throw 'Expected missing pinned files.' }
    $null = Assert-Staged ($stage + '/./') 'UNCONFIRMED' 1
    if ((Assert-Staged $stage 'UNCONFIRMED' 1 ('f' * 64)).matched -ne 0) { throw 'Local payload was examined before archive validation.' }
    if ([IO.File]::ReadAllText($ownerModel) -cne 'unlisted synthetic owner file' -or
        [IO.File]::ReadAllText($ownerSettings) -cne 'changed synthetic owner settings') { throw 'Inspection changed synthetic owner state.' }
    [IO.Directory]::Delete($stage, $true)
    if (@(Get-ChildItem -LiteralPath $inspectionRoot.FullName -Force).Count -ne 5 -or (Test-Path -LiteralPath $noResults)) {
        throw 'Archive inspection wrote an unexpected file or directory.'
    }
    $checked++
} finally { $inspectionRoot.Delete($true) }

# The executing lane is not invoked here: it requires the Windows acceptance environment.
$code = $ast.Extent.Text
if ($code.IndexOf('if ($InspectArchiveOnly)') -lt 0 -or
    $code.IndexOf('if ($InspectArchiveOnly)') -ge $code.IndexOf('New-Item -ItemType Directory -Force $ResultsDir') -or
    -not $code.Contains('-RequireOfflineStartup:$EnforceAcceptance') -or
    $code.IndexOf('$bundleManifest = Read-CorporateBoundManifest $packageStream') -lt 0 -or
    $code.IndexOf('$bundleManifest = Read-CorporateBoundManifest $packageStream') -ge
    $code.IndexOf('Expand-CorporateHeldPackage $packageStream $extract') -or
    $code.IndexOf('Expand-CorporateHeldPackage $packageStream $extract') -ge
    $code.IndexOf('$appProc = Start-Process (Join-Path $app') -or
    $code -notmatch 'if \(\$packageLaunchAttempted\)') {
    throw 'Package identity must precede top-level extraction and launch; cleanup must not start an unlaunched package.'
}
$builder = Get-Content -LiteralPath (Join-Path $repoRoot 'scripts/build-corporate-lite.ps1') -Raw
$producerGate = $builder.IndexOf('Assert-PaRuXCorporateNoMachineLocalMembers -Names @($stageFiles', [StringComparison]::Ordinal)
$manifestStarts = $builder.IndexOf('$files = $stageFiles |', [StringComparison]::Ordinal)
$zipStarts = $builder.IndexOf('$zip = New-Object IO.Compression.ZipArchive', [StringComparison]::Ordinal)
$consumerGate = $code.IndexOf('Assert-PaRuXCorporateNoMachineLocalMembers -Names @($archiveFiles.Keys)', [StringComparison]::Ordinal)
$consumerOpen = $code.IndexOf('$reader = $entry.Open()', [StringComparison]::Ordinal)
if ($producerGate -lt 0 -or $manifestStarts -le $producerGate -or $zipStarts -le $manifestStarts -or $consumerGate -lt 0 -or
    $consumerOpen -le $consumerGate -or -not $builder.Contains('Assert-PaRuXCorporateNoMachineLocalMembers -Names $rel')) {
    throw 'The shared exclusion must gate producer hashing/packaging and consumer member reads.'
}
$checked++
$checked++
Write-Host "Corporate portable package-binding checks: $checked PASS. Native acceptance NOT RUN."
