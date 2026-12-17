using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeDedicatedStatusBindingTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);
    private const long GiB = 1024L * 1024 * 1024;

    [Theory]
    [InlineData("amd", 0x1002u, true, false)]
    [InlineData("intel", 0x8086u, false, false)]
    [InlineData("amd", 0x1002u, true, true)]
    [InlineData("intel", 0x8086u, false, true)]
    public void Cached_exact_observation_is_not_renewed_at_status_reprojection(
        string vendor, uint vendorId, bool olderRow, bool usageOnly)
    {
        const string name = "Fixture Discrete";
        var profile = new RuntimeHardwareProfile(true, true, "text-vulkan", vendor, name,
            16 * GiB, 0, 32 * GiB, false, "dxgi") { SelectedDxgiLuid = 11, SelectedDxgiDeviceId = 123 };
        var inventory = new GpuInventoryStatus
        {
            Available = true, Source = "dxgi",
            Adapters = [new GpuAdapterStatus
            { VendorId = vendorId, DeviceId = 123, Name = name, DedicatedVideoMemoryBytes = 16 * GiB, DxgiLuid = 11 }]
        };
        DateTime oldest = Now.AddMilliseconds(-1900);
        var adapter = new GpuAdapterMemorySample(vendorId, 123, name, 16 * GiB, usageOnly ? 0 : 8 * GiB,
            GiB, olderRow ? oldest : Now.AddMilliseconds(-500), 11, 8 * GiB);
        var snapshot = new GpuPerformanceTelemetrySnapshot(
            olderRow ? Now.AddMilliseconds(-500) : oldest, [], [adapter]);
        long? free = RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(profile, snapshot, Now,
            out long? used, out DateTime? observedUtc);
        Assert.Equal(usageOnly ? null : 0L, free);
        Assert.Equal(8 * GiB, used);
        Assert.Equal(oldest, observedUtc);
        var witness = Assert.IsType<RuntimeSelectedDedicatedHeadroom>(
            RuntimeSelectedDedicatedHeadroom.FromMetrics(profile, free, used, observedUtc));
        var rootUsage = new RuntimeDedicatedVramUsage(8192, "windows-system-dedicated-usage");
        var atLimit = RuntimeSelectedDedicatedHeadroom.BindStatus(witness, profile, inventory,
            Now.AddMilliseconds(100), usageOnly ? null : 0, rootUsage);
        Assert.Equal(usageOnly ? null : new RuntimeDedicatedVramHeadroom(0, oldest), atLimit.DedicatedHeadroom);
        Assert.Equal(rootUsage, atLimit.Usage);

        long? laterFree = RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(profile, snapshot,
            Now.AddMilliseconds(50), out long? laterUsed, out DateTime? laterObservation);
        Assert.Equal(free, laterFree);
        Assert.Equal(used, laterUsed);
        Assert.Equal(witness, RuntimeSelectedDedicatedHeadroom.FromMetrics(profile, laterFree, laterUsed, laterObservation));

        var expired = RuntimeSelectedDedicatedHeadroom.BindStatus(witness, profile, inventory,
            Now.AddMilliseconds(100).AddTicks(1), usageOnly ? null : 0, rootUsage);
        Assert.Null(expired.DedicatedHeadroom);
        Assert.Null(expired.FreeMib);
        Assert.Null(expired.Usage);
    }

    [Theory]
    [InlineData("row")]
    [InlineData("snapshot")]
    [InlineData("clock")]
    public void Non_utc_dxgi_observation_cannot_supply_a_live_witness(string source)
    {
        const string name = "Fixture Discrete";
        DateTime bad = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified);
        var profile = new RuntimeHardwareProfile(true, true, "text-vulkan", "amd", name,
            16 * GiB, 0, 32 * GiB, false, "dxgi") { SelectedDxgiLuid = 11, SelectedDxgiDeviceId = 123 };
        var sample = new GpuAdapterMemorySample(0x1002, 123, name, 16 * GiB, 10 * GiB, GiB,
            source == "row" ? bad : Now, 11, 2 * GiB);
        var snapshot = new GpuPerformanceTelemetrySnapshot(source == "snapshot" ? bad : Now, [], [sample]);
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(
            profile, snapshot, source == "clock" ? bad : Now, out long? used, out DateTime? observedUtc));
        Assert.Null(used);
        Assert.Null(observedUtc);
    }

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
            : new RuntimeSelectedDedicatedHeadroom(profile, zero ? 0 : 4 * GiB, scenario == "expired" ? Now.AddSeconds(-3) : Now)
            { SystemDedicatedUsageBytes = rootUsage is null ? null : zero ? 0 : GiB };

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
        var observation = new RuntimeSelectedDedicatedHeadroom(profile, 2 * GiB, Now) { SystemDedicatedUsageBytes = GiB };

        Assert.Equal(shared, GpuMemoryTopology.IsSharedMemoryPrimary(row));
        var metrics = RuntimeSelectedDedicatedHeadroom.BindStatus(observation, profile, inventory, Now, 2048, usage);
        Assert.Equal(shared, metrics.DedicatedHeadroom is null);
        Assert.Equal(shared ? (int?)null : 2048, metrics.FreeMib);
        Assert.Equal(shared ? null : usage, metrics.Usage);
        Assert.Equal(4 * GiB, row.DedicatedVideoMemoryBytes); // Raw DXGI inventory is unchanged.
    }

    [Theory]
    [InlineData("amd", 0x1002u, "valid", true)]
    [InlineData("intel", 0x8086u, "zero-usage", true)]
    [InlineData("amd", 0x1002u, "different-adapter", false)]
    [InlineData("intel", 0x8086u, "duplicate-adapter", false)]
    [InlineData("amd", 0x1002u, "unknown-usage", false)]
    [InlineData("intel", 0x8086u, "changed-usage", false)]
    [InlineData("amd", 0x1002u, "stale", false)]
    public void Status_can_carry_verified_usage_without_implying_free_headroom(
        string vendor, uint vendorId, string situation, bool exposesUsage)
    {
        var adapter = new GpuAdapterStatus
        {
            DxgiLuid = 11, DeviceId = 77, VendorId = vendorId, Name = "Fixture Discrete", DedicatedVideoMemoryBytes = 16 * GiB
        };
        var selected = new RuntimeHardwareProfile(true, true, "text-vulkan", vendor, adapter.Name,
            adapter.DedicatedVideoMemoryBytes, 0, 32 * GiB, false, "dxgi")
            { SelectedDxgiLuid = 11, SelectedDxgiDeviceId = 77 };
        var inventory = new GpuInventoryStatus
        { Available = true, Source = "dxgi", Adapters = situation == "duplicate-adapter" ? [adapter, adapter] : [adapter] };
        var witness = new RuntimeSelectedDedicatedHeadroom(
            situation == "different-adapter" ? selected with { SelectedDxgiLuid = 12 } : selected,
            null, situation == "stale" ? Now.AddSeconds(-3) : Now)
        {
            SystemDedicatedUsageBytes = situation switch { "zero-usage" => 0, "unknown-usage" => null, _ => 3 * GiB }
        };
        var statusUsage = new RuntimeDedicatedVramUsage(situation switch
        { "zero-usage" => 0, "changed-usage" => 1024, _ => 3072 }, "windows-system-dedicated-usage");

        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(witness, selected, inventory, Now));
        var status = RuntimeSelectedDedicatedHeadroom.BindStatus(witness, selected, inventory, Now, null, statusUsage);
        Assert.Null(status.FreeMib);
        Assert.Null(status.DedicatedHeadroom);
        Assert.Equal(exposesUsage ? statusUsage : null, status.Usage);
    }

    [Theory]
    [InlineData("windows-system-dedicated-usage", true, 0)]
    [InlineData("windows-system-dedicated-usage", false, null)]
    [InlineData("nvidia-device-telemetry", false, 4096)]
    public void Nested_legacy_usage_cannot_revive_a_retired_Windows_sample(
        string originalSource, bool admitted, int? expectedMib)
    {
        var old = new RuntimeTextLoadReport
        { VramUsedMib = 4096, VramUsedSource = originalSource, TotalModelLayers = 30 };
        RuntimeDedicatedVramUsage? usage = admitted ? new(0, originalSource) : null;
        var shaped = RuntimeSelectedDedicatedHeadroom.BindNestedUsage(old, new(null, null, usage));
        Assert.Same(old, shaped);
        Assert.Equal(expectedMib, shaped!.VramUsedMib);
        Assert.Equal(expectedMib is not null ? originalSource : null, shaped.VramUsedSource);
        Assert.Equal(30, shaped.TotalModelLayers);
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
