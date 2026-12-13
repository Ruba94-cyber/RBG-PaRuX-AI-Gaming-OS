using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VulkanDeviceIdentityRankingTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Exact_amd_labels_win_regardless_of_adapter_and_vulkan_listing_order(bool reverseInventory, bool reverseListing)
    {
        const uint amd = 0x1002;
        var small = Adapter(0, "AMD Radeon(TM) RX 7600", amd, 8);
        var large = Adapter(1, "AMD Radeon(TM) RX 7600 XT", amd, 16);
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(0, "AMD Radeon RX 7600 XT", 16384, 10000),
            new(1, "AMD Radeon RX 7600", 8192, 7000)
        ];
        if (reverseListing) Array.Reverse(listed);
        var result = VulkanDeviceSelector.Select(listed,
            reverseInventory ? Inventory(large, small) : Inventory(small, large), requiredMib: 6000);
        Assert.Equal("Vulkan0", result.Device);
        Assert.True(result.Discrete);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Equal_intel_labels_need_the_exact_observed_dedicated_mib(bool reverseInventory, bool reverseListing)
    {
        const uint intel = 0x8086;
        var small = Adapter(0, "Intel(R) Arc A770 Graphics", intel, 8);
        var large = Adapter(1, "Intel(R) Arc A770 Graphics", intel, 16);
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(4, "Intel Arc A770 Graphics", 16384, 11000),
            new(8, "Intel Arc A770 Graphics", 8192, 7000)
        ];
        if (reverseListing) Array.Reverse(listed);
        var result = VulkanDeviceSelector.Select(listed,
            reverseInventory ? Inventory(large, small) : Inventory(small, large), requiredMib: 6000);
        Assert.Equal("Vulkan4", result.Device);
        Assert.True(result.Discrete);
    }

    [Theory]
    [InlineData(8192)] // Both rows are compatible with the same two known adapters.
    [InlineData(8180)] // Nearby capacity does not corroborate an otherwise ambiguous match.
    [InlineData(0)] // An omitted or unknown capacity does not establish a match.
    public void Indistinguishable_adapters_remain_unconfirmed(int totalMib)
    {
        var inv = Inventory(Adapter(0, "Intel Arc A770", 0x8086, 8), Adapter(1, "Intel Arc A770", 0x8086, 8));
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(0, "Intel Arc A770", totalMib, totalMib > 0 ? 4000 : -1),
            new(1, "Intel Arc A770", totalMib, totalMib > 0 ? 5000 : -1)
        ];
        var result = VulkanDeviceSelector.Select(listed, inv);
        Assert.Equal(totalMib > 0 ? "Vulkan1" : "Vulkan0", result.Device);
        Assert.False(result.Discrete);
        Assert.Contains("adapter memory class unconfirmed", result.Reason);
    }

    [Fact]
    public void Conflicting_vendor_labels_are_not_paired_by_equal_capacity()
    {
        var inv = Inventory(Adapter(0, "AMD Radeon RX 7600", 0x1002, 8));
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(0, "Intel Arc A580", 8192, 7000),
            new(1, "Graphics Device", 10000, 8500)
        ];
        var result = VulkanDeviceSelector.Select(listed, inv);
        Assert.Equal("Vulkan1", result.Device);
        Assert.False(result.Discrete);
        Assert.Contains("adapter memory class unconfirmed", result.Reason);
    }

    [Fact]
    public void An_exact_label_without_a_memory_observation_does_not_certify_an_integrated_class()
    {
        var inv = Inventory(Adapter(0, "AMD Radeon RX 7600", 0x1002, 0));
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(0, "AMD Radeon RX 7600", 8192, 7000),
            new(1, "Other Graphics", 4096, 3000)
        ];
        var result = VulkanDeviceSelector.Select(listed, inv);
        Assert.Equal("Vulkan0", result.Device);
        Assert.False(result.Discrete);
        Assert.Contains("adapter memory class unconfirmed", result.Reason);
    }

    [Fact]
    public void A_generic_name_shared_by_two_known_vendors_cannot_borrow_a_vendor_by_size()
    {
        var inv = Inventory(Adapter(0, "Graphics Device", 0x1002, 8), Adapter(1, "Graphics Device", 0x8086, 16));
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(0, "Graphics Device", 8192, 7000),
            new(1, "Graphics Device", 16384, 15000)
        ];
        var result = VulkanDeviceSelector.Select(listed, inv);
        Assert.Equal("Vulkan1", result.Device);
        Assert.False(result.Discrete);
        Assert.Contains("adapter memory class unconfirmed", result.Reason);
    }

    [Theory]
    [InlineData(16384, 8192)] // A distinct shared aperture is not proof of the other row's dedicated pool.
    [InlineData(8192, 8180)] // Shared memory can even equal the other card's dedicated DXGI figure.
    public void An_equal_label_group_with_a_shared_aperture_cannot_be_classified_by_capacity(int sharedMib, int discreteMib)
    {
        const uint amd = 0x1002;
        var uma = Adapter(0, "AMD Radeon Graphics", amd, 2);
        uma.SharedSystemMemoryBytes = (long)sharedMib * 1024 * 1024;
        var discrete = Adapter(1, "AMD Radeon Graphics", amd, 8);
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(0, "AMD Radeon Graphics", sharedMib, sharedMib - 100),
            new(1, "AMD Radeon Graphics", discreteMib, 7200)
        ];
        var result = VulkanDeviceSelector.Select(listed, Inventory(discrete, uma));
        Assert.Equal("Vulkan0", result.Device);
        Assert.False(result.Discrete);
        Assert.Contains("adapter memory class unconfirmed", result.Reason);
    }

    [Fact]
    public void A_verified_egpu_stays_ahead_of_ambiguous_similar_labels()
    {
        const uint amd = 0x1002, intel = 0x8086;
        var inv = Inventory(Adapter(0, "AMD Radeon RX 7600 XT", amd, 16),
            Adapter(1, "AMD Radeon RX 7600", amd, 8), Adapter(2, "Intel Arc B580", intel, 12));
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(0, "AMD Radeon RX", 16384, 13000),
            new(5, "Intel Arc B580", 12288, 11000)
        ];
        var result = VulkanDeviceSelector.Select(listed, inv, requiredMib: 8000);
        Assert.Equal("Vulkan5", result.Device);
        Assert.True(result.Discrete);
    }

    [Fact]
    public void A_unique_partial_label_still_resolves_an_unambiguous_driver_alias()
    {
        var inv = Inventory(Adapter(0, "AMD Radeon RX 7900 XTX", 0x1002, 24),
            Adapter(1, "Intel UHD Graphics", 0x8086, 1));
        VulkanDeviceSelector.VulkanDevice[] listed =
        [
            new(0, "Intel UHD Graphics", 16000, 15000),
            new(6, "AMD Radeon RX 7900 XTX display device", 24000, 22000)
        ];
        var result = VulkanDeviceSelector.Select(listed, inv);
        Assert.Equal("Vulkan6", result.Device);
        Assert.True(result.Discrete);
    }

    private static GpuInventoryStatus Inventory(params GpuAdapterStatus[] adapters) =>
        new() { Available = true, Adapters = adapters.ToList() };

    private static GpuAdapterStatus Adapter(int index, string name, uint vendor, long dedicatedGiB) =>
        new() { Index = index, Name = name, VendorId = vendor, DedicatedVideoMemoryBytes = dedicatedGiB << 30 };
}
