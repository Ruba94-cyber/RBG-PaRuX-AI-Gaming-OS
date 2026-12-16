using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GpuSnapshotInvalidationTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    private static List<GpuPerformanceTelemetryDto> Device(int free) =>
        [new() { Index = 0, MemoryFreeMib = free, MemoryTotalMib = 16384, SampledUtc = Now }];

    [Fact]
    public async Task A_measurement_in_flight_at_invalidation_is_unknown_to_its_original_caller_and_cannot_repopulate_the_cache()
    {
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(async ct =>
        {
            if (Interlocked.Increment(ref calls) != 1) return Device(4096);
            started.SetResult();
            await release.Task.WaitAsync(ct);
            return Device(15000);
        }, () => Now);

        var first = provider.GetSnapshotAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        provider.Invalidate();
        release.SetResult();

        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        var fresh = await provider.GetSnapshotAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(4096, fresh!.Devices[0].MemoryFreeMib);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Invalidating_during_the_fresh_cache_check_retries_without_serving_the_old_sample()
    {
        CachedGpuPerformanceTelemetrySnapshotProvider provider = null!;
        int calls = 0;
        bool invalidateOnce = false;
        provider = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(Device(++calls == 1 ? 15000 : 4096)),
            () =>
            {
                if (invalidateOnce)
                {
                    invalidateOnce = false;
                    provider.Invalidate();
                }
                return Now;
            });

        Assert.Equal(15000, (await provider.GetSnapshotAsync(default))!.Devices[0].MemoryFreeMib);
        invalidateOnce = true;
        Assert.Equal(4096, (await provider.GetSnapshotAsync(default))!.Devices[0].MemoryFreeMib);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Invalidating_during_the_nonblocking_cache_check_reports_unknown_without_waiting()
    {
        CachedGpuPerformanceTelemetrySnapshotProvider provider = null!;
        bool invalidateOnce = false;
        provider = new CachedGpuPerformanceTelemetrySnapshotProvider(_ => Task.FromResult(Device(15000)),
            () =>
            {
                if (invalidateOnce)
                {
                    invalidateOnce = false;
                    provider.Invalidate();
                }
                return Now;
            });
        await provider.GetSnapshotAsync(default);
        invalidateOnce = true;

        var result = provider.GetLatestForResourceGuardAsync(default);
        Assert.True(result.IsCompleted);
        Assert.Null(await result);
    }

    [Fact]
    public async Task A_sudden_utc_correction_cannot_extend_the_blocking_cache_lease()
    {
        int calls = 0;
        var clock = new SplitClock();
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(Device(++calls == 1 ? 15000 : 4096)), clock: clock);
        Assert.Equal(15000, (await provider.GetSnapshotAsync(default))!.Devices[0].MemoryFreeMib);

        // Only a quarter second appears to have passed in UTC, but more
        // than the full cache lease elapsed on the local monotonic clock.
        clock.Advance(TimeSpan.FromMilliseconds(1100), TimeSpan.FromMilliseconds(250));
        Assert.Equal(4096, (await provider.GetSnapshotAsync(default))!.Devices[0].MemoryFreeMib);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_nonblocking_guard_refuses_past_two_elapsed_seconds_even_if_utc_was_reset()
    {
        var clock = new SplitClock();
        int calls = 0;
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ =>
            {
                if (Interlocked.Increment(ref calls) == 1) return Task.FromResult(Device(15000));
                refreshStarted.TrySetResult();
                return Task.FromResult(Device(4096));
            }, clock: clock);

        Assert.NotNull(await provider.GetSnapshotAsync(default));
        clock.Advance(TimeSpan.FromMilliseconds(2001), TimeSpan.Zero);
        var result = provider.GetLatestForResourceGuardAsync(default);
        Assert.True(result.IsCompleted);
        Assert.Null(await result);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4096, (await provider.GetSnapshotAsync(default))!.Devices[0].MemoryFreeMib);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_probe_that_ages_past_the_guard_ceiling_before_publication_cannot_return_its_sample()
    {
        var clock = new SplitClock();
        int calls = 0;
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(_ =>
        {
            if (++calls != 1) return Task.FromResult(Device(4096));
            clock.Advance(TimeSpan.FromMilliseconds(2001), TimeSpan.Zero);
            return Task.FromResult(Device(15000));
        }, clock: clock);

        Assert.Null(await provider.GetSnapshotAsync(default));
        Assert.Equal(4096, (await provider.GetSnapshotAsync(default))!.Devices[0].MemoryFreeMib);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_slow_capture_cannot_get_an_extra_lease_after_publication(bool blocking)
    {
        var clock = new SplitClock();
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(async ct =>
        {
            if (Interlocked.Increment(ref calls) != 1)
            {
                started.TrySetResult();
                if (!blocking) await release.Task.WaitAsync(ct);
                return Device(4096);
            }
            clock.Advance(TimeSpan.FromMilliseconds(1500), TimeSpan.Zero);
            return Device(15000);
        }, clock: clock);

        Assert.Equal(15000, (await provider.GetSnapshotAsync(default))!.Devices[0].MemoryFreeMib);
        clock.Advance(TimeSpan.FromMilliseconds(400), TimeSpan.Zero);
        Assert.Equal(15000, (await provider.GetLatestForResourceGuardAsync(default))!.Devices[0].MemoryFreeMib);
        clock.Advance(TimeSpan.FromMilliseconds(101), TimeSpan.Zero);
        if (!blocking)
        {
            try
            {
                var first = provider.GetLatestForResourceGuardAsync(default);
                Assert.True(first.IsCompleted);
                Assert.Null(await first);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var otherReaders = Enumerable.Range(0, 3)
                    .Select(_ => provider.GetLatestForResourceGuardAsync(default)).ToArray();
                Assert.All(otherReaders, result => Assert.True(result.IsCompleted));
                Assert.All(await Task.WhenAll(otherReaders), Assert.Null);
                Assert.Equal(2, calls);
            }
            finally { release.TrySetResult(); }
        }
        Assert.Equal(4096, (await provider.GetSnapshotAsync(default))!.Devices[0].MemoryFreeMib);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(10, 9)]
    [InlineData(long.MaxValue, long.MinValue)]
    [InlineData(long.MinValue, long.MaxValue)]
    public async Task Reversed_or_unrepresentable_elapsed_capture_timestamps_fail_closed(long start, long end)
    {
        var clock = new SplitClock();
        clock.SetTimestamp(start);
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(_ =>
        {
            clock.SetTimestamp(end);
            return Task.FromResult(Device(15000));
        }, clock: clock);

        Assert.Null(await provider.GetSnapshotAsync(default));
    }

    private sealed class SplitClock : TimeProvider
    {
        private long _timestamp;
        private long _utcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);
        internal void SetTimestamp(long timestamp) => Volatile.Write(ref _timestamp, timestamp);
        public override DateTimeOffset GetUtcNow() => Now.AddTicks(Volatile.Read(ref _utcTicks));
        internal void Advance(TimeSpan monotonic, TimeSpan utc)
        {
            Interlocked.Add(ref _timestamp, monotonic.Ticks);
            Interlocked.Add(ref _utcTicks, utc.Ticks);
        }
    }

    [Fact]
    public async Task A_cancelled_caller_cannot_use_an_already_cached_measurement()
    {
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(_ => Task.FromResult(Device(15000)), () => Now);
        await provider.GetSnapshotAsync(default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetSnapshotAsync(new CancellationToken(true)));
    }
}
