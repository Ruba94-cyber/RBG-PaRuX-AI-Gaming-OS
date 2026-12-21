using System.Threading.Channels;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaIdleDeferredDrainTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Long_foreground_text_gets_one_cleanup_only_after_a_fresh_shared_quiet_interval(bool assistantExits)
    {
        using var rig = new Rig { AssistantExits = assistantExits };
        await using var text = await rig.StartBlockedCycleAsync();
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
        rig.AssertNoCleanup();
        await text.DisposeAsync();

        var renewed = await rig.NextDelayAsync();
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, renewed.Duration);
        Assert.Equal("armed", rig.Service.Snapshot().State);
        rig.AssertNoCleanup();
        renewed.Elapsed.TrySetResult();
        await rig.SettledAsync();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Equal(assistantExits ? "released" : "partially-released", rig.Service.Snapshot().State);
        Assert.False(rig.Delays.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_new_text_reader_interrupts_the_renewed_clock_even_if_it_finishes_before_the_deadline()
    {
        using var rig = new Rig();
        await using var first = await rig.StartBlockedCycleAsync();
        await first.DisposeAsync();
        var interrupted = await rig.NextDelayAsync();

        await using (await rig.Coordinator.AcquireTextAsync("later-foreground", rig.TestTimeout))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted.Completion.WaitAsync(rig.TestTimeout));

        var renewed = await rig.NextDelayAsync();
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, renewed.Duration);
        interrupted.Elapsed.TrySetResult(); // a late callback from the older window is inert
        rig.AssertNoCleanup();
        renewed.Elapsed.TrySetResult();
        await rig.SettledAsync();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
    }

    [Fact]
    public async Task A_queued_nonmedia_writer_blocks_the_rearm_and_cannot_be_overtaken()
    {
        using var rig = new Rig();
        await using var text = await rig.StartBlockedCycleAsync();
        Task<MediaExecutionCoordinator.Lease> waiting = rig.Coordinator.AcquireAsync("untracked-runtime-writer", rig.TestTimeout).AsTask();
        Assert.Equal(1, rig.Coordinator.Snapshot().Waiting);
        Assert.False(rig.Delays.Reader.TryRead(out _));
        await text.DisposeAsync();

        await using (await waiting.WaitAsync(rig.TestTimeout))
        {
            Assert.Equal("untracked-runtime-writer", rig.Coordinator.Snapshot().ActiveOwner);
            Assert.False(rig.Delays.Reader.TryRead(out _));
            rig.AssertNoCleanup();
        }

        var renewed = await rig.NextDelayAsync();
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, renewed.Duration);
        renewed.Elapsed.TrySetResult();
        await rig.SettledAsync();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_replaced_assistant_cannot_reuse_the_deferred_cycle(bool beforeDrain)
    {
        using var rig = new Rig();
        await using var text = await rig.StartBlockedCycleAsync();
        if (beforeDrain) rig.Owned = false;
        await text.DisposeAsync();
        if (!beforeDrain)
        {
            var renewed = await rig.NextDelayAsync();
            rig.Owned = false;
            renewed.Elapsed.TrySetResult();
        }
        await rig.SettledAsync();
        rig.AssertNoCleanup();
        Assert.Equal("runtime-replaced", rig.Service.Snapshot().NotAttemptedReason);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Gaming_and_host_shutdown_unregister_waiters_and_retire_the_renewed_window(bool gaming, bool afterDrain)
    {
        using var rig = new Rig();
        await using var text = await rig.StartBlockedCycleAsync();
        if (afterDrain)
        {
            await text.DisposeAsync();
            Assert.Equal(MediaIdleReleaseService.IdleExpiry, (await rig.NextDelayAsync()).Duration);
        }

        if (gaming) rig.Gaming.Cancel(); else rig.Shutdown.Cancel();
        await rig.SettledAsync();
        rig.AssertNoCleanup();
        if (gaming) Assert.Equal("skipped", rig.Service.Snapshot().State);
        Assert.False(rig.Delays.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_new_media_writer_retires_deferred_wait_without_borrowing_its_cycle()
    {
        using var rig = new Rig();
        await using var text = await rig.StartBlockedCycleAsync();
        Task old = rig.Service.WhenIdleForTests();
        var queued = rig.Coordinator.AcquireAsync("media:video", rig.TestTimeout).AsTask();
        await text.DisposeAsync();
        await using (await queued.WaitAsync(rig.TestTimeout))
        {
            await old.WaitAsync(rig.TestTimeout);
            Assert.Equal("busy", rig.Service.Snapshot().State);
            rig.AssertNoCleanup();
        }
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, (await rig.NextDelayAsync()).Duration);
        rig.AssertNoCleanup();
    }

    [Fact]
    public async Task No_positive_assistant_drain_witness_preserves_the_original_bounded_busy_outcome()
    {
        using var rig = new Rig { Owned = false };
        await using var text = await rig.StartBlockedCycleAsync();
        await rig.PassBoundedFallbackWindowAsync();
        await rig.SettledAsync();
        Assert.Equal("gpu-busy", rig.Service.Snapshot().NotAttemptedReason);
        Assert.False(rig.Deferred.Task.IsCompleted);
        rig.AssertNoCleanup();
    }

    [Fact]
    public async Task Brief_foreground_work_before_first_expiry_restarts_the_full_idle_window()
    {
        using var rig = new Rig();
        await using (await rig.Coordinator.AcquireAsync("media:image", rig.TestTimeout)) { }
        var original = await rig.NextDelayAsync();
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, original.Duration);

        // Complete the reader before allowing the first timer callback to
        // finish. A purely instantaneous drain check cannot see this use.
        await using (await rig.Coordinator.AcquireTextAsync("brief-foreground", rig.TestTimeout)) { }
        original.Elapsed.TrySetResult();
        Task<ManualDelay> next = rig.NextDelayAsync().AsTask();
        Task winner = await Task.WhenAny(next, rig.SettledAsync()).WaitAsync(rig.TestTimeout);
        Assert.True(ReferenceEquals(next, winner),
            $"Cleanup settled without a fresh idle window (cache={rig.FreeCalls}; assistant={rig.AssistantCalls}).");
        var renewed = await next;
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, renewed.Duration);
        rig.AssertNoCleanup();
        renewed.Elapsed.TrySetResult();
        await rig.SettledAsync();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.False(rig.Delays.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Uninterrupted_first_quiet_window_releases_once_without_a_second_timer()
    {
        using var rig = new Rig();
        await using (await rig.Coordinator.AcquireAsync("media:image", rig.TestTimeout)) { }
        var first = await rig.NextDelayAsync();
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, first.Duration);
        rig.AssertNoCleanup();
        first.Elapsed.TrySetResult();
        await rig.SettledAsync();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.False(rig.Delays.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Writer_arrival_during_cache_defers_the_same_assistant_until_one_fresh_full_interval(
        bool writerCancels, bool cacheAcknowledged)
    {
        using var rig = new Rig();
        using var writerCancel = CancellationTokenSource.CreateLinkedTokenSource(rig.TestTimeout);
        ManualDelay cache = await HoldCacheAsync(rig, cacheAcknowledged);
        var writer = rig.Coordinator.AcquireAsync("untracked-reconfiguration", writerCancel.Token).AsTask();
        Assert.Equal(1, rig.Coordinator.Snapshot().Waiting);
        if (writerCancels)
        {
            writerCancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer);
            cache.Elapsed.TrySetResult();
        }
        else
        {
            cache.Elapsed.TrySetResult();
            await using (await writer.WaitAsync(rig.TestTimeout))
            {
                Assert.Equal(0, rig.AssistantCalls);
                Assert.False(rig.Delays.Reader.TryRead(out _));
            }
        }

        var renewed = await RenewalAsync(rig);
        Assert.Null(rig.Service.Snapshot().CachedModelsReleased);
        renewed.Elapsed.TrySetResult();
        await rig.SettledAsync();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Equal(cacheAcknowledged ? "released" : "partially-released", rig.Service.Snapshot().State);
        Assert.True(rig.Service.Snapshot().AssistantUnloaded);
        Assert.Equal(cacheAcknowledged, rig.Service.Snapshot().CachedModelsReleased);
        Assert.Null(rig.Service.Snapshot().ImageCycle);
        Assert.False(rig.Delays.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("later-writer")]
    [InlineData("new-media")]
    [InlineData("gaming")]
    [InlineData("shutdown")]
    public async Task Renewed_assistant_interval_never_rearms_twice_or_touches_a_retired_launch(string interruption)
    {
        using var rig = new Rig();
        ManualDelay cache = await HoldCacheAsync(rig);
        using var writerCancel = CancellationTokenSource.CreateLinkedTokenSource(rig.TestTimeout);
        var writer = rig.Coordinator.AcquireAsync("untracked-reconfiguration", writerCancel.Token).AsTask();
        writerCancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer);
        cache.Elapsed.TrySetResult();

        var renewed = await RenewalAsync(rig);
        var old = rig.SettledAsync();
        switch (interruption)
        {
            case "replacement": rig.Owned = false; break;
            case "later-writer":
                await using (await rig.Coordinator.AcquireAsync("later-foreground-writer", rig.TestTimeout)) { }
                break;
            case "new-media":
                await using (await rig.Coordinator.AcquireAsync("media:video", rig.TestTimeout))
                    await old;
                break;
            case "gaming": rig.Gaming.Cancel(); break;
            case "shutdown": rig.Shutdown.Cancel(); break;
        }
        renewed.Elapsed.TrySetResult();
        await old;
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        if (interruption != "new-media")
        {
            if (interruption != "shutdown") Assert.True(rig.Service.Snapshot().CachedModelsReleased);
            Assert.False(rig.Delays.Reader.TryRead(out _));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_assistant_interval_is_armed_before_drain_or_after_replacement_or_shutdown(bool shutdown)
    {
        using var rig = new Rig();
        ManualDelay cache = await HoldCacheAsync(rig);
        var writer = rig.Coordinator.AcquireAsync("untracked-reconfiguration", rig.TestTimeout).AsTask();
        cache.Elapsed.TrySetResult();
        var old = rig.SettledAsync();
        await using (await writer.WaitAsync(rig.TestTimeout))
        {
            Assert.False(rig.Delays.Reader.TryRead(out _));
            if (shutdown)
            {
                rig.Shutdown.Cancel();
                await old;
            }
            else
                rig.Owned = false;
        }
        await old;
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        Assert.False(rig.Delays.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Writer_arrival_after_assistant_probe_begins_does_not_authorize_another_probe()
    {
        using var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Assistant = async (ct, fence) =>
        {
            Assert.True(fence!());
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            Assert.False(fence!());
            return new(false);
        };
        await using (await rig.Coordinator.AcquireAsync("media:image", rig.TestTimeout)) { }
        (await rig.NextDelayAsync()).Elapsed.TrySetResult();
        await entered.Task.WaitAsync(rig.TestTimeout);
        using var writerCancel = CancellationTokenSource.CreateLinkedTokenSource(rig.TestTimeout);
        var writer = rig.Coordinator.AcquireAsync("untracked-reconfiguration", writerCancel.Token).AsTask();
        writerCancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer);
        release.TrySetResult();
        await rig.SettledAsync();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Null(rig.Service.Snapshot().ExitedAssistant);
        Assert.False(rig.Delays.Reader.TryRead(out _));
    }

    private static async Task<ManualDelay> HoldCacheAsync(Rig rig, bool acknowledged = true)
    {
        var entered = new TaskCompletionSource<ManualDelay>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Free = async (ct, scope) =>
        {
            var held = new ManualDelay(TimeSpan.Zero, ct);
            entered.TrySetResult(held);
            await held.Completion;
            Assert.True(scope!());
            return acknowledged;
        };
        await using (await rig.Coordinator.AcquireAsync("media:image", rig.TestTimeout)) { }
        (await rig.NextDelayAsync()).Elapsed.TrySetResult();
        return await entered.Task.WaitAsync(rig.TestTimeout);
    }

    private static async Task<ManualDelay> RenewalAsync(Rig rig)
    {
        Task<ManualDelay> next = rig.NextDelayAsync().AsTask();
        Task winner = await Task.WhenAny(next, rig.SettledAsync()).WaitAsync(rig.TestTimeout);
        Assert.Same(next, winner);
        var renewed = await next;
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, renewed.Duration);
        Assert.Equal("armed", rig.Service.Snapshot().State);
        Assert.Null(rig.Service.Snapshot().ImageCycle);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
        Assert.Equal(0, rig.Coordinator.Snapshot().Waiting);
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        return renewed;
    }

    private sealed class ManualDelay
    {
        public TimeSpan Duration { get; }
        public readonly TaskCompletionSource Elapsed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion { get; }

        public ManualDelay(TimeSpan duration, CancellationToken token)
        {
            Duration = duration;
            Completion = Elapsed.Task.WaitAsync(token);
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(8));
        public readonly CancellationTokenSource Gaming = new();
        public readonly CancellationTokenSource Shutdown = new();
        public readonly Channel<ManualDelay> Delays = Channel.CreateUnbounded<ManualDelay>();
        public readonly TaskCompletionSource Deferred = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly MediaExecutionCoordinator Coordinator = new();
        public readonly MediaIdleReleaseService Service;
        public int FreeCalls, AssistantCalls;
        public bool AssistantExits = true;
        public Func<CancellationToken, Func<bool>?, Task<bool>>? Free;
        public Func<CancellationToken, Func<bool>?, Task<MediaIdleReleaseService.AssistantReleaseAttempt>>? Assistant;
        public volatile bool Owned = true;
        public CancellationToken TestTimeout => _deadline.Token;

        public Rig()
        {
            Coordinator.RegisterPassiveAssistantDrainCapture(() => Owned ? () => Owned : null);
            Service = new MediaIdleReleaseService(new MediaIdleReleaseService.Hooks(
                () => Gaming.IsCancellationRequested,
                (ct, scope) =>
                {
                    Interlocked.Increment(ref FreeCalls);
                    return Free?.Invoke(ct, scope) ?? Task.FromResult(true);
                },
                (ct, scope) =>
                {
                    Interlocked.Increment(ref AssistantCalls);
                    return Assistant?.Invoke(ct, scope)
                        ?? Task.FromResult(new MediaIdleReleaseService.AssistantReleaseAttempt(AssistantExits && scope?.Invoke() == true));
                },
                Coordinator.TryAcquireIdleRelease,
                (time, token) =>
                {
                    var delay = new ManualDelay(time, token);
                    Delays.Writer.TryWrite(delay);
                    return delay.Completion;
                },
                () => DateTime.UtcNow, MediaIdleReleaseService.IdleExpiry,
                CaptureGamingEpochRetirement: () => () => Gaming.IsCancellationRequested,
                ReadAssistantDrainProof: Coordinator.ReadPassiveAssistantDrainProof,
                WaitForDrain: (transition, token) =>
                {
                    Deferred.TrySetResult();
                    return Coordinator.WaitForIdleReleaseDrainAsync(transition, token);
                },
                CaptureGamingCancellation: () => Gaming.Token, Shutdown: Shutdown.Token
                ));
            Coordinator.MediaLeaseChanged += Service.OnLeaseChanged;
        }

        public async Task<MediaExecutionCoordinator.Lease> StartBlockedCycleAsync()
        {
            await using (await Coordinator.AcquireAsync("media:image", TestTimeout)) { }
            ManualDelay? first = Owned ? await NextDelayAsync() : null;
            var text = await Coordinator.AcquireTextAsync("long-foreground", TestTimeout);
            if (first is not null)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Completion.WaitAsync(TestTimeout));
            return text;
        }

        public async Task PassBoundedFallbackWindowAsync()
        {
            var first = await NextDelayAsync();
            Assert.Equal(MediaIdleReleaseService.IdleExpiry, first.Duration);
            first.Elapsed.TrySetResult();
            for (int i = 0; i < MediaIdleReleaseService.BusyRetryCount; i++)
            {
                var retry = await NextDelayAsync();
                Assert.Equal(MediaIdleReleaseService.BusyRetryDelay, retry.Duration);
                retry.Elapsed.TrySetResult();
            }

        }

        public ValueTask<ManualDelay> NextDelayAsync() => Delays.Reader.ReadAsync(TestTimeout);
        public Task SettledAsync() => Service.WhenIdleForTests().WaitAsync(TestTimeout);
        public void AssertNoCleanup() { Assert.Equal(0, FreeCalls); Assert.Equal(0, AssistantCalls); }

        public void Dispose()
        {
            Service.CancelPending();
            _deadline.Cancel();
            Gaming.Dispose();
            Shutdown.Dispose();
            _deadline.Dispose();
        }
    }
}
