$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot 'measure-corporate-lite.ps1'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "Corporate harness does not parse: $errors" }
foreach ($name in @('Invoke-LowMemoryFallbackStage', 'Test-LowMemoryReadyStream', 'Test-LowMemoryReadyAnswer', 'Get-LowMemoryServerIdentity', 'New-CorporateRunSummary', 'Test-CorporatePackageDescendant')) {
    $fn = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name }, $true)
    if ($fn) { Invoke-Expression $fn.Extent.Text }
}
if (-not (Get-Command Invoke-LowMemoryFallbackStage -ErrorAction SilentlyContinue)) { throw 'Low-memory stage missing' }

# Invoke the actual measurement stage with inert observations and a disposable directory.
# None of these doubles may launch a process, query Windows, or perform an HTTP request.
function Start-Process {
    param($FilePath, [switch]$PassThru, $WorkingDirectory, $WindowStyle, $ArgumentList)
    [pscustomobject]@{ HasExited = $false }
}
function Expand-CorporateHeldPackage($Stream, $Root) {
    $server = Join-Path $Root 'PaRuX-Corporate-Lite/PaRuXData/server'
    New-Item -ItemType Directory $server -Force | Out-Null
    Set-Content (Join-Path $server 'bootstrap.json') '{}'
    Set-Content (Join-Path $Root 'hog.ready') 'ready'
}
function Set-CorporateHarnessBootstrap($Config) {}
function Get-CimInstance($ClassName) { [pscustomobject]@{ TotalVisibleMemorySize = 8MB; FreePhysicalMemory = 2MB } }
function Invoke-AppExitRequest($Package) { $script:exitRequested = $true; 'inert' }
function Get-Process {
    param($ErrorAction)
    if ($script:exitRequested) { return }
    for ($id = 1; $id -le $script:pidCount; $id++) {
        $process = [pscustomobject]@{ Path = Join-Path $script:fixtureRoot 'llama-server.exe'; ProcessName = 'llama-server'; Id = $id }
        $started = [datetime]::new(2025, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
        if ($script:chatCount -eq 2 -and $script:startCase -eq 'Recycled') { $started = $started.AddSeconds(1) }
        if ($script:chatCount -eq 2 -and $script:startCase -eq 'Default') { $started = [datetime]::MinValue }
        if ($script:chatCount -eq 2 -and $script:startCase -eq 'Unspecified') { $started = [datetime]::SpecifyKind($started, [DateTimeKind]::Unspecified) }
        if ($script:chatCount -eq 2 -and $script:startCase -eq 'Unreadable') {
            $process | Add-Member -MemberType ScriptProperty -Name StartTime -Value { throw 'Synthetic unavailable start metadata' }
        } else {
            $process | Add-Member -NotePropertyName StartTime -NotePropertyValue $started
        }
        $process
    }
}
function Api($Method, $Path, $Body, $Timeout) {
    switch -Exact ($Path) {
        '/api/v1/knowledge/search?q=ping' { return @{ Status = 200 } }
        '/api/v1/runtime/status' {
            if ($script:busyCase) {
                $status = @{ activeModelPath = 'Qwen3-4B-fixture.gguf' }
                if ($script:busyCase -eq 'Unrelated') { $status.diagnostic = 'Your PC is busy; replies may be slower.' }
                elseif ($script:busyCase -eq 'WrongType') { $status.corporateMemoryBusyNotice = @('Your PC is busy; replies may be slower.') }
                elseif ($script:busyCase -eq 'English') { $status.corporateMemoryBusyNotice = 'Your PC is busy; replies may be slower.' }
                else { $status.corporateMemoryBusyNoticeIt = 'Il PC è molto occupato: le risposte potrebbero essere più lente.' }
                $json = if ($script:busyCase -eq 'ArrayRoot') { ,@($status) } else { $status }
                return @{
                    Status = if ($script:busyCase -eq 'HttpError') { 503 } else { 200 }
                    Json = $json
                    Text = ($status | ConvertTo-Json -Compress)
                }
            }
            return @{ Status = 200; Json = @{
                activeModelPath = 'Qwen3-0.6B-fixture.gguf'
                corporateMemoryFallbackNotice = 'Not enough memory for the default model'
                corporateMemoryFallbackNoticeIt = 'Memoria insufficiente per il modello predefinito'
            } }
        }
        '/api/v1/chat/completions' {
            $script:chatCount++
            $bodyText = if ($script:chatCount -eq 1) { $script:firstReply } else { $script:secondReply }
            return @{ Status = 200; Json = $(try { $bodyText | ConvertFrom-Json } catch { $null }); Text = $bodyText }
        }
        default { throw 'Unexpected synthetic probe' }
    }
}

$ready = '{"choices":[{"index":0,"message":{"role":"assistant","content":" Ready. "},"finish_reason":"stop"}]}'
$blank = $ready.Replace(' Ready. ', '')
$wrong = $ready.Replace(' Ready. ', 'not ready')
$malformed = $ready.Replace('" Ready. "', '42')
$truncated = $ready.Replace('"stop"', '"length"')
$wrongRole = $ready.Replace('"assistant"', '"user"')
$wrongChoice = $ready.Replace('"index":0', '"index":1')
$applicationError = $ready.Insert(1, '"error":{"message":"fixture"},')
$stream = @(
    'data: {"parux_event":"model_routed","selectedModel":"fixture"}', ''
    'data: {"choices":[{"finish_reason":null,"index":0,"delta":{"role":"assistant","content":null}}]}', ''
    'data: {"choices":[{"finish_reason":null,"index":0,"delta":{"content":"rea"}}]}', ''
    'data: {"choices":[{"finish_reason":null,"index":0,"delta":{"content":"dy"}}]}', ''
    'data: {"choices":[{"finish_reason":"stop","index":0,"delta":{}}]}', ''
    'data: [DONE]', '') -join "`n"
$cases = @(
    @{ Label = 'Complete stream from the app route'; First = $stream; Second = $stream; Count = 1; Pass = $true }
    @{ Label = 'Stream cut before DONE'; First = $stream; Second = $stream.Replace('data: [DONE]', ''); Count = 1; Pass = $false }
    @{ Label = 'Stream stopped by length'; First = $stream.Replace('"stop"', '"length"'); Second = $stream; Count = 1; Pass = $false }
    @{ Label = 'Stream with a wrong answer'; First = $stream; Second = $stream.Replace('"dy"', '"d"'); Count = 1; Pass = $false }
    @{ Label = 'Stream with an error event'; First = $stream.Replace('"parux_event":"model_routed"', '"error":"fixture"'); Second = $stream; Count = 1; Pass = $false }
    @{ Label = 'Stream with malformed JSON'; First = $stream.Replace('"delta":{}}]}', '"delta":{'); Second = $stream; Count = 1; Pass = $false }
    @{ Label = 'Stream with another role'; First = $stream.Replace('"assistant"', '"user"'); Second = $stream; Count = 1; Pass = $false }
    @{ Label = 'Stream with another choice'; First = $stream.Replace('"index":0', '"index":1'); Second = $stream; Count = 1; Pass = $false }
    @{ Label = 'Actual fallback and reused process'; First = $ready; Second = $ready; Count = 1; Pass = $true }
    @{ Label = 'Busy notice from exact Italian status field only'; First = $ready; Second = $ready; Count = 1; Busy = 'Typed'; Pass = $true; Provenance = $true }
    @{ Label = 'Busy notice from exact English status field only'; First = $ready; Second = $ready; Count = 1; Busy = 'English'; Pass = $true; Provenance = $true }
    @{ Label = 'Busy notice from an array root is not a runtime status'; First = $ready; Second = $ready; Count = 1; Busy = 'ArrayRoot'; Pass = $false; Provenance = $true }
    @{ Label = 'Busy phrase in unrelated status field'; First = $ready; Second = $ready; Count = 1; Busy = 'Unrelated'; Pass = $false; Provenance = $true }
    @{ Label = 'Busy notice of the wrong JSON type'; First = $ready; Second = $ready; Count = 1; Busy = 'WrongType'; Pass = $false; Provenance = $true }
    @{ Label = 'Busy notice on failed status response'; First = $ready; Second = $ready; Count = 1; Busy = 'HttpError'; Pass = $false; Provenance = $true }
    @{ Label = 'Blank first answer'; First = $blank; Second = $ready; Count = 1; Pass = $false }
    @{ Label = 'Wrong second answer'; First = $ready; Second = $wrong; Count = 1; Pass = $false }
    @{ Label = 'Malformed answer'; First = $malformed; Second = $ready; Count = 1; Pass = $false }
    @{ Label = 'Truncated second answer'; First = $ready; Second = $truncated; Count = 1; Pass = $false }
    @{ Label = 'Wrong answer role'; First = $wrongRole; Second = $ready; Count = 1; Pass = $false }
    @{ Label = 'Wrong choice'; First = $ready; Second = $wrongChoice; Count = 1; Pass = $false }
    @{ Label = 'Application error with HTTP 200'; First = $applicationError; Second = $ready; Count = 1; Pass = $false }
    @{ Label = 'Recycled PID'; First = $ready; Second = $ready; Count = 1; Start = 'Recycled'; Pass = $false }
    @{ Label = 'Unreadable start timestamp'; First = $ready; Second = $ready; Count = 1; Start = 'Unreadable'; Pass = $false }
    @{ Label = 'Unspecified start timestamp'; First = $ready; Second = $ready; Count = 1; Start = 'Unspecified'; Pass = $false }
    @{ Label = 'Default start timestamp'; First = $ready; Second = $ready; Count = 1; Start = 'Default'; Pass = $false }
    @{ Label = 'Two processes do not prove exact reuse'; First = $ready; Second = $ready; Count = 2; Pass = $false }
)
$LowMemoryExtraGiB = 1.8
$StartTimeoutSeconds = 1
$packageStream = $null
$passed = 0
foreach ($case in $cases) {
    $script:fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('parux-low-memory-fixture-' + [guid]::NewGuid().ToString('N'))
    $script:pidCount = $case.Count
    $script:startCase = $case.Start
    $script:busyCase = $case.Busy
    $script:firstReply = $case.First
    $script:secondReply = $case.Second
    $script:exitRequested = $false
    $script:chatCount = 0
    try {
        $result = Invoke-LowMemoryFallbackStage $script:fixtureRoot
        if ($result.error -or $script:chatCount -ne 2) { throw "Inert stage did not complete: $($result.error)" }
        $summary = New-CorporateRunSummary @{ acceptance = @{ enforced = $true; passed = $result.pass }; portable_stage_lowmemory = $result } @{} @{} 'fixture'
        $stageStatus = if ($case.Pass) { 'PASS' } else { 'FAIL' }
        if ($result.pass -eq $case.Pass -and $summary.stages.portable_stage_lowmemory -ceq $stageStatus -and
            (-not $case.Provenance -or ($result.notice_source -ceq 'Core runtime status API' -and
                $result.native_notice_ui -ceq 'NOT RUN' -and -not $result.Contains('busy_notice_visible')))) {
            $passed++
        } else { Write-Host "FAIL $($case.Label)" }
    } finally {
        Remove-Item -LiteralPath $script:fixtureRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Write-Host "$passed/$($cases.Count) inert low-memory evidence cases passed."
if ($passed -ne $cases.Count) { throw 'Low-memory stage accepted invalid evidence.' }
