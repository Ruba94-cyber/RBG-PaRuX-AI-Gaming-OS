<#
.SYNOPSIS
  Live acceptance probe for goal-driven research automation (PRX-AUTO-002/003/004) on a real PC.

.DESCRIPTION
  Starts an ISOLATED PaRuX.Server (own data root under .ai\artifacts, copy of a local llama runtime and one GGUF),
  turns Internet on for that instance only, then drives the owner-only goal-research API exactly as the desktop does:
  public search on an owner-approved host -> reviewed page reads -> bounded collection -> owner-approved local-draft
  schedule -> enabled schedule -> wait for the run -> read the saved outcome.

  It never publishes anything, never touches the user's real data root, and stops the server at the end. Nothing is
  counted as PASS here: it prints observations and exits non-zero only on a transport/start failure. A human or a
  follow-up check judges quality (independent sources, dated evidence, ten ideas only when evidence supports them).

.PARAMETER ServerExe     PaRuX.Server.exe (self-contained build).
.PARAMETER ModelFile     A local GGUF used for every AI step (no cloud fallback is configured).
.PARAMETER RuntimeDir    A llama.cpp runtime folder (contains llama-server.exe).
.PARAMETER Phrase        Public search phrase (never the private goal).
.PARAMETER Hosts         Candidate public hosts; the first ones returning leads are approved for the scope.
.PARAMETER PrivateGoal   Private goal text for the local draft stage (stays local, never a query).
#>
param(
    [Parameter(Mandatory)][string]$ServerExe,
    [Parameter(Mandatory)][string]$ModelFile,
    [Parameter(Mandatory)][string]$RuntimeDir,
    [string]$Phrase = '3D printing trends',
    [string[]]$Hosts = @('all3dp.com', 'hackaday.com', 'www.tomshardware.com', 'www.printables.com'),
    [string]$PrivateGoal = 'Propose ten 3D-printable product ideas that match current public demand, each with the source link and date, separating observed demand from my own predictions. Then draft one short social post for the best idea. Draft only; do not publish.',
    [int]$MaxPages = 4,
    [int]$MaximumIdeas = 10,
    [int]$RunTimeoutMinutes = 25,
    [string]$WorkRoot = ''
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $WorkRoot) { $WorkRoot = Join-Path $repo ('.ai\artifacts\goal-live-' + (Get-Date -Format 'yyyyMMddTHHmmss')) }
New-Item -ItemType Directory -Force $WorkRoot | Out-Null
$data = Join-Path $WorkRoot 'data'
$ai = Join-Path $data 'LocalAI'
New-Item -ItemType Directory -Force (Join-Path $ai 'models'), (Join-Path $ai 'runtime') | Out-Null
Copy-Item -LiteralPath $ModelFile -Destination (Join-Path $ai 'models') -Force
Copy-Item -LiteralPath $RuntimeDir -Destination (Join-Path $ai 'runtime') -Recurse -Force
$log = Join-Path $WorkRoot 'observations.log'
function Say([string]$m) { $line = ('[{0}] {1}' -f (Get-Date -Format 'HH:mm:ss'), $m); Write-Host $line; Add-Content -LiteralPath $log -Value $line }

