function Get-PaRuXCorporateEntryPointText {
    # Exact inert release templates. Never execute these as part of archive inspection.
    return [ordered]@{
        'app/parux.corporate' = 'PaRuX Corporate Lite Offline: AI + documents only, no cloud.'
        'launchers/Start PaRuX Corporate Lite.cmd' = @'
@echo off
rem Corporate offline default: no external HTTP, data in the PaRuXData folder of the package (one level above "launchers").
setlocal DisableDelayedExpansion
for %%I in ("%~dp0..") do set "PARUX_PACKAGE=%%~fI"
set "PARUX_CORPORATE=1"
set "PARUX_CORPORATE_MODEL_DOWNLOADS=0"
set "PARUX_DATA_ROOT=%PARUX_PACKAGE%\PaRuXData"
set "PARUX_LOCALAI_STATE_DIR=%PARUX_PACKAGE%\PaRuXData"
start "" "%PARUX_PACKAGE%\PaRuX.exe"
'@
        'launchers/Start PaRuX Corporate Model Downloads.cmd' = @'
@echo off
rem Use only with IT approval. Allows GGUF model transfers, not cloud inference.
setlocal DisableDelayedExpansion
for %%I in ("%~dp0..") do set "PARUX_PACKAGE=%%~fI"
set "PARUX_CORPORATE=1"
set "PARUX_CORPORATE_MODEL_DOWNLOADS=1"
set "PARUX_DATA_ROOT=%PARUX_PACKAGE%\PaRuXData"
set "PARUX_LOCALAI_STATE_DIR=%PARUX_PACKAGE%\PaRuXData"
start "" "%PARUX_PACKAGE%\PaRuX.exe"
'@
        'launchers/Start PaRuX Corporate Lite (CPU only).cmd' = @'
@echo off
rem IT option: force the CPU engine only. The bundled Vulkan (GPU) engine is never started.
setlocal DisableDelayedExpansion
for %%I in ("%~dp0..") do set "PARUX_PACKAGE=%%~fI"
set "PARUX_CORPORATE=1"
set "PARUX_CORPORATE_MODEL_DOWNLOADS=0"
set "PARUX_CORPORATE_GPU=0"
set "PARUX_DATA_ROOT=%PARUX_PACKAGE%\PaRuXData"
set "PARUX_LOCALAI_STATE_DIR=%PARUX_PACKAGE%\PaRuXData"
start "" "%PARUX_PACKAGE%\PaRuX.exe"
'@
    }
}

function Write-PaRuXCorporateEntryPointText([string]$Path, [string]$Text) {
    $lf = $Text.Replace("`r`n", "`n") + "`n"
    [IO.File]::WriteAllText($Path, $lf.Replace("`n", "`r`n"), [Text.Encoding]::ASCII)
}
