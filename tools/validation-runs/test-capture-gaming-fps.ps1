# Offline source/argument and synthetic CSV checks. Does not start PresentMon or a game.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$subject = Join-Path $PSScriptRoot 'capture-gaming-fps.ps1'
$tokens = $errors = $null
$null = [System.Management.Automation.Language.Parser]::ParseFile($subject, [ref]$tokens, [ref]$errors)
if (@($errors).Count -ne 0) { throw 'Capture script has PowerShell parser errors.' }
. $subject

function Assert-Throws([scriptblock]$Action) {
    try { & $Action } catch { return }
    throw 'Expected invalid inert input to be refused.'
}

$fixture = Join-Path ([IO.Path]::GetTempPath()) ('parux-presentmon-test-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($fixture)
try {
    $csv = Join-Path $fixture 'sample with space.csv'
    $name = 'PaRuX-FPS-' + ('a' * 32)
    $args = @(New-PaRuXPresentMonArguments 777 45 $csv $name)
    $expected = @('--process_id', '777', '--output_file', $csv, '--v1_metrics', '--no_console_stats', '--no_track_input',
        '--session_name', $name, '--timed', '45', '--terminate_after_timed')
    if (($args -join '|') -cne ($expected -join '|')) { throw 'Unexpected PresentMon argument scope.' }
    foreach ($invalid in (29, 181)) { Assert-Throws { New-PaRuXPresentMonArguments 777 $invalid $csv $name } }
    foreach ($edge in (30, 180)) { $null = New-PaRuXPresentMonArguments 777 $edge $csv $name }
    Assert-Throws { New-PaRuXPresentMonArguments 0 45 $csv $name }
    Assert-Throws { New-PaRuXPresentMonArguments 777 45 $csv '--stop_existing_session' }
    Assert-Throws { New-PaRuXPresentMonArguments 777 45 'relative.csv' $name }

    foreach ($kind in ([Enum]::GetValues([IO.DriveType]))) {
        $local = $kind -in @([IO.DriveType]::Fixed, [IO.DriveType]::Removable, [IO.DriveType]::Ram)
        if ((Test-PaRuXReadyLocalDrive $kind $true) -ne $local -or (Test-PaRuXReadyLocalDrive $kind $false)) {
            throw 'Drive admission must require an explicitly local and ready type.'
        }
    }

    $line = 'Application,ProcessID,SwapChainAddress,MsBetweenPresents'
    $payload = "$line`r`nfixture.exe,777,0x42,16`r`n"
    [IO.File]::WriteAllText($csv, $payload, [Text.UTF8Encoding]::new($false))
    $result = Get-PaRuXCaptureFileEvidence $csv
    if ($result.path -cne 'capture.csv' -or $result.sizeBytes -ne (Get-Item -LiteralPath $csv).Length -or
        $result.sha256 -cne (Get-FileHash -LiteralPath $csv -Algorithm SHA256).Hash.ToLowerInvariant()) {
        throw 'Incorrect size, relative name or digest in test CSV evidence.'
    }
    Assert-Throws { Get-PaRuXCaptureFileEvidence $csv 20 }
    [IO.File]::WriteAllText($csv, $payload, [Text.UTF8Encoding]::new($true))
    $null = Get-PaRuXCaptureFileEvidence $csv
    [IO.File]::WriteAllText($csv, $payload, [Text.UnicodeEncoding]::new($false, $true))
    Assert-Throws { Get-PaRuXCaptureFileEvidence $csv }

    foreach ($bad in @("$line`r`n", "Application,ProcessID,SwapChainAddress,DifferentColumn`nfixture,777,0x42,16",
        "Application,ProcessID,processid,SwapChainAddress,MsBetweenPresents`nfixture,777,0x42,16", ('a' * 8194))) {
        [IO.File]::WriteAllText($csv, $bad)
        Assert-Throws { Get-PaRuXCaptureFileEvidence $csv }
    }

    $pwsh = (Get-Process -Id $PID).Path
    # Submit a nonexistent executable and absent output path on Linux with consent to
    # prove the platform guard runs before any use of them. On Windows run without opt-in.
    $unused = Join-Path $fixture 'untouched'
    if ($IsWindows) {
        $blocked = & $pwsh -NoLogo -NoProfile -File $subject -PresentMonExe 'not-an-executable' -OutputDirectory $unused
    } else {
        $blocked = & $pwsh -NoLogo -NoProfile -File $subject -AllowCapture -PresentMonExe 'not-an-executable' -OutputDirectory $unused
    }
    if ($LASTEXITCODE -ne 2 -or (Test-Path -LiteralPath $unused)) { throw 'Expected an inert platform/consent refusal.' }
    $report = $blocked | ConvertFrom-Json
    if ($report.status -ne 'BLOCKED' -or $report.performanceAcceptance -ne 'NOT RUN') { throw 'Incorrect refusal report.' }
    if ($IsWindows -and $report.reason -notlike '*AllowCapture*') { throw 'Consent guard did not run.' }
    if (-not $IsWindows -and $report.reason -notlike '*Requires Windows*') { throw 'Windows guard did not run.' }
    Write-Host 'PASS: PowerShell syntax, scoped argv, range, local-drive classification, inert CSV receipt and platform/consent refusal.'
} finally {
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
