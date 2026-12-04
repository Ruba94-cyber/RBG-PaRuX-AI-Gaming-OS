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
    public async Task A_cancelled_caller_cannot_use_an_already_cached_measurement()
    {
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(_ => Task.FromResult(Device(15000)), () => Now);
        await provider.GetSnapshotAsync(default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetSnapshotAsync(new CancellationToken(true)));
    }
}
