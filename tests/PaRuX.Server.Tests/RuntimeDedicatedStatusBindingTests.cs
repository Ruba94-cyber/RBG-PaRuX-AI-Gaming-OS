using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeDedicatedStatusBindingTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);
    private const long GiB = 1024L * 1024 * 1024;

    [Theory]
    [InlineData("amd", 0x1002u, "same")]
    [InlineData("intel", 0x8086u, "same")]
    [InlineData("amd", 0x1002u, "different-selection")]
    [InlineData("intel", 0x8086u, "same-model-replacement")]
    [InlineData("amd", 0x1002u, "contradictory-inventory")]
    [InlineData("intel", 0x8086u, "unconfirmed-inventory")]
    [InlineData("amd", 0x1002u, "expired")]
    [InlineData("intel", 0x8086u, "wrong-scalar")]
    [InlineData("amd", 0x1002u, "missing-witness")]
    [InlineData("intel", 0x8086u, "no-usage")]
    [InlineData("amd", 0x1002u, "implausible-usage")]
    [InlineData("amd", 0x1002u, "measured-zero")]
    public void The_hardware_snapshot_only_carries_status_metrics_from_its_exact_discrete_observation(
        string vendor, uint vendorId, string scenario)
    {
        const string name = "Fixture Discrete";
        var profile = new RuntimeHardwareProfile(true, true, "text-vulkan", vendor, name,
            16 * GiB, 0, 32 * GiB, false, "dxgi") { SelectedDxgiLuid = 11, SelectedDxgiDeviceId = 123 };
        GpuAdapterStatus Row(long luid) => new()
        { VendorId = vendorId, DeviceId = 123, Name = name, DedicatedVideoMemoryBytes = 16 * GiB, DxgiLuid = luid };
        var chosen = scenario == "different-selection"
            ? profile with { Vendor = "nvidia", Backend = "text-cuda" }
            : scenario == "same-model-replacement" ? profile with { SelectedDxgiLuid = 12 } : profile;
        var inventory = new GpuInventoryStatus
        {
            Available = scenario != "unconfirmed-inventory", Source = "dxgi",
            Adapters = scenario == "contradictory-inventory" ? [Row(11), Row(11)]
                : [Row(chosen.SelectedDxgiLuid!.Value)]
        };
        bool zero = scenario == "measured-zero";
        int observedFree = zero ? 0 : 4096;
        int? rootFree = scenario == "wrong-scalar" ? 5 : observedFree;
        RuntimeDedicatedVramUsage? rootUsage = scenario == "no-usage" ? null
            : new(scenario == "implausible-usage" ? 25000 : zero ? 0 : 1024, "windows-system-dedicated-usage");
        RuntimeSelectedDedicatedHeadroom? witness = scenario == "missing-witness" ? null
            : new(profile, zero ? 0 : 4 * GiB, scenario == "expired" ? Now.AddSeconds(-3) : Now);

        var metrics = RuntimeSelectedDedicatedHeadroom.BindStatus(witness, chosen, inventory, Now, rootFree, rootUsage);
        if (scenario is "same" or "no-usage" or "implausible-usage" or "measured-zero")
        {
            Assert.NotNull(metrics.DedicatedHeadroom);
            Assert.Equal(observedFree, metrics.FreeMib);
            Assert.Equal(scenario == "implausible-usage" ? null : rootUsage, metrics.Usage);
        }
        else
        {
            Assert.Null(metrics.DedicatedHeadroom);
            Assert.Null(metrics.FreeMib);
            Assert.Null(metrics.Usage);
        }
    }

    [Theory]
    [InlineData("Intel(R) UHD Graphics", 0x8086u, true)]
    [InlineData("Intel UHD Graphics 770", 0x8086u, true)]
    [InlineData("Intel(R) HD Graphics 620", 0x8086u, true)]
    [InlineData(" Intel(R) Iris(R) Xe Graphics ", 0x8086u, true)]
    [InlineData("Intel® Iris® Xe", 0x8086u, true)]
    [InlineData("Intel(R) Iris(R) Xe MAX Graphics", 0x8086u, false)]
    [InlineData("Intel(R) Arc(TM) A770 Graphics", 0x8086u, false)]
    [InlineData("Intel(R) Arc(TM) Graphics", 0x8086u, false)]
    [InlineData("Intel(R) UHD Graphics", 0x1002u, false)]
    public void Intel_integrated_labels_do_not_attest_a_separate_VRAM_pool_even_above_the_reserved_UMA_ceiling(
        string name, uint vendorId, bool shared)
    {
        var row = new GpuAdapterStatus
        {
            VendorId = vendorId, DeviceId = 123, Name = name, DedicatedVideoMemoryBytes = 4 * GiB,
            SharedSystemMemoryBytes = 12 * GiB, DxgiLuid = 11
        };
        var profile = new RuntimeHardwareProfile(true, true, "text-vulkan",
            vendorId == 0x8086u ? "intel" : "amd", name, 4 * GiB, 0, 32 * GiB, false, "dxgi")
            { SelectedDxgiLuid = 11, SelectedDxgiDeviceId = 123 };
        var inventory = new GpuInventoryStatus { Available = true, Source = "dxgi", Adapters = [row] };
        var usage = new RuntimeDedicatedVramUsage(1024, "windows-system-dedicated-usage");
        var observation = new RuntimeSelectedDedicatedHeadroom(profile, 2 * GiB, Now);

        Assert.Equal(shared, GpuMemoryTopology.IsSharedMemoryPrimary(row));
        var metrics = RuntimeSelectedDedicatedHeadroom.BindStatus(observation, profile, inventory, Now, 2048, usage);
        Assert.Equal(shared, metrics.DedicatedHeadroom is null);
        Assert.Equal(shared ? (int?)null : 2048, metrics.FreeMib);
        Assert.Equal(shared ? null : usage, metrics.Usage);
        Assert.Equal(4 * GiB, row.DedicatedVideoMemoryBytes); // Raw DXGI inventory is unchanged.
    }

    [Fact]
    public void Independent_nvidia_telemetry_keeps_its_existing_wire_values()
    {
        var usage = new RuntimeDedicatedVramUsage(512, "nvidia-device-telemetry");
        var metrics = RuntimeSelectedDedicatedHeadroom.BindStatus(null,
            default, new GpuInventoryStatus(), Now, 8000, usage);
        Assert.Null(metrics.DedicatedHeadroom);
        Assert.Equal(8000, metrics.FreeMib);
        Assert.Same(usage, metrics.Usage);
    }
}
