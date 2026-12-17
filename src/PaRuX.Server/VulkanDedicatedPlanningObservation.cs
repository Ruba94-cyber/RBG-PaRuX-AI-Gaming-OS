using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One selected ordinal joined conservatively to the exact observed Windows topology.
/// This is planning evidence, not proof of what a subsequently started runtime opens.</summary>
internal sealed class VulkanDedicatedPlanningObservation
{
    private sealed record Adapter(int Index, long? Luid, uint Vendor, uint Device, string Name,
        long Dedicated, long DedicatedSystem, long Shared, bool Software, string? Driver);

    private readonly Adapter[] _topology;
    private readonly Adapter _selected;
    private readonly DateTime _listingStartedUtc;
    private const long Mib = 1024L * 1024;

    private VulkanDedicatedPlanningObservation(Adapter[] topology, Adapter selected, DateTime listingStartedUtc)
    {
        _topology = topology;
        _selected = selected;
        _listingStartedUtc = listingStartedUtc;
    }

    // Only call for a newly captured, complete Vulkan listing. Cached and explicit
    // selections keep their existing launch choices, but do not grant budget credit.
    internal static VulkanDedicatedPlanningObservation? Capture(GpuInventoryStatus? inventory,
        IReadOnlyList<VulkanDeviceSelector.VulkanDevice> devices, string? selectedDevice, DateTime listingStartedUtc)
    {
        Adapter[]? topology = Freeze(inventory);
        if (topology is null || listingStartedUtc.Kind != DateTimeKind.Utc
            || selectedDevice is null || devices.Count is < 1 or > DxgiAdapterSnapshot.MaximumAdapters) return null;
        var chosen = devices.Where(x => x.Id == selectedDevice).Take(2).ToArray();
        if (chosen is not [var device]) return null;
        string label = VulkanDeviceSelector.Plain(device.Name);
        if (label.Length == 0 || device.TotalMib <= 0
            || devices.Count(x => VulkanDeviceSelector.Plain(x.Name) == label) != 1) return null;
        var matches = topology.Where(x => !x.Software && VulkanDeviceSelector.Plain(x.Name) == label).Take(2).ToArray();
        if (matches is not [var row] || row.Luid is null or 0
            || topology.Count(x => x.Luid == row.Luid) != 1
            || row.Device == 0 || row.Dedicated / Mib != device.TotalMib) return null;
        GpuAdapterStatus chosenRow = inventory!.Adapters.Single(x => x.DxgiLuid == row.Luid);
        if (row.Vendor == GpuInventoryService.NvidiaVendorId ? row.Dedicated <= 0
            : !GpuMemoryTopology.IsNonNvidiaDiscreteMemoryTarget(chosenRow)) return null;
        return new(topology, row, listingStartedUtc);
    }

    internal RuntimeHardwareProfile? Match(GpuInventoryStatus? current, DateTime utcNow)
    {
        if (utcNow.Kind != DateTimeKind.Utc || utcNow < _listingStartedUtc
            || utcNow - _listingStartedUtc > CachedGpuPerformanceTelemetrySnapshotProvider.MaximumSampleAge
            || Freeze(current) is not { } latest || !_topology.SequenceEqual(latest)) return null;
        GpuAdapterStatus selected = current!.Adapters.Single(x => x.DxgiLuid == _selected.Luid);
        return RuntimeHardwareProfileResolver.ResolveForDedicatedVramStatus(
            new RuntimeManagerStatus { Backends = { new RuntimeBackendStatus { Backend = "text-vulkan", Installed = true } } },
            new GpuInventoryStatus { Available = true, Source = "dxgi", Adapters = [selected] }, systemRamBytes: 0);
    }

    internal async Task<(RuntimeHardwareProfile Hardware, long FreeBytes)?> ResolveAsync(
        Func<GpuInventoryStatus> inventory, IGpuPerformanceTelemetrySnapshotProvider telemetry,
        Func<DateTime> utcNow, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        GpuInventoryStatus beforeBudget = inventory();
        DateTime budgetStartedUtc = utcNow();
        if (Match(beforeBudget, budgetStartedUtc) is null) return null;
        telemetry.Invalidate();
        GpuPerformanceTelemetrySnapshot? snapshot = await telemetry.GetSnapshotAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        GpuInventoryStatus current = inventory();
        DateTime observed = utcNow();
        if (Match(current, observed) is not { } hardware) return null;
        // Cache invalidation requests a new capture, but does not itself
        // prove when the selected hardware row was actually observed.
        long? free = RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(
            hardware, snapshot, observed, out _, out _, admittedSampleNotBeforeUtc: budgetStartedUtc);
        return free.HasValue ? (hardware, free.Value) : null;
    }

    private static Adapter[]? Freeze(GpuInventoryStatus? inventory)
    {
        if (inventory is not { Available: true, Error: null, Source: "dxgi" }
            || inventory.Adapters.Count is < 1 or > DxgiAdapterSnapshot.MaximumAdapters) return null;
        return inventory.Adapters.Select(x => new Adapter(x.Index, x.DxgiLuid, x.VendorId, x.DeviceId,
            x.Name, x.DedicatedVideoMemoryBytes, x.DedicatedSystemMemoryBytes, x.SharedSystemMemoryBytes, x.IsSoftware,
            x.DriverVersion)).ToArray();
    }
}
