using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaSetupInventoryCacheTests
{
    [Fact]
    public void Wall_clock_rollback_does_not_extend_inventory_reuse()
    {
        var time = new ProbeClock();
        var cache = new MediaSetupInventoryCache<int>(time);
        int reads = 0;
        int Observe() => ++reads;

        Assert.Equal(1, cache.Read(false, Observe));
        time.Utc = time.Utc.AddHours(-6);
        time.Timestamp = TimeSpan.FromSeconds(19).Ticks;
        Assert.Equal(1, cache.Read(false, Observe));
        time.Timestamp = TimeSpan.FromSeconds(20).Ticks;
        Assert.Equal(2, cache.Read(false, Observe));
        Assert.Equal(3, cache.Read(true, Observe));
    }

    [Fact]
    public void A_slow_probe_does_not_get_a_fresh_window_after_it_returns()
    {
        var time = new ProbeClock();
        var cache = new MediaSetupInventoryCache<int>(time);
        Assert.Equal(1, cache.Read(false, () =>
        {
            time.Timestamp = TimeSpan.FromSeconds(21).Ticks;
            return 1;
        }));
        Assert.Equal(2, cache.Read(false, () => 2));
    }

    [Fact]
    public void An_earlier_probe_cannot_overwrite_one_that_finishes_first()
    {
        var cache = new MediaSetupInventoryCache<string>(new ProbeClock());
        Assert.Equal("earlier", cache.Read(false, () =>
        {
            Assert.Equal("later", cache.Read(true, () => "later"));
            return "earlier";
        }));
        Assert.Equal("later", cache.Read(false, () => "unneeded probe"));
    }

    [Fact]
    public void A_changed_depth_source_does_not_reuse_the_other_inventory()
    {
        var cache = new MediaSetupInventoryCache<(bool Managed, string Stamp)>(new ProbeClock());
        int reads = 0;
        string Read(bool managed) => cache.Read(false, () => (managed, (++reads).ToString()),
            entry => entry.Managed == managed).Stamp;

        Assert.Equal("1", Read(false));
        Assert.Equal("1", Read(false));
        Assert.Equal("2", Read(true));
        Assert.Equal("2", Read(true));
        Assert.Equal("3", Read(false));
    }

    private sealed class ProbeClock : TimeProvider
    {
        internal long Timestamp;
        internal DateTimeOffset Utc = DateTimeOffset.UnixEpoch.AddYears(50);
        public override DateTimeOffset GetUtcNow() => Utc;
        public override long GetTimestamp() => Timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
}
