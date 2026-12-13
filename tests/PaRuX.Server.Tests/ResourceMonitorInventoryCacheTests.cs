using PaRuX.Contracts;
using PaRuX.Services;

using Xunit;
namespace PaRuX.Server.Tests;

public sealed class ResourceMonitorInventoryCacheTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _utc = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => _utc;
        public override long GetTimestamp() => _timestamp;
        public void Advance(int elapsedSeconds, int wallSeconds)
        {
            _timestamp += TimeSpan.FromSeconds(elapsedSeconds).Ticks;
            _utc += TimeSpan.FromSeconds(wallSeconds);
        }
    }

    [Theory]
    [InlineData(-3600)]
    [InlineData(0)]
    [InlineData(3600)]
    [InlineData(9)]
    public async Task Detached_adapter_disappears_after_elapsed_ttl_despite_wall_clock_change(int wallSeconds)
    {
        var clock = new Clock();
        var gpu = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true,
            GpuAdapters = new() { new() { Name = "Synthetic NVIDIA eGPU", VendorId = 0x10de,
                DedicatedVideoMemoryBytes = 16L * 1024 * 1024 * 1024 } }
        };
        var detached = new RuntimeManagerHardwareStatus { GpuInventoryAvailable = true };
        int reads = 0;
        var cache = new ResourceMonitorInventoryCache(_ => Task.FromResult(++reads == 1 ? gpu : detached), clock);

        Assert.Same(gpu, await cache.GetAsync(default));
        clock.Advance(9, wallSeconds);
        Assert.Same(gpu, await cache.GetAsync(default));
        Assert.Equal(1, reads);
        clock.Advance(1, 1);
        Assert.Same(detached, await cache.GetAsync(default));
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(-3600)]
    [InlineData(0)]
    [InlineData(3600)]
    [InlineData(7)]
    public async Task Failed_probe_retries_after_elapsed_backoff_despite_wall_clock_change(int wallSeconds)
    {
        var clock = new Clock();
        var recovered = new RuntimeManagerHardwareStatus { GpuInventoryAvailable = true };
        int reads = 0;
        var cache = new ResourceMonitorInventoryCache(_ => ++reads == 1
            ? Task.FromException<RuntimeManagerHardwareStatus>(new InvalidOperationException())
            : Task.FromResult(recovered), clock);

        Assert.Null(await cache.GetAsync(default));
        clock.Advance(7, wallSeconds);
        Assert.Null(await cache.GetAsync(default));
        Assert.Equal(1, reads);
        clock.Advance(1, 1);
        Assert.Same(recovered, await cache.GetAsync(default));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Failed_refresh_never_returns_expired_dedicated_capacity_and_drains_concurrent_readers()
    {
        var clock = new Clock();
        var original = new RuntimeManagerHardwareStatus { GpuInventoryAvailable = true };
        var refresh = new TaskCompletionSource<RuntimeManagerHardwareStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var cache = new ResourceMonitorInventoryCache(_ => ++reads == 1 ? Task.FromResult(original) : refresh.Task, clock);

        Assert.Same(original, await cache.GetAsync(default));
        clock.Advance(10, 10);
        Task<RuntimeManagerHardwareStatus?> first = cache.GetAsync(default);
        Task<RuntimeManagerHardwareStatus?> second = cache.GetAsync(default);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        refresh.SetException(new InvalidOperationException());
        Assert.Null(await first);
        Assert.Null(await second);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Caller_canceled_observation_does_not_create_failure_backoff()
    {
        var clock = new Clock();
        using var caller = new CancellationTokenSource();
        var recovered = new RuntimeManagerHardwareStatus();
        int reads = 0;
        var cache = new ResourceMonitorInventoryCache(ct =>
        {
            if (++reads != 1) return Task.FromResult(recovered);
            caller.Cancel();
            return Task.FromCanceled<RuntimeManagerHardwareStatus>(ct);
        }, clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetAsync(caller.Token));
        Assert.Same(recovered, await cache.GetAsync(default));
        Assert.Equal(2, reads);
    }
}
