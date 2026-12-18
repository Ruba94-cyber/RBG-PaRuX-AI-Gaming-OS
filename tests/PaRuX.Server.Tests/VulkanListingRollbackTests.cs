using System.Reflection;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("VulkanDeviceStatic")]
public sealed class VulkanListingRollbackTests : IDisposable
{
    public VulkanListingRollbackTests() => VulkanDeviceSelector.ResetForTests();
    public void Dispose() => VulkanDeviceSelector.ResetForTests();

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Cached_listing_from_the_future_never_selects_an_old_ordinal(bool populated, bool rolledBack)
    {
        // Exercise the real cache path and provide output only through the existing inert listing seam.
        var cache = Assert.IsType<Dictionary<string, (List<VulkanDeviceSelector.VulkanDevice> Devices, DateTime FetchedUtc)>>(
            typeof(VulkanDeviceSelector).GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null));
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
        string key = Assert.Single(cache).Key;
        if (rolledBack)
            cache[key] = (cache[key].Devices, DateTime.UtcNow.AddMinutes(1));

        var next = await VulkanDeviceSelector.ChooseAsync(inventory, 0, null, CancellationToken.None);

        Assert.Equal(rolledBack ? 2 : 1, listings);
        Assert.Equal(rolledBack ? "Vulkan4" : first.Device, next.Device);
    }
}
