using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// One normalized hardware view for routing and memory decisions. DXGI answers which physical
/// adapters exist, while RuntimeManagerStatus.Backends answers which PaRuX text runtimes are
/// actually installed. Keeping those facts separate prevents a Radeon/Intel Vulkan device from
/// being mistaken for CPU-only merely because the legacy NVIDIA probe reports no CUDA-class VRAM.
/// </summary>
public readonly record struct RuntimeHardwareProfile(
    bool GpuPresent,
    bool AcceleratorEligible,
    string Backend,
    string Vendor,
    string? AdapterName,
    long DedicatedVideoMemoryBytes,
    long SharedSystemMemoryLimitBytes,
    long SystemRamBytes,
    bool SharedMemoryPrimary,
    string InventorySource)
{
    // In-memory identity from the same DXGI inventory row the backend policy chose.
    internal long? SelectedDxgiLuid { get; init; }
    internal uint? SelectedDxgiDeviceId { get; init; }
    // Status custody only. Do not make routing or launch depend on this optional witness.
    internal string? SelectedDxgiNvidiaDriverVersionForStatus { get; init; }
    // Advisory NVIDIA usage needs a unique label on both sides of the
    // DXGI/CLI join. This is not a shared physical device identifier.
    internal bool SelectedNvidiaNameUnique { get; init; }
    // An observed collision is stronger than unavailable identity evidence.
    // Even a single CLI row can belong to a different same-label DXGI adapter.
    internal bool SelectedNvidiaNameCollision { get; init; }

    public bool UsesSharedSystemMemoryAsPrimary => AcceleratorEligible && SharedMemoryPrimary;

    public long UsableSystemRamBytes => RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(SystemRamBytes);
}

public static class RuntimeHardwareProfileResolver
{
    private const uint NvidiaVendorId = 0x10DE;
    private const uint AmdVendorId = 0x1002;
    private const uint IntelVendorId = 0x8086;
    private static readonly GpuInventoryService SharedInventory = new();
    private static readonly RuntimeGpuInventoryCache Inventory = new(SharedInventory.GetStatus, TimeProvider.System);

    /// <summary>
    /// Production resolver. DXGI enumeration is cached briefly so chat/context/routing hot paths do
    /// not repeatedly enumerate adapters, while still allowing an eGPU attach/detach to be noticed
    /// without restarting PaRuX.
    /// </summary>
    public static RuntimeHardwareProfile Resolve(RuntimeManagerStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return Resolve(status, Inventory.Get());
    }

    /// <summary>Deterministic overload used by tests and callers that already own an inventory snapshot.</summary>
    public static RuntimeHardwareProfile Resolve(RuntimeManagerStatus status, GpuInventoryStatus? inventory)
    {
        ArgumentNullException.ThrowIfNull(status);
        return Resolve(status, inventory, status.RamTotalBytes);
    }

    internal static RuntimeHardwareProfile Resolve(RuntimeManagerStatus status, long systemRamBytes)
    {
        ArgumentNullException.ThrowIfNull(status);
        return Resolve(status, Inventory.Get(), systemRamBytes);
    }

    internal static RuntimeHardwareProfile ResolveForDedicatedVramStatus(
        RuntimeManagerStatus status, GpuInventoryStatus? inventory, long systemRamBytes) =>
        Resolve(status, inventory ?? Inventory.Get(), systemRamBytes, inspectUsageAttribution: true);

