using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Process-local custody for the already validated status sample. No adapter identifier is serialized.</summary>
internal sealed record RuntimeSelectedDedicatedHeadroom(RuntimeHardwareProfile Sampled, long? RemainingBudgetBytes, DateTime StatusCheckedUtc)
{
    internal long? SystemDedicatedUsageBytes { get; init; }

    internal static RuntimeSelectedDedicatedHeadroom? FromMetrics(RuntimeHardwareProfile hardware,
        long? freeBytes, long? usedBytes, DateTime? dxgiObservedUtc) =>
        (freeBytes is not null || usedBytes is not null) && dxgiObservedUtc is { Kind: DateTimeKind.Utc } observed
            ? new(hardware, freeBytes, observed) { SystemDedicatedUsageBytes = usedBytes }
            : null;

    internal static RuntimeDedicatedVramHeadroom? Bind(RuntimeSelectedDedicatedHeadroom? sample,
        RuntimeHardwareProfile selected, GpuInventoryStatus inventory, DateTime nowUtc) =>
        sample?.RemainingBudgetBytes is long bytes && bytes >= 0 && bytes <= selected.DedicatedVideoMemoryBytes
            && BindsSelectedAdapter(sample, selected, inventory, nowUtc)
            ? new(bytes, sample.StatusCheckedUtc) : null;

    private static bool BindsSelectedAdapter(RuntimeSelectedDedicatedHeadroom? sample,
        RuntimeHardwareProfile selected, GpuInventoryStatus inventory, DateTime nowUtc)
    {
        if (sample is null || inventory is not { Available: true, Source: "dxgi", Error: null }
            || !CanBind(sample.Sampled) || !CanBind(selected)
            || sample.Sampled.Vendor != selected.Vendor || sample.Sampled.Backend != selected.Backend
            || sample.Sampled.SelectedDxgiLuid != selected.SelectedDxgiLuid
            || sample.Sampled.SelectedDxgiDeviceId != selected.SelectedDxgiDeviceId
            || sample.Sampled.DedicatedVideoMemoryBytes != selected.DedicatedVideoMemoryBytes
            || !SameName(sample.Sampled.AdapterName, selected.AdapterName)
            || sample.StatusCheckedUtc.Kind != DateTimeKind.Utc || nowUtc.Kind != DateTimeKind.Utc
            || sample.StatusCheckedUtc > nowUtc
            || nowUtc - sample.StatusCheckedUtc > CachedGpuPerformanceTelemetrySnapshotProvider.MaximumSampleAge)
            return false;

        var rows = inventory.Adapters.Where(row => row.DxgiLuid == selected.SelectedDxgiLuid).Take(2).ToArray();
        uint vendor = selected.Vendor == "amd" ? 0x1002u : 0x8086u;
        return rows is [var row] && !row.IsSoftware && !GpuMemoryTopology.IsSharedMemoryPrimary(row)
            && row.VendorId == vendor && row.DeviceId == selected.SelectedDxgiDeviceId
            && row.DedicatedVideoMemoryBytes == selected.DedicatedVideoMemoryBytes
            && SameName(row.Name, selected.AdapterName);
    }

    internal sealed record StatusMetrics(RuntimeDedicatedVramHeadroom? DedicatedHeadroom,
        int? FreeMib, RuntimeDedicatedVramUsage? Usage);

    internal static StatusMetrics BindStatus(RuntimeSelectedDedicatedHeadroom? sample, RuntimeHardwareProfile selected,
        GpuInventoryStatus inventory, DateTime nowUtc, int? freeMib, RuntimeDedicatedVramUsage? usage)
    {
        bool hasDxgiMetrics = sample is not null || usage?.Source == "windows-system-dedicated-usage";
        if (!hasDxgiMetrics) return new(null, freeMib, usage); // Independent NVIDIA/legacy path.

        if (!BindsSelectedAdapter(sample, selected, inventory, nowUtc) || sample is null)
            return new(null, null, null);

        const long mib = 1024L * 1024;
        static int ToMib(long bytes) => (int)Math.Min(int.MaxValue, bytes / mib);
        long? remaining = sample.RemainingBudgetBytes;
        if (remaining < 0 || remaining > selected.DedicatedVideoMemoryBytes)
            return new(null, null, null);

        int? verifiedFree = remaining is long free ? ToMib(free) : null;
        if (freeMib != verifiedFree) return new(null, null, null);
        RuntimeDedicatedVramHeadroom? headroom = remaining is long bytes ? new(bytes, sample.StatusCheckedUtc) : null;
        RuntimeDedicatedVramUsage? verifiedUsage = usage is { Source: "windows-system-dedicated-usage", UsedMib: >= 0 }
            && sample.SystemDedicatedUsageBytes is long system && system >= 0
            && system <= selected.DedicatedVideoMemoryBytes && usage.UsedMib == ToMib(system) ? usage : null;
        return new(headroom, verifiedFree, verifiedUsage);
    }

    internal static RuntimeTextLoadReport? BindNestedUsage(RuntimeTextLoadReport? report, StatusMetrics status)
    {
        // GetStatus builds this report for the current request. Its legacy
        // nested usage must not resurrect the earlier inventory's Windows sample.
        if (report?.VramUsedSource == "windows-system-dedicated-usage")
        {
            RuntimeDedicatedVramUsage? admitted = status.Usage is { Source: "windows-system-dedicated-usage" } usage
                ? usage : null;
            report.VramUsedMib = admitted?.UsedMib;
            report.VramUsedSource = admitted?.Source;
        }
        return report;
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
