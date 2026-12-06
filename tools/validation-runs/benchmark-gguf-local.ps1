<#
.SYNOPSIS
  Measures one GGUF on this PC with a given llama-server build: load time, prompt and generation tokens/s, VRAM and RAM.

.DESCRIPTION
  Starts llama-server on a loopback port with the supplied arguments, waits for /health, sends a fixed short prompt and a
  longer one a few times (greedy, fixed n_predict) and reads the server's own timings. It prints one JSON object and always
  stops the server. It never touches PaRuX data. Use it to produce LOCAL EVIDENCE for a model/quantisation/engine pairing
  (the recommendation engine must prefer this over any static list). Nothing here is a pass/fail verdict.

.EXAMPLE
  .\benchmark-gguf-local.ps1 -ServerExe C:\x\llama-server.exe -Model C:\x\m-00001-of-00002.gguf -Label q3 -ExtraArgs '-ngl','99','--fit','on'
#>
param(
    [Parameter(Mandatory)][string]$ServerExe,
    [Parameter(Mandatory)][string]$Model,
    [string]$Label = 'run',
    [string[]]$ExtraArgs = @('-ngl', '99', '--fit', 'on'),
    [int]$ContextSize = 8192,
    [int]$Port = 18089,
    [int]$Runs = 3,
    [int]$PredictTokens = 160,
    [int]$StartTimeoutSeconds = 900,
    [string]$OutFile = ''
)
$ErrorActionPreference = 'Stop'
$args_ = @('-m', ('"' + $Model + '"'), '--host', '127.0.0.1', '--port', "$Port", '-c', "$ContextSize", '-np', '1', '--no-webui') + $ExtraArgs
$log = Join-Path ([IO.Path]::GetTempPath()) ("bench-$Label-" + [guid]::NewGuid().ToString('N') + '.log')
$sw = [Diagnostics.Stopwatch]::StartNew()
$proc = Start-Process -FilePath $ServerExe -ArgumentList $args_ -PassThru -WindowStyle Hidden -RedirectStandardError $log -RedirectStandardOutput "$log.out"
$result = [ordered]@{ label = $Label; model = (Split-Path $Model -Leaf); args = ($args_ -join ' '); build = (Split-Path (Split-Path $ServerExe) -Leaf) }
try {
    $ready = $false
    while ($sw.Elapsed.TotalSeconds -lt $StartTimeoutSeconds -and -not $proc.HasExited) {
        try { if ((Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 3).status -eq 'ok') { $ready = $true; break } } catch { }
        Start-Sleep -Seconds 2
    }
    $result.loaded = $ready
    $result.loadSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
    if (-not $ready) {
        $result.error = if ($proc.HasExited) { "server exited with code $($proc.ExitCode)" } else { 'timed out while loading' }
        $result.logTail = @(Get-Content $log -Tail 12 -ErrorAction SilentlyContinue)
        return
    }
    $prompts = @(
        @{ name = 'short'; text = 'Explain in three sentences why the sky is blue.' },
        @{ name = 'long'; text = (('The quick brown fox jumps over the lazy dog. ' * 120) + ' Summarise the previous text in one sentence.') }
    )
    $rows = @()
    foreach ($p in $prompts) {
        for ($i = 0; $i -lt $Runs; $i++) {
            $body = @{ prompt = $p.text; n_predict = $PredictTokens; temperature = 0; cache_prompt = $false } | ConvertTo-Json
            $r = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/completion" -Method Post -Body $body -ContentType 'application/json' -TimeoutSec 600
            $rows += [ordered]@{ prompt = $p.name; run = $i + 1; promptTokens = $r.timings.prompt_n; promptTps = [math]::Round($r.timings.prompt_per_second, 1)
                genTokens = $r.timings.predicted_n; genTps = [math]::Round($r.timings.predicted_per_second, 1) }
        }
    }
    $result.runs = $rows
    $gen = @($rows | Where-Object { $_.prompt -eq 'short' } | ForEach-Object { $_.genTps })
    $result.shortGenTpsMedian = ($gen | Sort-Object)[[int](($gen.Count - 1) / 2)]
    $result.sample = ($r.content -replace '\s+', ' ').Substring(0, [Math]::Min(200, ($r.content -replace '\s+', ' ').Length))
    $smi = & nvidia-smi --query-gpu=memory.used,memory.total --format=csv,noheader,nounits 2>$null
    $result.vramUsedMiB = [int](($smi -split ',')[0].Trim())
    $proc.Refresh(); $result.serverWorkingSetMiB = [int]($proc.WorkingSet64 / 1MB)
    $result.freeRamGiBAfter = [math]::Round((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB, 1)
}
finally {
    try { if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force } } catch { }
    $json = $result | ConvertTo-Json -Depth 6
    if ($OutFile) { Set-Content -LiteralPath $OutFile -Value $json -Encoding UTF8 }
    $json
}
