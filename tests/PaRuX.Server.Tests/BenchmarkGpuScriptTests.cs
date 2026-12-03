using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Runs the pure helpers of scripts/benchmark-gpu.ps1 under PowerShell 7. The helpers are loaded from the script's
/// own syntax tree, so the test exercises the shipped code, not a copy. The timeout probes start only an
/// owned sleeping shell and thread jobs. Neither these tests nor the Windows child check call a GPU driver.
/// </summary>
public sealed class BenchmarkGpuScriptTests
{
    private const string Harness = @"
param([Parameter(Mandatory)][string]$ScriptPath, [switch]$WindowsChild)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 is required for this helper harness.' }
$errors = $null
$tokens = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$errors)
if ($errors.Count -gt 0) { throw ('parse error: ' + $errors[0].Message) }
$wanted = @('Invoke-NvidiaSmiBounded', 'Resolve-GpuGate', 'Get-RunTeardownPlan', 'Get-GameModePhasePlan', 'Receive-ConcurrencyOutcomes')
$definitions = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and ($wanted -contains $node.Name) }, $true)
foreach ($definition in $definitions) { . ([ScriptBlock]::Create($definition.Extent.Text)) }

$sleeper = if ($WindowsChild) {
    if (-not $IsWindows) { throw 'The Windows PowerShell child is only available on Windows.' }
    Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell/v1.0/powershell.exe'
} else {
    Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
}
if (-not (Test-Path -LiteralPath $sleeper -PathType Leaf)) { throw 'The required fixture shell was not found.' }
$report = [ordered]@{}

$clock = [System.Diagnostics.Stopwatch]::StartNew()
$report.hungDriver = Invoke-NvidiaSmiBounded -Path $sleeper -Arguments @('-NoProfile', '-NonInteractive', '-Command', 'Set-Content -LiteralPath $env:PARUX_GPU_HUNG_PID_FILE -Value $PID; Start-Sleep -Seconds 60') -TimeoutMilliseconds 5000
$report.hungDriverMs = [int]$clock.ElapsedMilliseconds
$report.hungDriverPid = if (Test-Path -LiteralPath $env:PARUX_GPU_HUNG_PID_FILE) { [int](Get-Content -LiteralPath $env:PARUX_GPU_HUNG_PID_FILE -Raw) } else { $null }
# The child sleeps for a minute, so a child that was not killed at the deadline is still running here, inside the run.
Start-Sleep -Milliseconds 500
$report.hungDriverAliveAfterDeadline = if ($null -ne $report.hungDriverPid) { $null -ne (Get-Process -Id $report.hungDriverPid -ErrorAction SilentlyContinue) } else { $null }
$report.answeringDriver = Invoke-NvidiaSmiBounded -Path $sleeper -Arguments @('-NoProfile', '-NonInteractive', '-Command', 'Write-Output 42') -TimeoutMilliseconds 30000

if ($WindowsChild) {
    $report | ConvertTo-Json -Depth 8 -Compress
    return
}

$report.gatePresentHeavy = Resolve-GpuGate -NvidiaSmiPresent $true -HeavyProfile $true
$report.gatePresentBelowHeavy = Resolve-GpuGate -NvidiaSmiPresent $true -HeavyProfile $false
$report.gateAbsentBelowHeavy = Resolve-GpuGate -NvidiaSmiPresent $false -HeavyProfile $false
$report.gateAbsentReportsHeavy = Resolve-GpuGate -NvidiaSmiPresent $false -HeavyProfile $true

$report.teardownGameStarted = @(Get-RunTeardownPlan -SentGameStart $true -GamingWasActive $false -StartingProfile 'Qwen3.8-27B Standard GPU')
$report.teardownGamingAlreadyOn = @(Get-RunTeardownPlan -SentGameStart $false -GamingWasActive $true -StartingProfile 'Qwen3.8-27B Uncensored GPU')
$report.teardownNothingChanged = @(Get-RunTeardownPlan -SentGameStart $false -GamingWasActive $false -StartingProfile '')

$report.gameModeAlreadyOn = @(Get-GameModePhasePlan -GameAlreadyOn $true)
$report.gameModeOff = @(Get-GameModePhasePlan -GameAlreadyOn $false)

$hung = Start-ThreadJob -ScriptBlock { Start-Sleep -Seconds 120; @{ ok = $true; ms = 120000 } }
$finished = Start-ThreadJob -ScriptBlock { @{ ok = $true; ms = 5 } }
$report.batch = @(Receive-ConcurrencyOutcomes -Jobs @($finished, $hung) -DeadlineSeconds 3)
Remove-Job -Job $hung, $finished -Force -ErrorAction SilentlyContinue

