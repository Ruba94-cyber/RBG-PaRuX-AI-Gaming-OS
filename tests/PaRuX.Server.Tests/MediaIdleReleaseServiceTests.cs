using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaIdleReleaseServiceTests
{
    private sealed class Rig
    {
        public readonly MediaExecutionCoordinator Coordinator = new();
        public readonly List<TaskCompletionSource> Delays = new();
        public int FreeCalls;
        public bool Gaming;
        public Func<bool> FreeResult = () => true;
        public readonly MediaIdleReleaseService Service;

        public Rig()
        {
            Service = new MediaIdleReleaseService(new MediaIdleReleaseService.Hooks(
                () => Gaming,
                _ => { Interlocked.Increment(ref FreeCalls); return Task.FromResult(FreeResult()); },
                ct => Coordinator.AcquireAsync("media-idle:release", ct),
                (delay, ct) =>
                {
                    Assert.Equal(TimeSpan.FromMinutes(10), delay);
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (Delays) Delays.Add(tcs);
                    return tcs.Task.WaitAsync(ct);
                },
                () => DateTime.UtcNow,
                MediaIdleReleaseService.IdleExpiry));
            Coordinator.MediaLeaseChanged += Service.OnLeaseChanged;
        }

        public async Task<TaskCompletionSource> WaitForDelayAsync(int index)
        {
            for (int i = 0; i < 400; i++)
            {
                lock (Delays) if (Delays.Count > index) return Delays[index];
                await Task.Delay(5);
            }
            throw new TimeoutException("The idle timer was not armed.");
        }
    }

    [Fact]
    public async Task Idle_timer_fires_after_a_job_and_frees_exactly_once()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireAsync("media:video", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal("released", rig.Service.Snapshot().State);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
    }

    [Fact]
    public async Task A_new_job_before_expiry_resets_the_timer_without_freeing()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        TaskCompletionSource first = await rig.WaitForDelayAsync(0);

        MediaExecutionCoordinator.Lease second = await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None);
        Assert.Equal("busy", rig.Service.Snapshot().State);
        first.TrySetResult(); // the superseded timer must not free even if its delay had completed
        await rig.Service.WhenIdleForTests();
        Assert.Equal(0, rig.FreeCalls);

        second.Dispose();
        (await rig.WaitForDelayAsync(1)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
    }

    [Fact]
    public async Task Gaming_mode_skips_the_release()
    {
        var rig = new Rig { Gaming = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal("skipped", rig.Service.Snapshot().State);
    }

    [Fact]
    public async Task A_refused_free_is_reported_as_not_released_and_not_retried()
    {
        var rig = new Rig { FreeResult = () => false };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        await Task.Delay(50);

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal("not-released", rig.Service.Snapshot().State);
        Assert.Single(rig.Delays);
    }

    [Fact]
    public async Task A_free_that_throws_is_reported_as_failed_once()
    {
        var rig = new Rig { FreeResult = () => throw new InvalidOperationException("boom") };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal("failed", rig.Service.Snapshot().State);
        Assert.Contains("boom", rig.Service.Snapshot().Message);
    }

    [Fact]
    public async Task The_release_lease_and_text_leases_do_not_arm_or_cancel_the_timer()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireTextAsync("chat", CancellationToken.None)).Dispose();
        (await rig.Coordinator.AcquireAsync("media-idle:release", CancellationToken.None)).Dispose();
        Assert.Empty(rig.Delays);
        Assert.Equal("idle", rig.Service.Snapshot().State);
    }
}
