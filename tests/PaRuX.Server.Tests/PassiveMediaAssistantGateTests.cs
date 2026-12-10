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

    private static SemaphoreSlim ProcessGate(LocalAiProcessManager manager) =>
        Assert.IsType<SemaphoreSlim>(typeof(LocalAiProcessManager)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(manager));
}
