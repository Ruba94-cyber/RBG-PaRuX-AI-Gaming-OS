using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("VulkanDeviceStatic")]
public sealed class VulkanListingRollbackTests : IDisposable
{
    public VulkanListingRollbackTests() => VulkanDeviceSelector.ResetForTests();
    public void Dispose() => VulkanDeviceSelector.ResetForTests();

    [Theory]
    [InlineData(true, "at-boundary", false)]
    [InlineData(false, "at-boundary", false)]
    [InlineData(true, "future", true)]
    [InlineData(false, "future", true)]
    [InlineData(true, "expired-with-rollback", true)]
    [InlineData(false, "expired-with-rollback", true)]
    [InlineData(true, "elapsed-backwards", true)]
    public async Task Cached_listing_respects_both_future_refusal_and_hard_elapsed_expiry(
        bool populated, string clockChange, bool reprobe)
    {
        var clock = new SyntheticClock();
        VulkanDeviceSelector.CacheClock = clock;
        int listings = 0;
        VulkanDeviceSelector.ListDevicesOverrideForTests = (_, _) =>
        {
            listings++;
            return Task.FromResult(listings == 1
                ? populated ? "Vulkan2: Old GPU (4096 MiB, 2048 MiB free)" : ""
                : "Vulkan4: Replacement GPU (8192 MiB, 6144 MiB free)");
        };
        var inventory = new GpuInventoryStatus { Available = true };
        var first = await VulkanDeviceSelector.ChooseAsync(inventory, 0, null, CancellationToken.None);
        Assert.Equal(populated ? "Vulkan2" : "Vulkan0", first.Device);

        int lifetimeSeconds = populated ? 20 : 120;
        switch (clockChange)
        {
            case "at-boundary": clock.Advance(lifetimeSeconds, lifetimeSeconds); break;
            case "future": clock.Advance(-1, 1); break;
            case "expired-with-rollback": clock.Advance(1, lifetimeSeconds + 1); break;
            case "elapsed-backwards": clock.Advance(1, -1); break;
        }

        var next = await VulkanDeviceSelector.ChooseAsync(inventory, 0, null, CancellationToken.None);

        Assert.Equal(reprobe ? 2 : 1, listings);
        Assert.Equal(reprobe ? "Vulkan4" : first.Device, next.Device);
    }

    private sealed class SyntheticClock : TimeProvider
    {
        private DateTimeOffset _wall = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        private long _timestamp = 1_000;
        public override long TimestampFrequency => 1;
        public override DateTimeOffset GetUtcNow() => _wall;
        public override long GetTimestamp() => _timestamp;

        internal void Advance(int wallSeconds, int elapsedSeconds)
        {
            _wall = _wall.AddSeconds(wallSeconds);
            _timestamp += elapsedSeconds;
        }
    }
}
