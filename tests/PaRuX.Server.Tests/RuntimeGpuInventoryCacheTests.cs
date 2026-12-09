using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeGpuInventoryCacheTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; set; }
        public DateTimeOffset Wall { get; set; } = DateTimeOffset.UnixEpoch;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        public override DateTimeOffset GetUtcNow() => Wall;
    }

    [Fact]
    public void Wall_clock_rollback_never_extends_the_gpu_inventory_age()
    {
        var clock = new Clock();
        int reads = 0;
        var connected = new GpuInventoryStatus { Available = true, Source = "connected" };
        var detached = new GpuInventoryStatus { Available = false, Source = "detached" };
        var cache = new RuntimeGpuInventoryCache(() => ++reads == 1 ? connected : detached, clock);

        Assert.Same(connected, cache.Get());
        clock.Wall = clock.Wall.AddHours(-2);
        clock.Ticks = TimeSpan.FromSeconds(4).Ticks;
        Assert.Same(connected, cache.Get());
        clock.Ticks = TimeSpan.FromSeconds(5).Ticks;
        Assert.Same(detached, cache.Get());
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Probe_time_counts_and_backward_elapsed_time_never_reuses_old_inventory()
    {
        var clock = new Clock { Ticks = 100 };
        int reads = 0;
        var cache = new RuntimeGpuInventoryCache(() =>
        {
            if (++reads == 1) clock.Ticks += TimeSpan.FromSeconds(5).Ticks;
            return new GpuInventoryStatus { Source = reads.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }, clock);

        Assert.Equal("1", cache.Get().Source);
        Assert.Equal("2", cache.Get().Source);
        clock.Ticks -= 1;
        Assert.Equal("3", cache.Get().Source);
        Assert.Equal(3, reads);
    }
}
