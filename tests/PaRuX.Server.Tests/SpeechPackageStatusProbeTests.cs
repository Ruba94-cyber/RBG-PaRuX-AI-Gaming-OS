using System.Diagnostics;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

public sealed class SpeechPackageStatusProbeTests
{
    private sealed class ManualTime : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public async Task Concurrent_status_reads_share_one_valid_observation_without_sharing_mutable_output()
    {
        var clock = new ManualTime();
        var status = new SpeechPackageStatusProbe(clock);
        var admission = new SpeechProcessAdmission(() => false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task<(int ExitCode, string Stdout)> Probe(long _, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return (0, "True\r\nFalse\r\n");
        }

        Task<SpeechEngineStatus>[] requests = Enumerable.Range(0, 10)
            .Select(_ => status.ReadAsync(admission, () => true, Probe, default)).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        SpeechEngineStatus[] result = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, calls);
        Assert.All(result, item => { Assert.True(item.SttInstalled); Assert.False(item.TtsInstalled); });
        result[0].SttInstalled = false;
        Assert.True((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        clock.Ticks = TimeSpan.FromSeconds(3).Ticks;
        Assert.True((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_gaming_transition_refuses_an_in_flight_status_and_never_reuses_its_result()
    {
        var status = new SpeechPackageStatusProbe();
        bool gaming = false;
        var admission = new SpeechProcessAdmission(() => gaming);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task<(int, string)> Probe(long _, CancellationToken ct)
        {
            calls++;
            await release.Task.WaitAsync(ct);
            return (0, "True\nTrue");
        }

        Task<SpeechEngineStatus> inFlight = status.ReadAsync(admission, () => true, Probe, default);
        gaming = true;
        Assert.True(admission.BlockForGaming());
        Assert.False((await status.ReadAsync(admission, () => true, Probe, default)).TtsInstalled);
        gaming = false;
        Assert.True(admission.ReopenAfterGaming());
        release.TrySetResult();

        Assert.False((await inFlight.WaitAsync(TimeSpan.FromSeconds(5))).TtsInstalled);
        Assert.True((await status.ReadAsync(admission, () => true, Probe, default)).TtsInstalled);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task An_install_transition_invalidates_both_cached_and_in_flight_package_observations()
    {
        var status = new SpeechPackageStatusProbe();
        var admission = new SpeechProcessAdmission(() => false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task<(int, string)> Probe(long _, CancellationToken ct)
        {
            if (++calls == 1) await release.Task.WaitAsync(ct);
            return (0, "True\nTrue");
        }

        Task<SpeechEngineStatus> inFlight = status.ReadAsync(admission, () => true, Probe, default);
        status.BeginInstall();
        Assert.False((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        status.EndInstall();
        release.TrySetResult();

        Assert.False((await inFlight.WaitAsync(TimeSpan.FromSeconds(5))).SttInstalled);
        Assert.True((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        Assert.Equal(2, calls);
        status.BeginInstall();
        status.EndInstall();
        Assert.True((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(0, "True\nFalse\nTrue")]
    [InlineData(0, "True\n\nFalse")]
    [InlineData(1, "True\nTrue")]
    public async Task Failed_or_ambiguous_probe_output_is_not_interpreted_or_cached(int exitCode, string stdout)
    {
        var status = new SpeechPackageStatusProbe();
        var admission = new SpeechProcessAdmission(() => false);
        int calls = 0;
        Task<(int, string)> Probe(long _, CancellationToken ct) =>
            Task.FromResult(++calls == 1 ? (exitCode, stdout) : (0, "True\nTrue"));
        Assert.False((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        Assert.True((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Cancelling_a_waiter_does_not_cancel_another_callers_probe()
    {
        var status = new SpeechPackageStatusProbe();
        var admission = new SpeechProcessAdmission(() => false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task<(int, string)> Probe(long _, CancellationToken ct)
        {
            calls++;
            await release.Task.WaitAsync(ct);
            return (0, "True\nFalse");
        }

        Task<SpeechEngineStatus> first = status.ReadAsync(admission, () => true, Probe, default);
        using var waiting = new CancellationTokenSource();
        Task<SpeechEngineStatus> second = status.ReadAsync(admission, () => true, Probe, waiting.Token);
        waiting.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        release.TrySetResult();

        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(5))).SttInstalled);
        Assert.Equal(1, calls);
    }
}

/// <summary>Optional local package-probe cost fixture, not speech inference or a Windows acceptance test.</summary>
public sealed class SpeechPackageProcessCountTests(ITestOutputHelper output)
{
    internal const string PythonVariable = "PARUX_SPEECH_PACKAGE_PROBE_PYTHON";

    [BenchmarkOptInFact(PythonVariable, false)]
    public async Task Ten_equivalent_package_reads_start_one_real_probe_with_the_short_cache()
    {
        string python = Environment.GetEnvironmentVariable(PythonVariable)!;
        Assert.True(Path.IsPathFullyQualified(python) && File.Exists(python));
        Assert.False(python.StartsWith("\\\\", StringComparison.Ordinal) || python.StartsWith("//", StringComparison.Ordinal));
        Assert.False(File.GetAttributes(python).HasFlag(FileAttributes.ReparsePoint));
        if (OperatingSystem.IsWindows())
            Assert.Equal(DriveType.Fixed, new DriveInfo(Path.GetPathRoot(python)!).DriveType);

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int launches = 0;
        async Task<(int ExitCode, string Stdout)> Probe(long _, CancellationToken ct)
        {
            var start = new ProcessStartInfo(python)
            {
                UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.Environment.Clear();
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
                start.Environment["SystemRoot"] = systemRoot;
            foreach (string arg in new[] { "-I", "-X", "utf8", "-c",
                "import importlib.util as u;print(u.find_spec('json') is not None);print(u.find_spec('parux_offline_probe_nonexistent_fixture') is not None)" })
                start.ArgumentList.Add(arg);
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("Local probe did not start.");
            launches++;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(ct);
                Assert.Equal(string.Empty, await stderr);
                return (process.ExitCode, await stdout);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }

        for (int repeat = 1; repeat <= 3; repeat++)
        {
            int before = launches;
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 10; i++)
            {
                (int exit, string text) = await Probe(0, limit.Token);
                Assert.Equal(0, exit);
                Assert.Equal("True\nFalse", text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
            }
            int uncached = launches - before;
            double uncachedMs = watch.Elapsed.TotalMilliseconds;

            before = launches;
            watch.Restart();
            var reader = new SpeechPackageStatusProbe();
            var admission = new SpeechProcessAdmission(() => false);
            for (int i = 0; i < 10; i++)
            {
                var state = await reader.ReadAsync(admission, () => true, Probe, limit.Token);
                Assert.True(state.SttInstalled);
                Assert.False(state.TtsInstalled);
            }
            Assert.Equal(10, uncached);
            Assert.Equal(1, launches - before);
            output.WriteLine($"repeat={repeat} launches={uncached}/{launches - before} " +
                $"wall-ms={uncachedMs:F3}/{watch.Elapsed.TotalMilliseconds:F3}");
        }
    }
}
