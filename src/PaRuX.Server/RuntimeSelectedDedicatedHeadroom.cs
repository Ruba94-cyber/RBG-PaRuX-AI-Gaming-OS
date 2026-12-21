using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Process-local custody for the already validated status sample. NVIDIA uses it for status only;
/// it does not upgrade the name-based CLI join to a shared physical device identifier.</summary>
internal sealed record RuntimeSelectedDedicatedHeadroom(RuntimeHardwareProfile Sampled, long? RemainingBudgetBytes, DateTime StatusCheckedUtc)
{
    internal long? SystemDedicatedUsageBytes { get; init; }

    internal static RuntimeSelectedDedicatedHeadroom? FromMetrics(RuntimeHardwareProfile hardware,
        long? freeBytes, long? usedBytes, DateTime? adapterObservedUtc) =>
        (freeBytes is not null || usedBytes is not null) && adapterObservedUtc is { Kind: DateTimeKind.Utc } observed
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
            && SameName(row.Name, selected.AdapterName)
            // Compare only the already-observed optional driver on the exact
            // selected row. A changed or one-sided observation cannot bind the
            // old LOCAL budget or system usage to the current inventory.
            && string.Equals(sample.Sampled.SelectedDxgiDriverVersionForStatus, row.DriverVersion, StringComparison.Ordinal);
    }

    internal sealed record StatusMetrics(RuntimeDedicatedVramHeadroom? DedicatedHeadroom,
        int? FreeMib, RuntimeDedicatedVramUsage? Usage)
    {
        internal bool RebindNvidiaUsage { get; init; }
    }

    internal static StatusMetrics BindStatus(RuntimeSelectedDedicatedHeadroom? sample, RuntimeHardwareProfile selected,
        GpuInventoryStatus inventory, DateTime nowUtc, int? freeMib, RuntimeDedicatedVramUsage? usage)
    {
        if (sample is { Sampled: { Vendor: "nvidia", InventorySource: "dxgi" } })
            return BindNvidiaStatus(sample, selected, inventory, nowUtc, freeMib, usage);

        bool hasDxgiMetrics = sample is not null || usage?.Source == "windows-system-dedicated-usage";
        if (!hasDxgiMetrics) return new(null, freeMib, usage); // Independent NVIDIA/legacy path.

        if (!BindsSelectedAdapter(sample, selected, inventory, nowUtc) || sample is null)
            return new(null, null, null);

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

    private static StatusMetrics BindNvidiaStatus(RuntimeSelectedDedicatedHeadroom sample,
        RuntimeHardwareProfile current, GpuInventoryStatus inventory, DateTime nowUtc,
        int? freeMib, RuntimeDedicatedVramUsage? usage)
    {
        StatusMetrics unbound = new(null, null, null) { RebindNvidiaUsage = true };
        RuntimeHardwareProfile prior = sample.Sampled;
        if (inventory is not { Available: true, Source: "dxgi", Error: null }
            || !CanBindNvidia(prior) || !CanBindNvidia(current)
            || !prior.SelectedNvidiaNameUnique || current.SelectedNvidiaNameCollision
            || prior.Backend != current.Backend || prior.SelectedDxgiLuid != current.SelectedDxgiLuid
            || prior.SelectedDxgiDeviceId != current.SelectedDxgiDeviceId
            || prior.DedicatedVideoMemoryBytes != current.DedicatedVideoMemoryBytes
            || !SameName(prior.AdapterName, current.AdapterName)
            || sample.StatusCheckedUtc.Kind != DateTimeKind.Utc || sample.StatusCheckedUtc == default
            || nowUtc.Kind != DateTimeKind.Utc || sample.StatusCheckedUtc > nowUtc
            || nowUtc - sample.StatusCheckedUtc > CachedGpuPerformanceTelemetrySnapshotProvider.MaximumSampleAge)
            return unbound;

        // A unique CLI display name is still not a Windows device identifier. Hold the
        // same exact selected DXGI row and reject any new competing same-name NVIDIA row.
        var identities = inventory.Adapters.Where(row => row.DxgiLuid == current.SelectedDxgiLuid).Take(2).ToArray();
        if (identities is not [var identity] ||
            identity.IsSoftware || identity.VendorId != 0x10de ||
            identity.DeviceId != current.SelectedDxgiDeviceId
            || identity.DedicatedVideoMemoryBytes != current.DedicatedVideoMemoryBytes
            || !SameName(identity.Name, current.AdapterName)
            || inventory.Adapters.Count(row => !row.IsSoftware && row.VendorId == 0x10de
                && SameName(row.Name, current.AdapterName)) != 1
            || !string.Equals(prior.SelectedDxgiDriverVersionForStatus, identity.DriverVersion, StringComparison.Ordinal))
            return unbound;

        if (sample.RemainingBudgetBytes is not long remaining || remaining < 0
            || remaining > current.DedicatedVideoMemoryBytes || freeMib != ToMib(remaining))
            return unbound;
        RuntimeDedicatedVramUsage? verifiedUsage = usage is { Source: "nvidia-device-telemetry", UsedMib: >= 0 }
            && sample.SystemDedicatedUsageBytes is long observed && observed >= 0
            && observed <= current.DedicatedVideoMemoryBytes && usage.UsedMib == ToMib(observed)
            ? usage : null;
        // Do not turn NVIDIA's free counter into the Windows Vulkan budget receipt.
        return new(null, freeMib, verifiedUsage) { RebindNvidiaUsage = true };
    }

    private static int ToMib(long bytes) => (int)Math.Min(int.MaxValue, bytes / (1024L * 1024));

    private static bool CanBindNvidia(RuntimeHardwareProfile profile) =>
        profile is { InventorySource: "dxgi", Vendor: "nvidia", AcceleratorEligible: true,
            SharedMemoryPrimary: false, Backend: "text-cuda" or "text-vulkan", DedicatedVideoMemoryBytes: > 0,
            SelectedDxgiLuid: not (null or 0), SelectedDxgiDeviceId: not null and not 0 }
        && !string.IsNullOrWhiteSpace(profile.AdapterName);

    internal static RuntimeTextLoadReport? BindNestedUsage(RuntimeTextLoadReport? report, StatusMetrics status)
    {
        // GetStatus builds this report for the current request. Its legacy
        // nested usage must not resurrect the earlier selected-adapter sample.
        string? source = report?.VramUsedSource;
        if (report is not null && (source == "windows-system-dedicated-usage"
            || source == "nvidia-device-telemetry" && status.RebindNvidiaUsage))
        {
            RuntimeDedicatedVramUsage? admitted = status.Usage is { } usage && usage.Source == source ? usage : null;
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
