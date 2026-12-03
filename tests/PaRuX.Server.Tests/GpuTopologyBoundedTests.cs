using System.Diagnostics;
using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// The topology query is bounded like the VRAM probe. A driver that never answers must not hold the diagnostic
/// endpoint. Managed consumer tests use inert results and a manual deadline; separate Windows
/// assertions exercise the real process runner with an owned stand-in, not actual nvidia-smi.
/// </summary>
public sealed class GpuTopologyBoundedTests
{
    private static readonly string[] Candidates = ["inert first candidate", "inert second candidate"];
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Managed_topology_trims_boundary_whitespace_and_stops_after_the_first_answer()
    {
        var ran = new List<string>();
        var text = await GpuPerformanceTelemetryService.GetTopologyTextAsync(Candidates,
            (candidate, args, _) =>
            {
                ran.Add(candidate);
                Assert.Equal("topo -m", args);
                return Task.FromResult(ScriptedNvidiaSmi.Exit(0, " \nGPU0  X\nGPU1  PIX \r\n"));
            }, Deadline, default, new ManualTimeProvider());

        Assert.Equal("GPU0  X\nGPU1  PIX", text);
        Assert.Equal(Candidates[0], Assert.Single(ran));
    }

    [Fact]
    public async Task Managed_topology_retries_the_expected_candidate_after_an_access_start_failure()
    {
        var ran = new List<string>();
        var text = await GpuPerformanceTelemetryService.GetTopologyTextAsync(Candidates,
            (candidate, args, _) =>
            {
                Assert.Equal("topo -m", args);
                ran.Add(candidate);
                return Task.FromResult(candidate == Candidates[0]
                    ? ScriptedNvidiaSmi.StartFailed("fixture access refused")
                    : ScriptedNvidiaSmi.Exit(0, "\nGPU0\n"));
            }, Deadline, default, new ManualTimeProvider());

        Assert.Equal("GPU0", text);
        Assert.Equal(Candidates, ran);
    }

    [Fact]
    public async Task Managed_topology_timeout_does_not_wait_for_an_uncooperative_runner_or_try_again()
    {
        var clock = new ManualTimeProvider();
        var abandoned = new TaskCompletionSource<NvidiaSmiProbe.NvidiaSmiRun>();
        var runner = new ScriptedNvidiaSmi((_, _, _) => abandoned.Task);
        Task<string?> result = GpuPerformanceTelemetryService.GetTopologyTextAsync(
            Candidates, runner.Run, Deadline, default, clock);
        try
        {
            clock.AdvanceBy(Deadline - TimeSpan.FromMilliseconds(1));
            Assert.False(result.IsCompleted);
            clock.AdvanceBy(TimeSpan.FromMilliseconds(1));
            Assert.Null(await result.WaitAsync(Watchdog));
            Assert.Equal(1, runner.Calls);
            Assert.False(abandoned.Task.IsCompleted);
        }
        finally { abandoned.TrySetResult(ScriptedNvidiaSmi.Exit(0, "late fixture reply")); }
        Assert.Null(await result);
    }

    [Fact]
    public async Task Managed_topology_caller_cancellation_remains_cancellation_without_trying_another_candidate()
    {
        using var caller = new CancellationTokenSource();
        var runner = new ScriptedNvidiaSmi(ScriptedNvidiaSmi.HangUntilCancelled);
        Task<string?> result = GpuPerformanceTelemetryService.GetTopologyTextAsync(
            Candidates, runner.Run, Deadline, caller.Token, new ManualTimeProvider());
        Assert.Equal(1, runner.Calls);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.WaitAsync(Watchdog));
        Assert.Equal(1, runner.Calls);
    }

    private static string PowerShellExecutable() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    [WindowsFact("The owned subprocess fixture requires Windows PowerShell; no driver or hardware test runs here.")]
    public async Task A_topology_query_that_never_answers_returns_null_and_stops_its_child_at_the_deadline()
    {
        string childPidFile = Path.Combine(Path.GetTempPath(), "parux-topology-" + Guid.NewGuid().ToString("N") + ".pid");
        // The stand-in records its own PID before it sleeps, so the test can check that the child is gone, not merely abandoned.
        string script = "Set-Content -LiteralPath '" + childPidFile + "' -Value $PID; Start-Sleep -Seconds 120";
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        NvidiaSmiProbe.Runner sleepingDriver = (candidate, _, token) =>
            NvidiaSmiProbe.RunProcessAsync(candidate, "-NoProfile -NonInteractive -EncodedCommand " + encoded, token);
        var clock = Stopwatch.StartNew();
        int? child = null;
        try
        {
            string? topology = await GpuPerformanceTelemetryService.GetTopologyTextAsync(
                new[] { PowerShellExecutable() }, sleepingDriver, TimeSpan.FromSeconds(8), CancellationToken.None);

            Assert.Null(topology);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "The query waited for the driver instead of its deadline.");
            Assert.True(File.Exists(childPidFile), "The stand-in never started, so its exit cannot be checked.");
            child = int.Parse(File.ReadAllText(childPidFile).Trim());
            Assert.True(await HasExitedAsync(child.Value, TimeSpan.FromSeconds(10)),
                "The topology query's child process was left running after its deadline.");
        }
        finally
        {
            KillIfRunning(child);
            try { File.Delete(childPidFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>True once the process has exited, or no longer runs under that PID.</summary>
    private static async Task<bool> HasExitedAsync(int processId, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                if (process.HasExited) return true;
            }
            catch (ArgumentException) { return true; }
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(100);
        }
    }

    private static void KillIfRunning(int? processId)
    {
        if (processId is null) return;
        try { Process.GetProcessById(processId.Value).Kill(entireProcessTree: true); } catch { }
    }

    [WindowsFact("The owned subprocess fixture requires Windows PowerShell; no driver or hardware test runs here.")]
    public async Task A_topology_query_returns_the_output_of_a_driver_that_answers()
    {
        NvidiaSmiProbe.Runner answeringDriver = (candidate, _, token) =>
            NvidiaSmiProbe.RunProcessAsync(candidate, "-NoProfile -NonInteractive -Command Write-Output GPU0", token);

        string? topology = await GpuPerformanceTelemetryService.GetTopologyTextAsync(
            new[] { PowerShellExecutable() }, answeringDriver, TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal("GPU0", topology);
    }
}
