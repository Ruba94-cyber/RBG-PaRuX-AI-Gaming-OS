using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GpuTelemetryBoundedSamplingTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);
    private static readonly string[] Fields = ["index", "memory.free"];

    [Theory]
    [InlineData(0, " 0,6144\n", null, " 0,6144\n")]
    [InlineData(0, "  ", null, null)]
    [InlineData(9, "0,6144", null, null)]
    [InlineData(null, "", "fixture not available", null)]
    public async Task Field_query_preserves_safe_command_and_publishes_only_successful_nonempty_stdout(
        int? code, string stdout, string? reason, string? expected)
    {
        var runner = new ScriptedNvidiaSmi((candidate, _, _) =>
        {
            Assert.Equal("inert candidate", candidate);
            return Task.FromResult(new NvidiaSmiProbe.NvidiaSmiRun(code, stdout, "fixture", reason, false));
        });
        string? result = await GpuPerformanceTelemetryService.QueryFieldsAsync(
            "inert candidate", Fields, runner.Run, default, new ManualTimeProvider());
        Assert.Equal(expected, result);
        Assert.Equal("--query-gpu=index,memory.free --format=csv,noheader,nounits", Assert.Single(runner.Arguments));
    }

    [Fact]
    public async Task Field_query_can_discard_a_timed_out_runner_without_waiting_for_its_result()
    {
        var clock = new ManualTimeProvider();
        var outcome = new TaskCompletionSource<NvidiaSmiProbe.NvidiaSmiRun>();
        var runner = new ScriptedNvidiaSmi((_, _, _) => outcome.Task);
        var result = GpuPerformanceTelemetryService.QueryFieldsAsync("inert candidate", Fields, runner.Run, default, clock);
        try
        {
            clock.AdvanceBy(NvidiaSmiProbe.Timeout - TimeSpan.FromMilliseconds(1));
            Assert.False(result.IsCompleted);
            clock.AdvanceBy(TimeSpan.FromMilliseconds(1));
            Assert.Null(await result.WaitAsync(Watchdog));
            Assert.False(outcome.Task.IsCompleted);
        }
        finally { outcome.TrySetResult(ScriptedNvidiaSmi.Exit(0, "late reply")); }
        Assert.Equal(1, runner.Calls);
        Assert.Null(await result);
    }

    [Fact]
    public async Task A_bounded_driver_read_refusal_is_not_rewritten_as_caller_cancellation()
    {
        using var boundedRead = new CancellationTokenSource();
        using var text = new StringReader(new string('0', NvidiaSmiProbe.MaxOutputCharacters + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => NvidiaSmiProbe.ReadBoundedOutputAsync(text, boundedRead));
        Assert.True(boundedRead.IsCancellationRequested);

        var runner = new ScriptedNvidiaSmi((_, _, _) =>
            Task.FromCanceled<NvidiaSmiProbe.NvidiaSmiRun>(boundedRead.Token));
        Assert.Null(await GpuPerformanceTelemetryService.QueryFieldsAsync(
            "inert candidate", Fields, runner.Run, default, new ManualTimeProvider()));
    }

    [Fact]
    public async Task Caller_cancellation_still_propagates_during_a_field_query()
    {
        using var caller = new CancellationTokenSource();
        var runner = new ScriptedNvidiaSmi(ScriptedNvidiaSmi.HangUntilCancelled);
        var result = GpuPerformanceTelemetryService.QueryFieldsAsync(
            "inert candidate", Fields, runner.Run, caller.Token, new ManualTimeProvider());
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.WaitAsync(Watchdog));
        Assert.Equal(1, runner.Calls);
    }
}
