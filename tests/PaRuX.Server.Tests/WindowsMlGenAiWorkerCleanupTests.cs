using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WindowsMlGenAiWorkerCleanupTests
{
    [Fact]
    public async Task Diagnostic_drain_keeps_only_the_exact_bounded_tail()
    {
        string before = new string('a', 13010);
        string kept = new string('b', 1995) + "final";
        using var input = new StringReader(before + kept);
        Assert.Equal(kept, await WindowsMlGenAiLocalInferenceEngine.DrainWorkerDiagnosticsAsync(input));
        Assert.Equal(-1, input.Peek());
    }

    [Fact]
    public async Task Timed_out_drain_retains_one_cleanup_and_blocks_replacement_until_complete()
    {
        var fence = new WindowsMlGenAiLocalInferenceEngine.WorkerCleanupFence();
        var drain = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        Assert.True(fence.CanStart);

        fence.Hold(() =>
        {
            Interlocked.Increment(ref attempts);
            return drain.Task;
        });

        Assert.False(fence.CanStart);
        Assert.False(await fence.TryFinishAsync(TimeSpan.Zero));
        Assert.False(await fence.TryFinishAsync(TimeSpan.Zero));
        Assert.False(fence.CanStart);
        Assert.Throws<InvalidOperationException>(() => fence.Hold(() => Task.FromResult(true)));

        drain.SetResult(true);
        Assert.True(await fence.TryFinishAsync(TimeSpan.FromSeconds(5)));
        Assert.True(fence.CanStart);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Synchronous_close_cannot_hold_the_cleanup_caller_past_timeout()
    {
        var fence = new WindowsMlGenAiLocalInferenceEngine.WorkerCleanupFence();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fence.Hold(() =>
        {
            entered.SetResult();
            return Task.FromResult(release.Wait(TimeSpan.FromSeconds(5)));
        });

        try
        {
            Assert.False(await fence.TryFinishAsync(TimeSpan.Zero));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(fence.CanStart);
            Assert.False(await fence.TryFinishAsync(TimeSpan.Zero));
        }
        finally { release.Set(); }

        Assert.True(await fence.TryFinishAsync(TimeSpan.FromSeconds(5)));
        Assert.True(fence.CanStart);
    }

    [Fact]
    public async Task Failed_exit_proof_retains_same_worker_and_allows_retry_not_replacement()
    {
        var fence = new WindowsMlGenAiLocalInferenceEngine.WorkerCleanupFence();
        int attempts = 0;
        fence.Hold(() => Task.FromResult(Interlocked.Increment(ref attempts) == 2));

        Assert.False(await fence.TryFinishAsync(TimeSpan.FromSeconds(5)));
        Assert.False(fence.CanStart);
        Assert.True(await fence.TryFinishAsync(TimeSpan.FromSeconds(5)));
        Assert.True(fence.CanStart);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Faulted_cleanup_is_observed_but_never_taken_as_exit_proof()
    {
        var fence = new WindowsMlGenAiLocalInferenceEngine.WorkerCleanupFence();
        fence.Hold(() => Task.FromException<bool>(new IOException("Fixture failure")));

        Assert.False(await fence.TryFinishAsync(TimeSpan.FromSeconds(5)));
        Assert.False(fence.CanStart);
        Assert.False(await fence.TryFinishAsync(TimeSpan.FromSeconds(5)));
        Assert.False(fence.CanStart);
    }
}