$report | ConvertTo-Json -Depth 8 -Compress
";

    private static string? FindPwsh()
    {
        string binary = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        foreach (string root in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (Path.IsPathFullyQualified(root) && File.Exists(Path.Combine(root, binary)))
                return Path.Combine(root, binary);
        }
        if (!OperatingSystem.IsWindows()) return null;
        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "PowerShell", "7", binary);
        return File.Exists(installed) ? installed : null;
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "scripts", "benchmark-gpu.ps1"))) return dir;
        }
        throw new DirectoryNotFoundException("The repository root with scripts/benchmark-gpu.ps1 was not found.");
    }

    [Fact]
    public async Task Portable_benchmark_helpers_bound_an_owned_sleeper_and_plan_synthetic_gpu_and_gaming_decisions()
    {
        using JsonDocument document = await RunHarnessAsync(windowsChild: false);
        JsonElement report = document.RootElement;
        await AssertBoundedChildAsync(report);

        // The gate follows synthetic driver presence alone, separate from the heavy-profile flag.
        Assert.True(report.GetProperty("gatePresentHeavy").GetProperty("PhysicalGpuPresent").GetBoolean());
        Assert.Equal("", report.GetProperty("gatePresentHeavy").GetProperty("Gate").GetString());
        Assert.True(report.GetProperty("gatePresentBelowHeavy").GetProperty("PhysicalGpuPresent").GetBoolean());
        Assert.False(report.GetProperty("gatePresentBelowHeavy").GetProperty("HeavyGpuProfile").GetBoolean());
        Assert.Equal("", report.GetProperty("gatePresentBelowHeavy").GetProperty("Gate").GetString());
        Assert.False(report.GetProperty("gateAbsentBelowHeavy").GetProperty("PhysicalGpuPresent").GetBoolean());
        Assert.Equal("PHYSICAL_GPU_TEST_REQUIRED", report.GetProperty("gateAbsentBelowHeavy").GetProperty("Gate").GetString());
        Assert.Equal("PHYSICAL_GPU_TEST_REQUIRED", report.GetProperty("gateAbsentReportsHeavy").GetProperty("Gate").GetString());

        // Only a marker created by this run can be removed, and a profile is restored only when no game was on.
        Assert.Equal(new[] { "GameStop", "Standard" }, Strings(report.GetProperty("teardownGameStarted")));
        Assert.Empty(Strings(report.GetProperty("teardownGamingAlreadyOn")));
        Assert.Empty(Strings(report.GetProperty("teardownNothingChanged")));
        Assert.Empty(Strings(report.GetProperty("gameModeAlreadyOn")));
        Assert.Equal(new[] { "GameStart", "GameStop" }, Strings(report.GetProperty("gameModeOff")));

        // A job still running at the shared deadline is a recorded failure, never a missing row.
        JsonElement batch = report.GetProperty("batch");
        Assert.Equal(2, batch.GetArrayLength());
        int succeeded = batch.EnumerateArray().Count(outcome => outcome.GetProperty("ok").GetBoolean());
        Assert.Equal(1, succeeded);
        Assert.Contains(batch.EnumerateArray(), outcome =>
            !outcome.GetProperty("ok").GetBoolean()
            && outcome.GetProperty("error").GetString()!.Contains("deadline", StringComparison.Ordinal));
    }

    [WindowsFact("Requires the Windows PowerShell child process; physical GPU acceptance is separate.")]
    public async Task The_benchmark_helper_stops_its_owned_windows_powershell_child_at_the_deadline()
    {
        using JsonDocument document = await RunHarnessAsync(windowsChild: true);
        await AssertBoundedChildAsync(document.RootElement);
    }

    private static async Task<JsonDocument> RunHarnessAsync(bool windowsChild)
    {
        string? pwsh = FindPwsh();
        Assert.True(pwsh != null, "PowerShell 7 (pwsh) is required to run the benchmark helper checks.");

        string harnessPath = Path.Combine(Path.GetTempPath(), "parux-gpu-harness-" + Guid.NewGuid().ToString("N") + ".ps1");
        // The hung driver writes its own PID here before it sleeps, so the test can check that its child was killed.
        string hungPidFile = Path.Combine(Path.GetTempPath(), "parux-gpu-hung-" + Guid.NewGuid().ToString("N") + ".pid");
        File.WriteAllText(harnessPath, Harness);
        try
        {
            var start = new ProcessStartInfo(pwsh!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.Environment["PARUX_GPU_HUNG_PID_FILE"] = hungPidFile;
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(harnessPath);
            start.ArgumentList.Add(Path.Combine(RepoRoot(), "scripts", "benchmark-gpu.ps1"));
            if (windowsChild) start.ArgumentList.Add("-WindowsChild");

            using Process process = Process.Start(start)!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(170_000))
            {
                // Terminate only this still-held fixture runner and its children, not a PID read from a file.
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* The fixture runner exited at the timeout. */ }
                Assert.Fail("The helper checks did not finish in time.");
            }
            string output = await stdout;
            string errors = await stderr;
            Assert.True(process.ExitCode == 0, "The helper checks failed: " + errors);

            string json = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
            return JsonDocument.Parse(json);
        }
        finally
        {
            try { File.Delete(harnessPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(hungPidFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task AssertBoundedChildAsync(JsonElement report)
    {
        Assert.Equal(JsonValueKind.Null, report.GetProperty("hungDriver").ValueKind);
        Assert.True(report.GetProperty("hungDriverMs").GetInt32() < 20_000, "The sleeper held the caller past its deadline.");
        JsonElement hungPid = report.GetProperty("hungDriverPid");
        Assert.True(hungPid.ValueKind == JsonValueKind.Number,
            "The owned test sleeper never reported its PID, so its exit cannot be verified.");
        // The harness checks the child before it exits itself, while an abandoned sleeper would still be running.
        Assert.Equal(JsonValueKind.False, report.GetProperty("hungDriverAliveAfterDeadline").ValueKind);
        Assert.True(await HasExitedAsync(hungPid.GetInt32(), TimeSpan.FromSeconds(10)),
            "The owned test sleeper was left running after its deadline.");
        Assert.Equal("42", report.GetProperty("answeringDriver").GetString()!.Trim());
    }

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(item => item.GetString()!).ToArray();

    /// <summary>True once the process has exited, or no longer runs under that PID.</summary>
    private static async Task<bool> HasExitedAsync(int processId, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                using Process child = Process.GetProcessById(processId);
                if (child.HasExited) return true;
            }
            catch (ArgumentException) { return true; }
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(100);
        }
    }
}