    internal static RuntimeHardwareProfile Resolve(
        RuntimeManagerStatus status,
        GpuInventoryStatus? inventory,
        long systemRamBytes,
        bool inspectUsageAttribution = false)
    {
        ArgumentNullException.ThrowIfNull(status);
        inventory ??= new GpuInventoryStatus { Available = false, Source = "unavailable" };

        List<GpuAdapterStatus> hardwareAdapters = inventory.Available
            ? inventory.Adapters
                .Where(adapter => !adapter.IsSoftware)
                .Where(adapter => adapter.DedicatedVideoMemoryBytes > 0 || adapter.SharedSystemMemoryBytes > 0)
                .ToList()
            : new List<GpuAdapterStatus>();

        bool cudaInstalled = status.Backends.Any(backend =>
            string.Equals(backend.Backend, "text-cuda", StringComparison.OrdinalIgnoreCase) && backend.Installed);
        bool vulkanInstalled = status.Backends.Any(backend =>
            string.Equals(backend.Backend, "text-vulkan", StringComparison.OrdinalIgnoreCase) && backend.Installed);

        GpuAdapterStatus? selected = null;
        string backendName = "cpu";

        // CUDA is only eligible on an NVIDIA adapter. The old >=12 GiB threshold was a product
        // profile choice, not a definition of whether a GPU exists or can execute local inference.
        if (cudaInstalled)
        {
            selected = hardwareAdapters
                .Where(adapter => adapter.VendorId == NvidiaVendorId)
                .OrderByDescending(adapter => adapter.DedicatedVideoMemoryBytes)
                .ThenByDescending(adapter => adapter.SharedSystemMemoryBytes)
                .FirstOrDefault();
            if (selected != null) backendName = "text-cuda";
        }

        // A genuine dedicated adapter keeps precedence. For UMA the
        // firmware's reported "dedicated" reservation is not another pool:
        // rank only the shared aperture this same host can conservatively use.
        if (selected == null && vulkanInstalled)
        {
            long usableRam = ConservativeUsableSystemRamBytes(systemRamBytes);
            if (status.RamAvailableBytes is long liveRam && liveRam >= 0 && liveRam <= systemRamBytes)
                usableRam = Math.Min(usableRam, liveRam);

            if (inventory is { Available: true, Source: "dxgi", Error: null } && usableRam > 0)
            {
                selected = hardwareAdapters.Select(adapter =>
                    (Adapter: adapter, Aperture: GpuMemoryTopology.IsSharedMemoryPrimary(adapter)
                        ? Math.Min(Math.Max(0, adapter.SharedSystemMemoryBytes), usableRam) : 0))
                    .Where(row => row.Aperture > 0)
                    .OrderByDescending(row => row.Aperture)
                    // Equal bounded apertures get a stable display choice, not
                    // a capacity advantage from firmware reservation or ordinal.
                    .ThenBy(row => row.Adapter.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(row => row.Adapter)
                    .FirstOrDefault();

                if (selected != null)
                {
                    GpuAdapterStatus? discrete = hardwareAdapters
                        .Where(adapter => adapter.VendorId is NvidiaVendorId or AmdVendorId or IntelVendorId
                            && IsLikelyDiscrete(adapter))
                        .OrderByDescending(adapter => adapter.DedicatedVideoMemoryBytes)
                        .ThenByDescending(adapter => adapter.SharedSystemMemoryBytes)
                        .ThenBy(adapter => adapter.Name, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    selected = discrete ?? selected;
                }
            }

            // Do not infer a better device from unresolved or incomplete
            // observations. Keep existing compatibility selection when there
            // is no qualified shared aperture to compare.
            selected ??= hardwareAdapters
                .OrderByDescending(IsLikelyDiscrete)
                .ThenByDescending(adapter => adapter.DedicatedVideoMemoryBytes)
                .ThenByDescending(adapter => adapter.SharedSystemMemoryBytes)
                .FirstOrDefault();
            if (selected != null) backendName = "text-vulkan";
        }

        // Preserve a fail-soft path on hosts where DXGI inventory is unavailable but the legacy
        // NVIDIA probe observed physical VRAM. GpuDetected historically means a >=12 GiB CUDA
        // product tier, not physical presence. Memory remains observable even if no text backend
        // is installed; it must not be treated as executable capacity in that case.
        if (selected == null && !inventory.Available && status.VramTotalMib > 0)
        {
            long legacyDedicated = checked((long)status.VramTotalMib * 1024 * 1024);
            bool legacyBackendEligible = cudaInstalled || vulkanInstalled;
            return new RuntimeHardwareProfile(
                GpuPresent: true,
                AcceleratorEligible: legacyBackendEligible,
                Backend: cudaInstalled ? "text-cuda" : vulkanInstalled ? "text-vulkan" : "cpu",
                Vendor: "nvidia-legacy",
                AdapterName: null,
                DedicatedVideoMemoryBytes: legacyDedicated,
                SharedSystemMemoryLimitBytes: 0,
                SystemRamBytes: Math.Max(0, systemRamBytes),
                SharedMemoryPrimary: false,
                InventorySource: inventory.Source);
        }

        // Keep physical identity/capacity available to UI and diagnostics even when there is no
        // compatible installed runtime. Runtime consumers must gate all capacity on eligibility.
        GpuAdapterStatus? profileAdapter = selected ?? hardwareAdapters
            .OrderByDescending(IsLikelyDiscrete)
            .ThenByDescending(adapter => adapter.DedicatedVideoMemoryBytes)
            .ThenByDescending(adapter => adapter.SharedSystemMemoryBytes)
            .FirstOrDefault();

        long ram = Math.Max(0, systemRamBytes);
        long dedicated = profileAdapter == null ? 0 : Math.Max(0, profileAdapter.DedicatedVideoMemoryBytes);
        long sharedLimit = profileAdapter == null ? 0 : Math.Max(0, profileAdapter.SharedSystemMemoryBytes);
        if (ram > 0 && sharedLimit > ram) sharedLimit = ram;

        bool sharedMemoryPrimary = profileAdapter != null && GpuMemoryTopology.IsSharedMemoryPrimary(profileAdapter);
        // An iGPU's DXGI "dedicated" reservation is not a standalone capacity pool.
        // Preserve the raw figure in GpuInventoryStatus, but do not feed it into capacity math where
        // it would be added to the same system RAM that backs the shared aperture.
        long effectiveDedicated = sharedMemoryPrimary ? 0 : dedicated;

        int matchingNvidiaLabels = profileAdapter is { VendorId: NvidiaVendorId } nvidia
            && RuntimeGpuMemoryBudget.NormalizeName(nvidia.Name) is { Length: > 0 } selectedName
            ? inventory.Adapters.Where(a => a is { IsSoftware: false, VendorId: NvidiaVendorId }
                && string.Equals(RuntimeGpuMemoryBudget.NormalizeName(a.Name), selectedName, StringComparison.OrdinalIgnoreCase))
                .Take(2).Count()
            : 0;

        return new RuntimeHardwareProfile(
            GpuPresent: hardwareAdapters.Count > 0,
            AcceleratorEligible: selected != null,
            Backend: backendName,
            Vendor: VendorName(profileAdapter?.VendorId),
            AdapterName: profileAdapter?.Name,
            DedicatedVideoMemoryBytes: effectiveDedicated,
            SharedSystemMemoryLimitBytes: sharedLimit,
            SystemRamBytes: ram,
            SharedMemoryPrimary: sharedMemoryPrimary,
            InventorySource: inventory.Source)
        {
            SelectedDxgiLuid = profileAdapter?.DxgiLuid,
            SelectedDxgiDeviceId = profileAdapter?.DeviceId,
            SelectedDxgiNvidiaDriverVersionForStatus = inspectUsageAttribution
                && profileAdapter is { VendorId: NvidiaVendorId } ? profileAdapter.DriverVersion : null,
            SelectedNvidiaNameUnique = inspectUsageAttribution && inventory.Error is null && inventory.Source == "dxgi"
                && matchingNvidiaLabels == 1,
            SelectedNvidiaNameCollision = matchingNvidiaLabels > 1
        };
    }

    internal static RuntimeHardwareProfile Resolve(
        RuntimeManagerStatus status,
        GpuInventoryStatus? inventory,
        long systemRamBytes,
        TextLaunchTier launchTier)
    {
        ArgumentNullException.ThrowIfNull(launchTier);

        RuntimeHardwareProfile profile = Resolve(status, inventory, systemRamBytes);
        bool isNvidia = string.Equals(profile.Vendor, "nvidia", StringComparison.OrdinalIgnoreCase)
            || string.Equals(profile.Vendor, "nvidia-legacy", StringComparison.OrdinalIgnoreCase);
        if (!isNvidia || launchTier.VramSource != TextLaunchTierSelector.NvidiaSmiSource)
            return profile;

        long vramMib = Math.Clamp(launchTier.VramMib, 0, long.MaxValue / (1024L * 1024L));
        return profile with { DedicatedVideoMemoryBytes = vramMib * 1024L * 1024L };
    }

    private static bool IsLikelyDiscrete(GpuAdapterStatus adapter) =>
        adapter.DedicatedVideoMemoryBytes > GpuMemoryTopology.IntegratedDedicatedMemoryCeilingBytes
        && !GpuMemoryTopology.IsSharedMemoryPrimary(adapter);

    private static string VendorName(uint? vendorId) => vendorId switch
    {
        NvidiaVendorId => "nvidia",
        AmdVendorId => "amd",
        IntelVendorId => "intel",
        null => "none",
        _ => "other"
    };

    public static long ConservativeUsableSystemRamBytes(long totalRamBytes)
    {
        if (totalRamBytes <= 0) return 0;
        // On low-RAM PCs the former unconditional 8 GiB floor reserved 100% of
        // an 8 GiB host, wrongly declaring even tiny CPU models impossible.
        // Leave at least half the RAM for Windows and other processes on hosts
        // up to 16 GiB; retain the existing 8 GiB / 25% reserve for larger hosts.
        // Live memory-pressure admission still applies independently.
        const long gib = 1024L * 1024L * 1024L;
        long reserve = totalRamBytes <= 16 * gib
            ? (totalRamBytes + 1) / 2
            : Math.Max(8 * gib, totalRamBytes / 4);
        return Math.Max(0, totalRamBytes - reserve);
    }
}
