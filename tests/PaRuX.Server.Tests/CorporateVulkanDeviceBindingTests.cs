using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateVulkanDeviceBindingTests
{
    [Theory]
    [InlineData("matched", true)]
    [InlineData("other-device-only", false)]
    [InlineData("same-card-names-in-windows", false)]
    [InlineData("same-card-names-in-vulkan", false)]
    [InlineData("repeated-vulkan-index", false)]
    [InlineData("unknown-free-memory", false)]
    [InlineData("insufficient-free-memory", false)]
    [InlineData("other-device-requested", false)]
    [InlineData("planned-device-requested", true)]
    public void Full_offload_cannot_use_another_or_unmeasured_adapter(string scenario, bool allowed)
    {
        GpuAdapterStatus planned = new() { Name = "AMD Radeon(TM) 780M Graphics" };
        GpuAdapterStatus other = new() { Name = "Other GPU" };
        GpuInventoryStatus inventory = new() { Available = true, Adapters = [planned, other] };
        var card = new VulkanDeviceSelector.VulkanDevice(2, "AMD Radeon 780M Graphics", 4096, 2048);
        var alternate = new VulkanDeviceSelector.VulkanDevice(0, "Other GPU", 12000, 11000);
        IReadOnlyList<VulkanDeviceSelector.VulkanDevice> listed = [card, alternate];
        if (scenario == "other-device-only") listed = [alternate];
        if (scenario == "same-card-names-in-windows")
            inventory.Adapters.Add(new() { Name = "AMD Radeon 780M Graphics" });
        if (scenario == "same-card-names-in-vulkan") listed = [card, card with { Index = 1 }];
        if (scenario == "repeated-vulkan-index") listed = [card, alternate with { Index = 2 }];
        if (scenario == "unknown-free-memory") listed = [card with { FreeMib = -1 }, alternate];
        if (scenario == "insufficient-free-memory") listed = [card with { FreeMib = 2047 }, alternate];
        string? explicitDevice = scenario switch
        {
            "other-device-requested" => "Vulkan0",
            "planned-device-requested" => "Vulkan2",
            _ => null
        };

        var choice = VulkanDeviceSelector.SelectForPlannedAdapter(listed, inventory, planned, 2048, explicitDevice, null);
        Assert.Equal(!allowed, choice.CpuFallback);
        Assert.Equal(allowed ? "Vulkan2" : null, choice.Device);
    }
}
