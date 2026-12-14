using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnownUmaReservationTests
{
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024 * MiB;
    private static GpuAdapterStatus Adapter(string name, uint vendor, long dedicated, long shared) => new()
    {
        Name = name, VendorId = vendor, DedicatedVideoMemoryBytes = dedicated, SharedSystemMemoryBytes = shared
    };

    private static GpuInventoryStatus Inventory(params GpuAdapterStatus[] adapters) =>
        new() { Available = true, Source = "dxgi", Adapters = adapters.ToList() };

    private static RuntimeManagerStatus VulkanOnly() => new()
    {
        RamTotalBytes = 32 * GiB,
        Backends = [new RuntimeBackendStatus { Backend = "text-vulkan", Installed = true }]
    };

    [Theory]
    [InlineData(512)]
    [InlineData(2048)]
    [InlineData(4096)]
    [InlineData(8192)]
    public void The_recognized_integrated_adapter_does_not_get_a_separate_budget_from_a_firmware_reservation(int reportedMib)
    {
        var integrated = Adapter("AMD Radeon(TM) 780M Graphics", 0x1002, reportedMib * MiB, 16 * GiB);
        var profile = RuntimeHardwareProfileResolver.Resolve(VulkanOnly(), Inventory(integrated));

        Assert.True(profile.UsesSharedSystemMemoryAsPrimary);
        Assert.Equal(0L, profile.DedicatedVideoMemoryBytes);
        Assert.Equal(16 * GiB, profile.SharedSystemMemoryLimitBytes);
        Assert.Equal(reportedMib * MiB, integrated.DedicatedVideoMemoryBytes);
    }

    [Theory]
    [InlineData("AMD Radeon RX 7600M XT", 0x1002u)]
    [InlineData("AMD Radeon Graphics", 0x1002u)]
    [InlineData("Intel Arc A750", 0x8086u)]
    [InlineData("Radeon 780M", 0x10DEu)]
    public void An_unknown_or_discrete_name_and_foreign_vendors_do_not_inherit_the_amd_classification(string name, uint vendor)
    {
        var adapter = Adapter(name, vendor, 6 * GiB, 16 * GiB);
        var profile = RuntimeHardwareProfileResolver.Resolve(VulkanOnly(), Inventory(adapter));

        Assert.False(profile.SharedMemoryPrimary);
        Assert.Equal(6 * GiB, profile.DedicatedVideoMemoryBytes);
    }

    [Fact]
    public void A_large_uma_reservation_does_not_outrank_an_independent_discrete_adapter()
    {
        var integrated = Adapter("AMD Radeon 780M", 0x1002, 8 * GiB, 16 * GiB);
        var discrete = Adapter("Intel Arc Fixture", 0x8086, 6 * GiB, 16 * GiB);
        var inventory = Inventory(integrated, discrete);
        var profile = RuntimeHardwareProfileResolver.Resolve(VulkanOnly(), inventory);
        Assert.Equal(discrete.Name, profile.AdapterName);
        Assert.Equal(6 * GiB, profile.DedicatedVideoMemoryBytes);
        Assert.Same(discrete, CorporateGpuBackendPolicy.PickAdapter(inventory));

        var selected = VulkanDeviceSelector.Select([
            new(0, integrated.Name, 8192, 7000), new(1, discrete.Name, 6144, 5000)
        ], inventory, requiredMib: 2048);
        Assert.Equal("Vulkan1", selected.Device);
        Assert.True(selected.Discrete);
    }

    [Fact]
    public void The_standard_launch_tier_does_not_promote_uma_but_retains_a_genuinely_dedicated_card()
    {
        var integrated = Adapter("AMD Radeon 780M", 0x1002, 16 * GiB, 16 * GiB);
        var discrete = Adapter("AMD Radeon RX Fixture", 0x1002, 16 * GiB, 16 * GiB);
        var umaTier = TextLaunchTierSelector.Select(Inventory(integrated), nvidiaSmiMib: 0);
        Assert.False(umaTier.HeavyGpu);
        Assert.Equal(0L, umaTier.VramMib);
        var dedicatedTier = TextLaunchTierSelector.Select(Inventory(integrated, discrete), nvidiaSmiMib: 0);
        Assert.True(dedicatedTier.HeavyGpu);
        Assert.Equal(16 * 1024L, dedicatedTier.VramMib);
    }

    [Theory]
    [InlineData(0, 1000, false)]
    [InlineData(2048, 1000, true)]
    [InlineData(2048, 1500, false)]
    public void Corporate_uma_offload_uses_only_the_reported_shared_aperture(int sharedMib, int estimateMib, bool fits)
    {
        var integrated = Adapter("AMD Radeon 780M", 0x1002, 8 * GiB, sharedMib * MiB);
        var ram = new SystemRamSnapshot(32UL * (ulong)GiB, 24UL * (ulong)GiB);
        Assert.Equal(fits, CorporateGpuBackendPolicy.PlanVulkan(ram, 80, 0, _ => estimateMib, integrated).Fits);
        Assert.True(CorporateGpuBackendPolicy.IsIntegrated(integrated));
    }

    [Fact]
    public void Exact_vulkan_listing_cannot_present_a_large_uma_reservation_as_discrete()
    {
        var integrated = Adapter("AMD Radeon 780M", 0x1002, 8 * GiB, 16 * GiB);
        var listing = new VulkanDeviceSelector.VulkanDevice(2, integrated.Name, 8192, 7000);
        var selected = VulkanDeviceSelector.SelectForPlannedAdapter(
            [listing], Inventory(integrated), integrated, 2048, null, _ => true);
        Assert.Equal("Vulkan2", selected.Device);
        Assert.False(selected.Discrete);
    }
}
