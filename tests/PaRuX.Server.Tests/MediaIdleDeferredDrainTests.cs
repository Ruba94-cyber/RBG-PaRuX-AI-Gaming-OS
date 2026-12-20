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
        await rig.PassOriginalWindowAsync();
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
        await rig.PassOriginalWindowAsync();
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
        await rig.PassOriginalWindowAsync();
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
        await rig.PassOriginalWindowAsync();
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
        await rig.PassOriginalWindowAsync();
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
        await rig.PassOriginalWindowAsync();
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
        await rig.PassOriginalWindowAsync(expectDeferred: false);
        await rig.SettledAsync();
        Assert.Equal("gpu-busy", rig.Service.Snapshot().NotAttemptedReason);
        Assert.False(rig.Deferred.Task.IsCompleted);
        rig.AssertNoCleanup();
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
        public volatile bool Owned = true;
        public CancellationToken TestTimeout => _deadline.Token;

        public Rig()
        {
            Coordinator.RegisterPassiveAssistantDrainCapture(() => Owned ? () => Owned : null);
            Service = new MediaIdleReleaseService(new MediaIdleReleaseService.Hooks(
                () => Gaming.IsCancellationRequested,
                (_, _) => { Interlocked.Increment(ref FreeCalls); return Task.FromResult(true); },
                (_, _) =>
                {
                    Interlocked.Increment(ref AssistantCalls);
                    return Task.FromResult(new MediaIdleReleaseService.AssistantReleaseAttempt(AssistantExits));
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
            return await Coordinator.AcquireTextAsync("long-foreground", TestTimeout);
        }

        public async Task PassOriginalWindowAsync(bool expectDeferred = true)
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
            if (expectDeferred)
                Assert.Same(Deferred.Task, await Task.WhenAny(Deferred.Task, Service.WhenIdleForTests()).WaitAsync(TestTimeout));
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
