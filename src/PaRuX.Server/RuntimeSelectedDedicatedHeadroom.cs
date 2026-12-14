using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Process-local custody for the already validated status sample. No adapter identifier is serialized.</summary>
internal sealed record RuntimeSelectedDedicatedHeadroom(RuntimeHardwareProfile Sampled, long RemainingBudgetBytes, DateTime StatusCheckedUtc)
{
    internal static RuntimeDedicatedVramHeadroom? Bind(RuntimeSelectedDedicatedHeadroom? sample,
        RuntimeHardwareProfile selected, GpuInventoryStatus inventory, DateTime nowUtc)
    {
        if (sample is null || inventory is not { Available: true, Source: "dxgi", Error: null }
            || !CanBind(sample.Sampled) || !CanBind(selected)
            || sample.Sampled.Vendor != selected.Vendor || sample.Sampled.Backend != selected.Backend
            || sample.Sampled.SelectedDxgiLuid != selected.SelectedDxgiLuid
            || sample.Sampled.SelectedDxgiDeviceId != selected.SelectedDxgiDeviceId
            || sample.Sampled.DedicatedVideoMemoryBytes != selected.DedicatedVideoMemoryBytes
            || !SameName(sample.Sampled.AdapterName, selected.AdapterName)
            || sample.RemainingBudgetBytes < 0 || sample.RemainingBudgetBytes > selected.DedicatedVideoMemoryBytes
            || sample.StatusCheckedUtc.Kind != DateTimeKind.Utc || nowUtc.Kind != DateTimeKind.Utc
            || sample.StatusCheckedUtc > nowUtc
            || nowUtc - sample.StatusCheckedUtc > CachedGpuPerformanceTelemetrySnapshotProvider.MaximumSampleAge)
            return null;

        var rows = inventory.Adapters.Where(row => row.DxgiLuid == selected.SelectedDxgiLuid).Take(2).ToArray();
        uint vendor = selected.Vendor == "amd" ? 0x1002u : 0x8086u;
        return rows is [var row] && !row.IsSoftware && !GpuMemoryTopology.IsSharedMemoryPrimary(row)
            && row.VendorId == vendor && row.DeviceId == selected.SelectedDxgiDeviceId
            && row.DedicatedVideoMemoryBytes == selected.DedicatedVideoMemoryBytes
            && SameName(row.Name, selected.AdapterName)
            ? new(sample.RemainingBudgetBytes, sample.StatusCheckedUtc)
            : null;
    }

    private static bool CanBind(RuntimeHardwareProfile profile) =>
        profile is { InventorySource: "dxgi", AcceleratorEligible: true, SharedMemoryPrimary: false, Backend: "text-vulkan",
            Vendor: "amd" or "intel", DedicatedVideoMemoryBytes: > 0, SelectedDxgiLuid: not (null or 0),
            SelectedDxgiDeviceId: not null }
        && !string.IsNullOrWhiteSpace(profile.AdapterName);

    private static bool SameName(string? left, string? right) =>
        string.Equals(RuntimeGpuMemoryBudget.NormalizeName(left), RuntimeGpuMemoryBudget.NormalizeName(right),
            StringComparison.OrdinalIgnoreCase);
}