$env:PARUX_DATA_ROOT = $data
$env:PARUX_LOCALAI_STATE_DIR = $data
Remove-Item Env:PARUX_CORPORATE -ErrorAction SilentlyContinue
$proc = Start-Process -FilePath $ServerExe -PassThru -WindowStyle Hidden -WorkingDirectory (Split-Path $ServerExe) `
    -RedirectStandardOutput (Join-Path $WorkRoot 'server.out') -RedirectStandardError (Join-Path $WorkRoot 'server.err')
try {
    $boot = Join-Path $data 'server\bootstrap.json'
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline -and -not (Test-Path $boot) -and -not $proc.HasExited) { Start-Sleep -Milliseconds 300 }
    if (-not (Test-Path $boot)) { throw 'The isolated server did not publish bootstrap.json.' }
    $b = Get-Content $boot -Raw | ConvertFrom-Json
    $base = $b.endpoint.TrimEnd('/'); $h = @{ 'X-PaRuX-Token' = $b.token }
    Say "Isolated server up at $base (data root under $WorkRoot)"

    function Api([string]$Method, [string]$Path, $Body = $null, [int]$TimeoutSec = 120) {
        $p = @{ Uri = $base + $Path; Method = $Method; Headers = $h; TimeoutSec = $TimeoutSec; SkipHttpErrorCheck = $true; ContentType = 'application/json' }
        if ($null -ne $Body) { $p.Body = ($Body | ConvertTo-Json -Depth 8) }
        $r = Invoke-WebRequest @p
        $json = $null; try { $json = $r.Content | ConvertFrom-Json } catch { }
        [pscustomobject]@{ Status = [int]$r.StatusCode; Json = $json; Text = $r.Content }
    }

    $r = Api 'POST' '/api/v1/internet' @{ enabled = $true }
    Say "Internet switch (this isolated instance only): HTTP $($r.Status)"
    if ($r.Status -ne 200) { throw "Could not enable Internet for the probe: $($r.Text)" }

    # 1. public search on owner-approved hosts
    $approved = @(); $leadsByHost = @{}
    foreach ($host_ in $Hosts) {
        $d = Api 'POST' '/api/v1/workflows/goal-research/discover' @{ searchPhrase = $Phrase; approvedHost = $host_; confirmPublicSearch = $true } 120
        $n = if ($d.Json -and $d.Json.leads) { @($d.Json.leads).Count } else { 0 }
        Say "discover host=$host_ HTTP $($d.Status) leads=$n"
        if ($n -gt 0) { $approved += $host_; $leadsByHost[$host_] = $d.Json.leads }
        if ($approved.Count -ge 2) { break }
    }
    if ($approved.Count -eq 0) { Say 'NO LEADS from any approved host: public search returned nothing (not a pass).'; exit 3 }
    foreach ($host_ in $approved) { foreach ($lead in @($leadsByHost[$host_]) | Select-Object -First 3) { Say ("  lead [{0}] {1}" -f $host_, $lead.title) } }

    # 2. reviewed bounded collection (immediate, read-only)
    $scope = @{ searchPhrase = $Phrase; approvedHosts = $approved; maxPages = $MaxPages }
    $c = Api 'POST' '/api/v1/workflows/goal-research/collect' @{ scope = $scope; confirmScopedRead = $true } 150
    $pages = if ($c.Json -and $c.Json.result) { $c.Json.result.pages } elseif ($c.Json) { $c.Json.pages } else { @() }
    Say "collect HTTP $($c.Status) pages=$(@($pages).Count) attempted=$($c.Json.attemptedPages) duplicates=$($c.Json.duplicateExcerpts)"
    foreach ($pg in @($pages)) { Say ("  page {0} | declaredPublication={1} | {2} chars" -f $pg.url, ($pg.declaredPublication.value), ([string]$pg.excerpt).Length) }

    # 3. owner-approved standing scope with local drafting, then enable (explicit confirmations)
    $ap = Api 'POST' '/api/v1/workflows/goal-research/draft-approvals' @{
        scope = $scope; intervalMinutes = 60; confirmStandingScope = $true
        privateGoal = $PrivateGoal; maximumIdeas = $MaximumIdeas; confirmLocalDraft = $true }
    Say "draft-approval HTTP $($ap.Status)"
    if ($ap.Status -ne 200) { Say "approval body: $($ap.Text)"; exit 4 }
    $rev = $ap.Json.revision
    $en = Api 'PUT' "/api/v1/workflows/goal-research/schedules/$rev" @{ enabled = $true; confirmEnable = $true }
    Say "schedule enable HTTP $($en.Status)"

    # 4. wait for one run to settle
    $end = (Get-Date).AddMinutes($RunTimeoutMinutes); $last = ''
    while ((Get-Date) -lt $end) {
        Start-Sleep -Seconds 15
        $s = Api 'GET' "/api/v1/workflows/goal-research/schedules/$rev"
        $o = $s.Json
        $state = "running=$($o.running) lastOutcome=$($o.lastOutcome) next=$($o.nextDueUtc)"
        if ($state -ne $last) { Say "schedule: $state"; $last = $state }
        if (-not $o.running -and $o.lastOutcome) { break }
    }
    # 5. stop the schedule so nothing recurs, then record the saved details
    Api 'PUT' "/api/v1/workflows/goal-research/schedules/$rev" @{ enabled = $false; confirmEnable = $false } | Out-Null
    $final = Api 'GET' "/api/v1/workflows/goal-research/schedules/$rev"
    $final.Text | Set-Content -LiteralPath (Join-Path $WorkRoot 'schedule-final.json') -Encoding UTF8
    Say "final schedule details saved: $(Join-Path $WorkRoot 'schedule-final.json')"
    Get-ChildItem -LiteralPath $data -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match 'goal|research' } | ForEach-Object { Say ("  saved: " + $_.FullName.Substring($data.Length)) }
    Say 'Probe finished. Judge the saved output (sources, dates, independence, ideas count, drafts-only) before any status change.'
}
finally {
    try { if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force } } catch { }
    Get-Process -Name llama-server -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($WorkRoot, [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue
}
