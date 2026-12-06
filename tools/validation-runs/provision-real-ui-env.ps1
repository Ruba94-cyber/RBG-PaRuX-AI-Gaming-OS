<#
.SYNOPSIS
  Builds the isolated environment the opt-in real-model UI tests need (RealCodingProduct layout).

.DESCRIPTION
  Creates <Root>\{data,state,localai} with a copy of ONE local GGUF and ONE llama.cpp runtime and a
  data\localai-paths.json pointing at it. Nothing of the user's real PaRuX data is read or changed. Prints the
  environment variables the tests expect; the caller sets them for the test process only.

.PARAMETER Root        New folder (must not exist or must be empty).
.PARAMETER ModelFile   A local GGUF.
.PARAMETER RuntimeDir  A llama.cpp runtime folder (contains llama-server.exe).
.PARAMETER AppExe      The PaRuX.exe under test (needs a PaRuX.Server folder beside it).
#>
param(
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)][string]$ModelFile,
    [Parameter(Mandatory)][string]$RuntimeDir,
    [Parameter(Mandatory)][string]$AppExe
)
$ErrorActionPreference = 'Stop'
if ((Test-Path $Root) -and (Get-ChildItem $Root -Force | Select-Object -First 1)) { throw "Root '$Root' is not empty." }
$data = Join-Path $Root 'data'; $state = Join-Path $Root 'state'; $ai = Join-Path $Root 'localai'
New-Item -ItemType Directory -Force $data, $state, (Join-Path $ai 'models'), (Join-Path $ai 'runtime') | Out-Null
Copy-Item -LiteralPath $ModelFile -Destination (Join-Path $ai 'models') -Force
Copy-Item -LiteralPath $RuntimeDir -Destination (Join-Path $ai 'runtime') -Recurse -Force
@{ Root = $ai } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $data 'localai-paths.json') -Encoding UTF8
if (-not (Test-Path (Join-Path (Split-Path $AppExe) 'PaRuX.Server\PaRuX.Server.exe'))) {
    Write-Warning 'There is no PaRuX.Server\PaRuX.Server.exe beside the app: the Core will not start from this layout.'
}
Write-Host "PARUX_REAL_CODING_APP=$AppExe"
Write-Host "PARUX_REAL_CODING_ENV=$Root"
Write-Host "PARUX_REAL_CODING_ARTIFACTS=$(Join-Path $Root 'artifacts')"
