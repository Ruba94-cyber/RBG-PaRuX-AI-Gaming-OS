using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VulkanDedicatedPlanningObservationTests
{
    private const long Mib = 1024L * 1024;
    private static readonly DateTime ReceiptTime = new(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc);
    private static readonly VulkanDeviceSelector.VulkanDevice[] Vulkan =
        [new(0, "AMD Radeon RX 7900", 16384, 100), new(1, "Intel Arc A750", 8192, 6000)];
    private static GpuInventoryStatus Inventory(long intelLuid = 202, string intelName = "Intel Arc A750") => new()
    {
        Available = true, Source = "dxgi",
        Adapters =
        [
            new() { Index = 0, Name = "AMD Radeon RX 7900", VendorId = 0x1002, DeviceId = 42, DxgiLuid = 101,
                DedicatedVideoMemoryBytes = 16384 * Mib, SharedSystemMemoryBytes = 8192 * Mib },
            new() { Index = 1, Name = intelName, VendorId = 0x8086, DeviceId = 43, DxgiLuid = intelLuid,
                DedicatedVideoMemoryBytes = 8192 * Mib, SharedSystemMemoryBytes = 8192 * Mib }
        ]
    };

    [Theory]
    [InlineData(0L)]
    [InlineData(6200L)]
    public async Task Selected_smaller_card_gets_only_its_observed_live_budget_and_measured_zero(long freeMib)
    {
        var proof = Assert.IsType<VulkanDedicatedPlanningObservation>(
            VulkanDedicatedPlanningObservation.Capture(Inventory(), Vulkan, "Vulkan1", ReceiptTime));
        long used = (8192L - freeMib) * Mib;
        var telemetry = new SyntheticTelemetry(new(ReceiptTime, [],
        [
            new(0x1002, 42, "AMD Radeon RX 7900", 16384L * Mib, 16384L * Mib, 0, ReceiptTime, 101, 0),
            new(0x8086, 43, "Intel Arc A750", 8192L * Mib, 8192L * Mib, 0, ReceiptTime, 202, used)
        ]));
        var admitted = await proof.ResolveAsync(() => Inventory(), telemetry, () => ReceiptTime, CancellationToken.None);
        Assert.NotNull(admitted);
        Assert.Equal(202L, admitted.Value.Hardware.SelectedDxgiLuid);
        Assert.Equal(8192L * Mib, admitted.Value.Hardware.DedicatedVideoMemoryBytes);
        Assert.Equal(freeMib * Mib, admitted.Value.FreeBytes);
        Assert.Equal(1, telemetry.Refreshes);
    }

    [Theory]
    [InlineData("intel", "started-earlier", false)]
    [InlineData("intel", "snapshot-earlier", false)]
    [InlineData("intel", "row-after-snapshot", false)]
    [InlineData("intel", "at-start", true)]
    [InlineData("amd", "started-earlier", false)]
    [InlineData("amd", "row-after-snapshot", false)]
    [InlineData("amd", "fresh", true)]
    [InlineData("nvidia", "started-earlier", false)]
    [InlineData("nvidia", "row-timezone-unknown", false)]
    [InlineData("nvidia", "snapshot-timezone-unknown", false)]
    [InlineData("nvidia", "row-after-snapshot", false)]
    [InlineData("nvidia", "fresh", true)]
    public async Task Fresh_Vulkan_planning_only_credits_the_selected_row_from_this_budget_capture(
        string vendor, string scenario, bool known)
    {
        const string nvidiaName = "NVIDIA GeForce RTX 5080";
        GpuInventoryStatus inventory = Inventory();
        VulkanDeviceSelector.VulkanDevice[] devices = Vulkan.ToArray();
        int slot = vendor == "intel" ? 1 : 0;
        if (vendor == "nvidia")
        {
            inventory.Adapters[slot].VendorId = 0x10DE;
            inventory.Adapters[slot].Name = nvidiaName;
            devices[slot] = devices[slot] with { Name = nvidiaName };
        }
        GpuAdapterStatus chosen = inventory.Adapters[slot];
        var proof = Assert.IsType<VulkanDedicatedPlanningObservation>(
            VulkanDedicatedPlanningObservation.Capture(inventory, devices, devices[slot].Id, ReceiptTime));

        DateTime start = ReceiptTime.AddMilliseconds(120);
        DateTime assembled = start.AddMilliseconds(100);
        DateTime sampled = scenario switch
        {
            "started-earlier" => start.AddTicks(-1),
            "row-after-snapshot" => assembled.AddTicks(1),
            "at-start" => start,
            "row-timezone-unknown" => DateTime.SpecifyKind(start, DateTimeKind.Unspecified),
            _ => start.AddMilliseconds(25)
        };
        if (scenario == "snapshot-earlier") assembled = start.AddTicks(-1);
        if (scenario == "snapshot-timezone-unknown") assembled = DateTime.SpecifyKind(assembled, DateTimeKind.Local);

        GpuPerformanceTelemetrySnapshot snapshot = vendor == "nvidia"
            ? new(assembled,
                [new() { Name = chosen.Name, MemoryTotalMib = 16384, MemoryFreeMib = 4096, SampledUtc = sampled }])
            : new(assembled, [], [new(chosen.VendorId, chosen.DeviceId, chosen.Name,
                chosen.DedicatedVideoMemoryBytes, chosen.DedicatedVideoMemoryBytes, 0, sampled,
                chosen.DxgiLuid!.Value, chosen.DedicatedVideoMemoryBytes - 4096 * Mib)]);
        var telemetry = new SyntheticTelemetry(snapshot);
        int reads = 0;
        var admitted = await proof.ResolveAsync(() => inventory, telemetry,
            () => ++reads == 1 ? start : start.AddMilliseconds(150), CancellationToken.None);

        Assert.Equal(known, admitted.HasValue);
        if (known) Assert.Equal(4096 * Mib, admitted!.Value.FreeBytes);
        Assert.Equal(1, telemetry.Refreshes);
    }

    [Fact]
    public async Task Matching_a_sibling_does_not_make_an_unmeasured_selected_adapter_available()
    {
        var proof = Assert.IsType<VulkanDedicatedPlanningObservation>(
            VulkanDedicatedPlanningObservation.Capture(Inventory(), Vulkan, "Vulkan1", ReceiptTime));
        var telemetry = new SyntheticTelemetry(new(ReceiptTime, [],
            [new(0x1002, 42, "AMD Radeon RX 7900", 16384L * Mib, 16384L * Mib, 0, ReceiptTime, 101, 0)]));
        Assert.Null(await proof.ResolveAsync(() => Inventory(), telemetry, () => ReceiptTime, CancellationToken.None));
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("new-sibling")]
    [InlineData("retired-listing")]
    public async Task Topology_or_listing_replacement_during_the_probe_cannot_inherit_credit(string defect)
    {
        var proof = Assert.IsType<VulkanDedicatedPlanningObservation>(
            VulkanDedicatedPlanningObservation.Capture(Inventory(), Vulkan, "Vulkan1", ReceiptTime));
        int calls = 0;
        var telemetry = new SyntheticTelemetry(new(ReceiptTime, [],
            [new(0x8086, 43, "Intel Arc A750", 8192L * Mib, 8192L * Mib, 0, ReceiptTime, 202, 0)]));
        var selection = await proof.ResolveAsync(
            () =>
            {
                if (++calls == 1) return Inventory();
                if (defect == "replace") return Inventory(intelLuid: 303);
                var current = Inventory();
                if (defect == "new-sibling") current.Adapters.Add(new() { Index = 2, DxgiLuid = 404, Name = "Graphics" });
                return current;
            },
            telemetry, () => calls > 1 && defect == "retired-listing" ? ReceiptTime.AddSeconds(3) : ReceiptTime, CancellationToken.None);
        Assert.Null(selection);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("luid-absent")]
    [InlineData("reused-luid")]
    [InlineData("ambiguous-label")]
    [InlineData("alias")]
    [InlineData("wrong-capacity")]
    [InlineData("wrong-selected-ordinal")]
    [InlineData("unavailable-topology")]
    [InlineData("uma-reservation")]
    public void Ambiguous_or_shared_hardware_cannot_supply_dedicated_capacity(string defect)
    {
        var inventory = Inventory();
        var devices = Vulkan.ToArray();
        string selected = "Vulkan1";
        switch (defect)
        {
            case "luid-absent": inventory = Inventory(intelLuid: 0); break;
            case "reused-luid": inventory = Inventory(intelLuid: 101); break;
            case "ambiguous-label": inventory.Adapters[0].Name = "Intel Arc A750"; break;
            case "alias": devices[1] = devices[1] with { Name = "Arc A750" }; break;
            case "wrong-capacity": devices[1] = devices[1] with { TotalMib = 16384 }; break;
            case "wrong-selected-ordinal": selected = "Vulkan2"; break;
            case "unavailable-topology": inventory.Available = false; break;
            case "uma-reservation":
                inventory = Inventory(intelName: "Intel Iris Xe Graphics");
                devices[1] = devices[1] with { Name = "Intel Iris Xe Graphics" };
                break;
        }
        Assert.Null(VulkanDedicatedPlanningObservation.Capture(inventory, devices, selected, ReceiptTime));
    }

    [Fact]
    public void Runtime_optimizer_only_requests_live_vulkan_planning_for_a_fresh_witness()
    {
        string selector = Read("VulkanDeviceSelector.cs");
        int probe = selector.IndexOf("freshStarted = DateTime.UtcNow;", StringComparison.Ordinal);
        int validated = selector.IndexOf("if (succeeded && TryParseCompleteListing(output,", probe, StringComparison.Ordinal);
        int capture = selector.IndexOf("VulkanDedicatedPlanningObservation.Capture(", validated, StringComparison.Ordinal);
        Assert.True(probe >= 0 && validated > probe && capture > validated);
        string optimizer = Read("RuntimeLaunchOptimizer.cs");
        int standard = optimizer.IndexOf("if (!hasCuda)", StringComparison.Ordinal);
        int cuda = optimizer.IndexOf("List<GpuPerformanceTelemetryDto> cuda", standard, StringComparison.Ordinal);
        Assert.Contains("deviceChoice.DedicatedPlanningObservation is { } observation", optimizer[standard..cuda]);
        Assert.DoesNotContain("WithReclaimable(", optimizer[standard..cuda]);
        Assert.Contains("hardware = actual.Hardware with { SystemRamBytes = totalRam };", optimizer);
    }

    private static string Read(string name)
    {
        string relative = Path.Combine("src", "PaRuX.Server", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }

    private sealed class SyntheticTelemetry(GpuPerformanceTelemetrySnapshot sample) : IGpuPerformanceTelemetrySnapshotProvider
    {
        public int Refreshes { get; private set; }
        public void Invalidate() => Refreshes++;
        public Task<GpuPerformanceTelemetrySnapshot?> GetSnapshotAsync(CancellationToken ct) => Task.FromResult<GpuPerformanceTelemetrySnapshot?>(sample);
        public Task<GpuPerformanceTelemetrySnapshot?> GetLatestForResourceGuardAsync(CancellationToken ct) => throw new InvalidOperationException();
    }
}
