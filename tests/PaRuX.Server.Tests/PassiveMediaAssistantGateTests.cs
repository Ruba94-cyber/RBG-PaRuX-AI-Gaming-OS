using System.Reflection;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PassiveMediaAssistantGateTests
{
    [Fact]
    public async Task Occupied_process_gate_does_not_queue_passive_release()
    {
        var manager = new LocalAiProcessManager();
        SemaphoreSlim gate = ProcessGate(manager);
        Assert.True(gate.Wait(0));
        using var cancellation = new CancellationTokenSource();
        try
        {
            Task<bool?> attempt = manager.TryReleaseIdleMediaAssistantAsync(cancellation.Token);

            // This is a zero-wait check, not a stopwatch threshold. Cancel a
            // regressed queued waiter before releasing the fixture's permit.
            if (!attempt.IsCompleted)
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
                Assert.Fail("The passive idle release joined the process transition queue.");
            }

            Assert.False(await attempt);
            Assert.Equal(0, gate.CurrentCount);
        }
        finally { gate.Release(); }
    }

    [Fact]
    public async Task Pre_cancelled_attempt_propagates_cancellation_without_balancing_unowned_gate()
    {
        var manager = new LocalAiProcessManager();
        SemaphoreSlim gate = ProcessGate(manager);
        Assert.True(gate.Wait(0));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => manager.TryReleaseIdleMediaAssistantAsync(cancellation.Token));
            Assert.Equal(0, gate.CurrentCount);
        }
        finally { gate.Release(); }
    }

    [Theory]
    [InlineData(true, true, true, 1, 1)]
    [InlineData(false, true, false, 0, 0)]
    [InlineData(true, false, false, 1, 0)]
    public async Task Idle_observation_cannot_retire_a_replaced_or_unverified_assistant(
        bool initiallyOwned, bool stillSame, bool result, int probes, int stops)
    {
        bool owned = initiallyOwned;
        int reads = 0, attempts = 0;
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> retirement = LocalAiProcessManager.ReleaseObservedIdleAssistantAsync(
            () => owned, _ => { reads++; return probe.Task; }, () => { attempts++; return true; }, default, default);
        owned = stillSame;
        probe.SetResult();
        Assert.Equal(result, await retirement);
        Assert.Equal(probes, reads);
        Assert.Equal(stops, attempts);
    }

    [Fact]
    public async Task Idle_answer_after_probe_budget_expires_does_not_authorize_stop()
    {
        using var budget = new CancellationTokenSource();
        int stops = 0;
        bool actual = await LocalAiProcessManager.ReleaseObservedIdleAssistantAsync(() => true,
            _ => { budget.Cancel(); return Task.CompletedTask; }, () => { stops++; return true; }, default, budget.Token);
        Assert.False(actual);
        Assert.Equal(0, stops);
    }

    [Fact]
    public async Task Idle_answer_does_not_swallow_caller_cancellation()
    {
        using var caller = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalAiProcessManager.ReleaseObservedIdleAssistantAsync(
            () => true, _ => { caller.Cancel(); return Task.CompletedTask; },
            () => throw new InvalidOperationException("Cancelled callers cannot initiate stop."), caller.Token, default));
    }

    private static SemaphoreSlim ProcessGate(LocalAiProcessManager manager) =>
        Assert.IsType<SemaphoreSlim>(typeof(LocalAiProcessManager)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(manager));
}
