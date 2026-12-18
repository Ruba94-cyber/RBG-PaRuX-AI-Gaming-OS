# Inert fixture for the actual Corporate builder's retrieval staging. No fetch,
# archived distribution, native model loading, signing or installation.
[CmdletBinding()]
param([string]$BuilderPath)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if (-not $BuilderPath) { $BuilderPath = Join-Path $root 'scripts/build-corporate-lite.ps1' }
. (Join-Path $root 'scripts/llama-cpu-pin.ps1')
$tokens = $null; $diagnostics = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($BuilderPath, [ref]$tokens, [ref]$diagnostics)
if ($diagnostics.Count) { throw 'Corporate builder syntax is invalid.' }
foreach ($name in 'Get-PaRuXPinnedAssetDigest', 'Copy-PaRuXPinnedRetrievalEngine') {
    $definition = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if ($definition) { . ([scriptblock]::Create($definition.Extent.Text)) }
}

function Assert-Equal($Actual, $Expected, [string]$Check) {
    if ($Actual -cne $Expected) { throw "Unexpected result: $Check." }
    Write-Host "PASS $Check"
}
function Assert-Refused([scriptblock]$Action, [string]$Expected) {
    $failed = $false
    try { & $Action } catch { $failed = $_.Exception.Message -like $Expected }
    Assert-Equal $failed $true $Expected
}

$base = Join-Path ([IO.Path]::GetTempPath()) ('parux-retrieval-fixture-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $base
try {
    $data = (New-Item -ItemType Directory -Path (Join-Path $base 'data')).FullName
    $null = New-Item -ItemType Directory -Path (Join-Path $data 'ai-runtimes')
    # The earlier builder allocated this ahead of copying. The isolated copy
    # now owns allocation of each exact output folder.
    if (-not (Get-Command Copy-PaRuXPinnedRetrievalEngine -ErrorAction SilentlyContinue)) {
        $null = New-Item -ItemType Directory -Path (Join-Path $data 'ai-runtimes/embeddings')
    }
    $EmbeddingDir = (New-Item -ItemType Directory -Path (Join-Path $base 'cache base')).FullName
    $MultilingualEmbeddingDir = (New-Item -ItemType Directory -Path (Join-Path $base 'cache e5')).FullName
    $MultilingualRerankerDir = (New-Item -ItemType Directory -Path (Join-Path $base 'cache multi')).FullName
    $RerankerDir = (New-Item -ItemType Directory -Path (Join-Path $base 'cache rank')).FullName
    $expected = @{
        embeddings = @('model.onnx', 'vocab.txt', 'tokenizer_config.json', 'config.json')
        'embeddings-e5' = @('model.onnx', 'tokenizer.json')
        'rerank-mmarco' = @('model.onnx', 'tokenizer.json')
        reranker = @('model.onnx', 'vocab.txt')
    }
    foreach ($pair in @(@($EmbeddingDir, 'embeddings'), @($MultilingualEmbeddingDir, 'embeddings-e5'),
                       @($MultilingualRerankerDir, 'rerank-mmarco'), @($RerankerDir, 'reranker'))) {
        $folder, $engine = $pair
        foreach ($name in $expected[$engine]) { [IO.File]::WriteAllText((Join-Path $folder $name), 'ok!') }
        $nested = (New-Item -ItemType Directory -Path (Join-Path $folder 'unexpected')).FullName
        [IO.File]::WriteAllText((Join-Path $nested 'other-file.txt'), 'not part of any engine')
        [IO.File]::WriteAllText((Join-Path $folder 'configuration.bak'), 'unverified cache peer')
    }

    $source = $ast.Extent.Text
    $start = $source.IndexOf('# Only the same pinned runtime files consumed by the offline engines are staged.', [StringComparison]::Ordinal)
    if ($start -lt 0) {
        $start = $source.IndexOf('Copy-Item (Join-Path $EmbeddingDir "*")', [StringComparison]::Ordinal)
        if ($start -lt 0) { throw 'Current builder lacks its known staging boundary.' }
        $end = $source.IndexOf('# The marker lives in app', $start, [StringComparison]::Ordinal)
    } else {
        $end = $source.IndexOf('# --- 3b.', $start, [StringComparison]::Ordinal)
    }
    if ($end -le $start) { throw 'Current builder lacks its post-stage boundary.' }
    $body = $source.Substring($start, $end - $start)
    # Only replace production pin values with matching inert three-byte pins.
    $sha256 = '56c82365edb1088db0c0c18905e3b5f9392582a05bb8372be1b7a78926ad4a1f'
    $gitSha1 = 'e036282ac2422caebdf2413dd15a574e0b0b2c29'
    $body = $body -creplace ', \d+, "sha256", "[0-9a-f]{64}"', ", 3, `"sha256`", `"$sha256`""
    $body = $body -creplace ', \d+, "git-sha1", "[0-9a-f]{40}"', ", 3, `"git-sha1`", `"$gitSha1`""
    . ([scriptblock]::Create($body))
    foreach ($engine in $expected.Keys) {
        $folder = Join-Path $data "ai-runtimes/$engine"
        $actual = @(Get-ChildItem -LiteralPath $folder -Force)
        Assert-Equal (($actual.Name | Sort-Object) -join ',') (($expected[$engine] | Sort-Object) -join ',') "$engine exact members"
        Assert-Equal (@($actual | Where-Object { $_.PSIsContainer -or [IO.File]::ReadAllText($_.FullName) -cne 'ok!' }).Count) 0 "$engine exact bytes"
    }
    $parent = Join-Path $data 'ai-runtimes'
    $goodPin = ,@('model.onnx', 3, 'sha256', $sha256)
    $badPin = ,@('model.onnx', 3, 'sha256', ('0' * 64))
    Assert-Refused { Copy-PaRuXPinnedRetrievalEngine $EmbeddingDir (Join-Path $parent 'embeddings') $goodPin } '*occupied engine folder*'
    Assert-Refused { Copy-PaRuXPinnedRetrievalEngine $EmbeddingDir (Join-Path $parent 'bad') $badPin } '*staged retrieval asset digest mismatch*'
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        $link = Join-Path $base 'linked-source'
        $null = [IO.Directory]::CreateSymbolicLink($link, $EmbeddingDir)
        Assert-Refused { Copy-PaRuXPinnedRetrievalEngine $link (Join-Path $parent 'bad-root') $goodPin } '*ordinary local source and destination ancestors*'
        $linkedLeafRoot = (New-Item -ItemType Directory -Path (Join-Path $base 'linked-leaf-parent')).FullName
        $null = [IO.File]::CreateSymbolicLink((Join-Path $linkedLeafRoot 'model.onnx'), (Join-Path $EmbeddingDir 'model.onnx'))
        Assert-Refused { Copy-PaRuXPinnedRetrievalEngine $linkedLeafRoot (Join-Path $parent 'bad-leaf') $goodPin } '*ordinary local file*'
    }
} finally { Remove-Item -LiteralPath $base -Recurse -Force }
