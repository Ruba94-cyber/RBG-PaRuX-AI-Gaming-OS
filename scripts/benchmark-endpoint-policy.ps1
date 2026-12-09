# Shared benchmark transport fence. This file defines functions and has no startup effects.
function Resolve-BenchmarkBaseUrl([string]$Name, [string]$RawUrl) {
    $uri = $null
    if (-not [uri]::TryCreate($RawUrl, [UriKind]::Absolute, [ref]$uri) -or
        $uri.Scheme -cnotin @('http', 'https') -or -not $uri.Host -or
        $uri.UserInfo -or $uri.Query -or $uri.Fragment) {
        throw 'Benchmark endpoint must be an absolute HTTP(S) base URL without user info, query or fragment.'
    }
    # Only the named PaRuX endpoint receives the desktop credential. Do not resolve a
    # hostname or accept a path prefix for that connection; use the local Core port.
    if ($Name -ieq 'parux' -and
        ($uri.DnsSafeHost -cnotin @('127.0.0.1', '::1') -or $uri.AbsolutePath -cne '/')) {
        throw 'The PaRuX benchmark endpoint must be the root of a numeric loopback URL.'
    }
    return $uri.AbsoluteUri.TrimEnd('/')
}

function Resolve-BenchmarkPaRuXToken([string]$BaseUrl, [string]$Provided) {
    $target = Resolve-BenchmarkBaseUrl -Name 'parux' -RawUrl $BaseUrl
    if (-not [string]::IsNullOrWhiteSpace($Provided)) { return $Provided }
    if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) { return '' }
    $bootstrap = Join-Path $env:LOCALAPPDATA 'PaRuX\server\bootstrap.json'
    if (-not (Test-Path -LiteralPath $bootstrap -PathType Leaf)) { return '' }
    try {
        $state = Get-Content -LiteralPath $bootstrap -Raw | ConvertFrom-Json
        $expected = Resolve-BenchmarkBaseUrl -Name 'parux' -RawUrl ([string]$state.endpoint)
        if ($expected -cne $target) { return '' }
        return [string]$state.token
    } catch { return '' }
}
