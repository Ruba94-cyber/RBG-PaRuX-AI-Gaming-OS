# Do not inherit an owner's separate acceptance into the unified local runner.
# Keep these keys aligned with explicit owner inputs in server/UI pilot Facts.
function Assert-PaRuXUnifiedLocalPilotInputs {
    $pilotKeys = @(
        'PARUX_LIVE_HF_SMOKE', 'PARUX_COMFY_REAL_ROOT', 'PARUX_REAL_GGUF_COMFY_ROOT',
        'PARUX_BIC11_LLAMA_ENDPOINT', 'PARUX_BIC11_LOG',
        'PARUX_LLAMA_SMOKE_PORT', 'PARUX_LLAMA_SMOKE_KEY_FILE',
        'PARUX_REAL_CUTOUT_OUT', 'PARUX_PLAYNITE_REAL', 'PARUX_PLAYNITE_LIBRARY',
        'PARUX_STARTUP_DRYRUN_REAL', 'PARUX_REAL_SETTINGS', 'PARUX_PRINT_REAL_TOPOLOGY',
        'PARUX_REAL_GAMES_DIR', 'PARUX_REAL_STEAM_ROOT', 'PARUX_REAL_ROMS_DIR', 'PARUX_REAL_INSTALLER',
        'PARUX_CHARACTER_SMOKE_DIR', 'PARUX_CHARACTER_GRAPH_DIR',
        'PARUX_DUMP_FOLDERS', 'PARUX_DUMP_FILE', 'PARUX_PROBE_SCRIPTS',
        'PARUX_BIC08_MODEL_DIR', 'PARUX_BIC08_WORKER', 'PARUX_BIC10_CORPUS_ROOT',
        'PARUX_REAL_GOAL_HOSTS', 'PARUX_UAI04_REAL_CHAT',
        'PARUX_REAL_CODING_APP', 'PARUX_REAL_CODING_WORKSPACE'
    )
    $configured = @(foreach ($key in $pilotKeys) {
        if (-not [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($key, 'Process'))) {
            $key
        }
    })
    if ($configured.Count -gt 0) {
        throw ('Unified local validation does not inherit separate owner pilot inputs. Use a fresh shell without these variables: ' + ($configured -join ', ') + '.')
    }
}
