# A positive session signal is necessary, not proof of an unlocked foreground desktop.
function Test-PaRuXUiSmokeSessionSignal([bool]$UserInteractive, [int]$SessionId) {
    return $UserInteractive -and $SessionId -gt 0
}

function Get-PaRuXUiSmokeSessionSignal {
    try {
        $current = [Diagnostics.Process]::GetCurrentProcess()
        try {
            if (Test-PaRuXUiSmokeSessionSignal -UserInteractive ([Environment]::UserInteractive) -SessionId ($current.SessionId)) {
                return 'OBSERVED INTERACTIVE SESSION SIGNALS'
            }
            return 'NOT INTERACTIVE'
        } finally { $current.Dispose() }
    } catch { return 'NOT VERIFIED' }
}

function Assert-PaRuXUiSmokeSession {
    if ((Get-PaRuXUiSmokeSessionSignal) -cne 'OBSERVED INTERACTIVE SESSION SIGNALS') {
        throw 'PaRuX UI smoke requires a logged-in interactive Windows desktop. Open native x64 PowerShell from that desktop and retry; omit -UiSmoke for non-UI validation.'
    }
}
