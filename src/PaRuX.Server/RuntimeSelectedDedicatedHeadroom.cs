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

    internal sealed record StatusMetrics(RuntimeDedicatedVramHeadroom? DedicatedHeadroom,
        int? FreeMib, RuntimeDedicatedVramUsage? Usage);

    internal static StatusMetrics BindStatus(RuntimeSelectedDedicatedHeadroom? sample, RuntimeHardwareProfile selected,
        GpuInventoryStatus inventory, DateTime nowUtc, int? freeMib, RuntimeDedicatedVramUsage? usage)
    {
        RuntimeDedicatedVramHeadroom? headroom = Bind(sample, selected, inventory, nowUtc);
        bool hasDxgiMetrics = sample is not null || usage?.Source == "windows-system-dedicated-usage";
        if (!hasDxgiMetrics) return new(null, freeMib, usage); // Independent NVIDIA/legacy path.

        // Do not display root AMD/Intel telemetry from a prior inventory
        // beside an unrelated newly selected adapter. Keep measured zero.
        if (headroom is null) return new(null, null, null);
        const long mib = 1024L * 1024;
        int verifiedFree = (int)Math.Min(int.MaxValue, headroom.RemainingBudgetBytes / mib);
        if (freeMib != verifiedFree) return new(null, null, null);
        RuntimeDedicatedVramUsage? verifiedUsage = usage is { Source: "windows-system-dedicated-usage", UsedMib: >= 0 }
            && usage.UsedMib <= selected.DedicatedVideoMemoryBytes / mib ? usage : null;
        return new(headroom, verifiedFree, verifiedUsage);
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
