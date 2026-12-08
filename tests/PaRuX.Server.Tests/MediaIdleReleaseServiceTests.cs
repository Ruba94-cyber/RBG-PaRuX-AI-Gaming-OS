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
        public int AssistantCalls;
        public bool? AssistantResult;
        public bool Gaming;
        public Func<bool> FreeResult = () => true;
        public Func<bool?>? ReleaseAssistant;
        public readonly MediaIdleReleaseService Service;

        public Rig()
        {
            Service = new MediaIdleReleaseService(new MediaIdleReleaseService.Hooks(
                () => Gaming,
                _ => { Interlocked.Increment(ref FreeCalls); return Task.FromResult(FreeResult()); },
                _ => { Interlocked.Increment(ref AssistantCalls); return Task.FromResult(ReleaseAssistant is { } release ? release() : AssistantResult); },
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
        MediaIdleReleaseService.IdleReleaseStatus observation = rig.Service.Snapshot();
        Assert.Equal("released", observation.State);
        Assert.True(observation.CachedModelsReleased);
        Assert.Null(observation.AssistantUnloaded); // nothing was resident: not proof of an unload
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
        Assert.Null(rig.Service.Snapshot().CachedModelsReleased);
        Assert.Null(rig.Service.Snapshot().AssistantUnloaded);
        first.TrySetResult(); // the superseded timer must not free even if its delay had completed
        await rig.Service.WhenIdleForTests();
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);

        second.Dispose();
        (await rig.WaitForDelayAsync(1)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
    }

    [Fact]
    public async Task Delayed_same_owner_release_cannot_arm_the_timer_for_a_new_running_job()
    {
        var rig = new Rig();
        rig.Service.OnLeaseChanged("media:image", acquired: true, transition: 3);
        rig.Service.OnLeaseChanged("media:image", acquired: false, transition: 2);

        Assert.Equal("busy", rig.Service.Snapshot().State);
        Assert.True(rig.Service.WhenIdleForTests().IsCompleted);
        Assert.Equal(0, rig.FreeCalls);

        rig.Service.OnLeaseChanged("media:image", acquired: false, transition: 4);
        rig.Service.OnLeaseChanged("media:image", acquired: true, transition: 3);
        Assert.Equal("armed", rig.Service.Snapshot().State);
        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
    }

    [Theory]
    [InlineData(true, true, "released")]
    [InlineData(true, false, "partially-released")]
    [InlineData(false, true, "partially-released")]
    [InlineData(false, false, "not-released")]
    public async Task One_music_idle_timer_reports_both_outcomes(bool cache, bool assistant, string state)
    {
        var rig = new Rig { FreeResult = () => cache, AssistantResult = assistant };
        (await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.MusicJobOwner, CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Equal(state, rig.Service.Snapshot().State);
        Assert.Equal(cache, rig.Service.Snapshot().CachedModelsReleased);
        Assert.Equal(assistant, rig.Service.Snapshot().AssistantUnloaded);
        Assert.Contains(assistant ? "assistant was unloaded" : "assistant could not be safely unloaded",
            rig.Service.Snapshot().Message);
    }

    [Fact]
    public async Task Gaming_mode_skips_the_release()
    {
        var rig = new Rig { Gaming = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        Assert.Equal("skipped", rig.Service.Snapshot().State);
        Assert.Null(rig.Service.Snapshot().CachedModelsReleased);
        Assert.Null(rig.Service.Snapshot().AssistantUnloaded);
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
        Assert.Contains(nameof(InvalidOperationException), rig.Service.Snapshot().Message);
    }

    [Fact]
    public async Task A_cache_failure_does_not_prevent_releasing_the_dedicated_assistant()
    {
        var rig = new Rig { FreeResult = () => throw new InvalidOperationException(), AssistantResult = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.AssistantCalls);
        var status = rig.Service.Snapshot();
        Assert.Equal("partially-released", status.State);
        Assert.False(status.CachedModelsReleased);
        Assert.True(status.AssistantUnloaded);
    }

    [Fact]
    public async Task A_failed_assistant_release_keeps_the_confirmed_cache_result_visible()
    {
        var rig = new Rig { ReleaseAssistant = () => throw new InvalidOperationException() };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        var status = rig.Service.Snapshot();
        Assert.Equal("partially-released", status.State);
        Assert.True(status.CachedModelsReleased);
        Assert.False(status.AssistantUnloaded);
    }

    [Fact]
    public async Task Gaming_starting_during_cache_release_stops_the_idle_timer_before_the_assistant()
    {
        var rig = new Rig();
        rig.FreeResult = () => { rig.Gaming = true; return true; };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(0, rig.AssistantCalls);
        var status = rig.Service.Snapshot();
        Assert.Equal("skipped", status.State);
        Assert.True(status.CachedModelsReleased);
        Assert.Null(status.AssistantUnloaded);
    }

    [Fact]
    public async Task Cancelling_a_timer_in_cache_release_does_not_start_assistant_cleanup()
    {
        var rig = new Rig();
        rig.FreeResult = () => { rig.Service.CancelPending(); return true; };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(0, rig.AssistantCalls);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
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
