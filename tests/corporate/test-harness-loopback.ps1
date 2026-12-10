# Inert validation of only the HTTP construction helpers. No socket, package,
# credential, process, native log or machine setting is touched.
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot 'measure-corporate-lite.ps1'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Corporate harness does not parse.' }
foreach ($name in @('Get-CorporateHarnessEndpoint', 'Set-CorporateHarnessBootstrap',
    'New-CorporateHarnessHttpHandler', 'New-CorporateHarnessHttpClient', 'New-CorporateHarnessRequest')) {
    $found = $ast.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    if (!$found) { throw "Missing exact loopback helper: $name" }
    Invoke-Expression $found.Extent.Text
}
$checks = 0
function Require([bool]$Pass, [string]$Name) {
    if (-not $Pass) { throw "Failed: $Name" }
    $script:checks++
}
function Require-Refused([scriptblock]$Call, [string]$Name) {
    $refused = $false
    try { $null = & $Call } catch { $refused = $true }
    Require $refused $Name
}

$local = 'http://127.0.0.1:51123'
$synthetic = '0' * 64
Require ((Get-CorporateHarnessEndpoint $local) -ceq $local) 'exact IPv4 with port'
Require ((Get-CorporateHarnessEndpoint 'http://127.0.0.1:65535') -ceq 'http://127.0.0.1:65535') 'valid dynamic port'
foreach ($address in @(
    'http://127.0.0.1', 'http://127.0.0.1:0', 'http://127.0.0.1:65536', 'http://127.0.0.1:051123',
    'http://127.0.0.1:51123/', 'http://127.0.0.1:51123/test', 'http://127.0.0.1:51123?x=y',
    'http://127.0.0.1:51123#x', 'http://localhost:51123', 'http://127.0.0.2:51123',
    'http://127.1:51123', 'http://[::1]:51123', 'http://2130706433:51123',
    'https://127.0.0.1:51123', 'http://user@127.0.0.1:51123', 'http://example.invalid:51123',
    'http://127.0.0.1:51123@example.invalid', "http://127.0.0.1:51123`n"
)) {
    Require-Refused { Get-CorporateHarnessEndpoint $address } 'ambiguous or non-loopback authority'
}
Set-CorporateHarnessBootstrap ([pscustomobject]@{endpoint = $local; token = $synthetic})
Require ($script:endpoint -ceq $local -and $script:token -ceq $synthetic) 'only a valid bootstrap publishes both fields'
Require-Refused { Set-CorporateHarnessBootstrap ([pscustomobject]@{endpoint = $local; token = 7}) } 'non-string bootstrap token'
Require-Refused { Set-CorporateHarnessBootstrap ([pscustomobject]@{endpoint = 'bad'; token = ('1' * 64)}) } 'invalid bootstrap authority'
Require ($script:endpoint -ceq $local -and $script:token -ceq $synthetic) 'refusal does not replace the reviewed values'

$handler = New-CorporateHarnessHttpHandler
try {
    Require (-not $handler.AllowAutoRedirect -and -not $handler.UseProxy -and
        -not $handler.UseDefaultCredentials -and -not $handler.UseCookies) 'redirect, proxy and ambient credentials disabled'
} finally { $handler.Dispose() }
$client = New-CorporateHarnessHttpClient 9
try { Require ($client.Timeout.TotalSeconds -eq 9) 'existing per-client timeout retained' }
finally { $client.Dispose() }

foreach ($path in @('/api/v1/knowledge/search?q=some%20text%26more&mode=Exact&k=10', '/v1/embeddings', '/api/v1/chat/completions')) {
    $request = New-CorporateHarnessRequest $local $synthetic POST $path
    try {
        Require ($request.RequestUri.Scheme -ceq 'http' -and $request.RequestUri.Host -ceq '127.0.0.1' -and
            $request.RequestUri.Port -eq 51123 -and $request.RequestUri.PathAndQuery -ceq $path -and
            @($request.Headers.GetValues('X-PaRuX-Token'))[0] -ceq $synthetic) 'exact admitted API request'
    } finally { $request.Dispose() }
}
foreach ($path in @(
    'https://example.invalid/api/v1/ping', '//example.invalid/api/v1/ping', '/api/v1/../ping',
    '/api/v1/ping#fragment', '/api/v1/p%2fing', '/api/v1/p\ing', '/api/v1/ping?x=%2',
    '/api/v1/ping?x=1&', '/api/v1/ping?', "/api/v1/pi`nng", '/api/v2/ping'
)) {
    Require-Refused { New-CorporateHarnessRequest $local $synthetic POST $path } 'ambiguous or unsigned request path'
}
Require-Refused { New-CorporateHarnessRequest $local 'NOT_A_TOKEN' POST '/api/v1/ping' } 'token shape refused before header'
Require-Refused { New-CorporateHarnessRequest $local $synthetic CONNECT '/api/v1/ping' } 'unsupported method not constructed'

# Both native send paths must go through the same local handler/request helpers.
foreach ($name in @('Api', 'Ask-Chat')) {
    $send = $ast.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true)
    Require ($null -ne $send -and $send.Extent.Text.Contains('New-CorporateHarnessRequest') -and
        !$send.Extent.Text.Contains('HttpRequestMessage]::new')) "shared local request guard: $name"
}
Write-Host "PASS: $checks inert Corporate loopback assertions. Windows transport and OS egress NOT RUN."
