using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaStartupContinuationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Either_owner_can_interrupt_the_admitted_continuation(bool cancelRecovery)
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var job = new CancellationTokenSource();
        using var recovery = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<MediaAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run = MediaStartupContinuation.RunAsync(gate, job.Token, recovery.Token, () => false,
            async token =>
            {
                entered.TrySetResult();
                return await release.Task.WaitAsync(token);
            }, _ => Assert.Fail("Stopped work must not publish a result."));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, gate.CurrentCount);
            await (cancelRecovery ? recovery : job).CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, gate.CurrentCount);
        }
        finally
        {
            release.TrySetResult(new MediaAsset());
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_result_that_returns_after_a_stop_is_never_published(bool useCancellation)
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var recovery = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<MediaAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stop = false;
        Task run = MediaStartupContinuation.RunAsync(gate, CancellationToken.None, recovery.Token, () => stop,
            _ =>
            {
                entered.TrySetResult();
                return release.Task; // Simulates a dependency returning after the stop.
            }, _ => Assert.Fail("Late completion must not publish a result."));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (useCancellation) await recovery.CancelAsync();
        else stop = true;
        release.SetResult(new MediaAsset());
        if (useCancellation)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        else
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task Cancelled_gate_wait_does_not_dispatch_or_release_another_owners_gate()
    {
        using var gate = new SemaphoreSlim(0, 1);
        using var recovery = new CancellationTokenSource();
        Task run = MediaStartupContinuation.RunAsync(gate, CancellationToken.None, recovery.Token, () => false,
            _ => throw new InvalidOperationException("The job did not acquire the gate."),
            _ => Assert.Fail("The job did not acquire the gate."));
        await recovery.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, gate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_a_current_result_can_publish_under_the_gate(bool alreadyStopped)
    {
        using var gate = new SemaphoreSlim(1, 1);
        int dispatched = 0;
        var completed = new List<MediaAsset>();
        var expected = new MediaAsset();
        await MediaStartupContinuation.RunAsync(gate, CancellationToken.None, CancellationToken.None, () => alreadyStopped,
            _ =>
            {
                Assert.Equal(0, gate.CurrentCount);
                dispatched++;
                return Task.FromResult(expected);
            },
            asset =>
            {
                Assert.Equal(0, gate.CurrentCount);
                completed.Add(asset);
            });
        Assert.Equal(alreadyStopped ? 0 : 1, dispatched);
        if (alreadyStopped) Assert.Empty(completed);
        else Assert.Same(expected, Assert.Single(completed));
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public void The_finished_video_recovery_pass_supplies_both_cancellation_owners()
    {
        const string relative = "src/PaRuX.Server/MediaJobService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int finished = source.IndexOf("case ComfyPromptRecovery.State.Finished when collectable:", StringComparison.Ordinal);
        int legacy = source.IndexOf("case ComfyPromptRecovery.State.Finished when entry.Status.Type", finished, StringComparison.Ordinal);
        string branch = source[finished..legacy];
        Assert.Contains("MediaStartupContinuation.RunAsync(_executionGate,", branch);
        Assert.Contains("entry.Cancellation.Token, recoveryToken, () => entry.Work?.StopRequested == true,", branch);
        Assert.Contains("probe.OutputPath, -1, token, probe.ClientId)", branch);
        Assert.Contains("when (entry.Cancellation.IsCancellationRequested)", branch);
    }
}
