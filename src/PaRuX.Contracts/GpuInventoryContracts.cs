namespace PaRuX.Contracts;

/// <summary>One physical graphics adapter reported by the Windows DXGI adapter inventory.
/// Memory figures are the adapter's own DXGI totals, not process usage and not an NVIDIA-only
/// approximation. Keeping dedicated video, dedicated system and shared system memory separate is
/// important on mixed desktop/iGPU/eGPU machines where collapsing them into one "VRAM" number is
/// actively misleading.</summary>
public sealed class GpuAdapterStatus
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public uint VendorId { get; set; }
    public uint DeviceId { get; set; }
    public long DedicatedVideoMemoryBytes { get; set; }
    public long DedicatedSystemMemoryBytes { get; set; }
    public long SharedSystemMemoryBytes { get; set; }
    public bool IsSoftware { get; set; }

    // Windows adapter LUID is boot-scoped; exclude it from API and durable fingerprints.
    [System.Text.Json.Serialization.JsonIgnore]
    internal long? DxgiLuid { get; init; }

    /// <summary>DXGI user-mode-driver version as a dotted quad (for example 32.0.15.6094), or null
    /// when the driver did not attest one. Never a path or machine identifier.</summary>
    public string? DriverVersion { get; set; }
}

/// <summary>Conservative memory classification; a UMA reservation is not an independent VRAM pool.</summary>
internal static class GpuMemoryTopology
{
    internal const long IntegratedDedicatedMemoryCeilingBytes = 2L * 1024 * 1024 * 1024;

    private static readonly System.Text.RegularExpressions.Regex KnownAmdIntegratedName = new(
        @"\bRadeon(?:\s*\((?:TM|R)\)|\s*[™®])?\s+(?:Graphics\s+)?(?:(?:6[0-9]{2}|7[0-9]{2}|8[0-9]{2})M|8[0-9]{2}S|8050S|8060S|8065S)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Limit these witnesses to explicit integrated driver labels. Iris Xe MAX
    // and Arc may identify discrete devices and are not matched by this rule.
    private static readonly System.Text.RegularExpressions.Regex KnownIntelIntegratedName = new(
        @"\AIntel(?:\s*\(R\)|\s*[®])?\s+(?:(?:UHD|HD) Graphics(?: [0-9]{3,4})?|Iris(?:\s*\(R\)|\s*[®])?\s+Xe(?: Graphics)?)\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsKnownIntelIntegrated(GpuAdapterStatus adapter) =>
        !adapter.IsSoftware && adapter.VendorId == 0x8086 && !string.IsNullOrWhiteSpace(adapter.Name)
        && KnownIntelIntegratedName.IsMatch(adapter.Name.Trim());

    internal static bool IsKnownAmdIntegrated(GpuAdapterStatus adapter) =>
        !adapter.IsSoftware && adapter.VendorId == 0x1002 && !string.IsNullOrWhiteSpace(adapter.Name)
        && KnownAmdIntegratedName.IsMatch(adapter.Name);

    internal static bool IsNonNvidiaDiscreteMemoryTarget(GpuAdapterStatus adapter) =>
        !adapter.IsSoftware && adapter.VendorId is 0x1002 or 0x8086
        && adapter.DedicatedVideoMemoryBytes > IntegratedDedicatedMemoryCeilingBytes
        && !IsSharedMemoryPrimary(adapter);

    internal static bool IsSharedMemoryPrimary(GpuAdapterStatus adapter)
    {
        // Firmware can reserve more than the small-UMA heuristic for these
        // explicitly recognized integrated labels. Keep the raw DXGI numbers
        // for inspection, not as an independent accelerator memory pool.
        if (IsKnownAmdIntegrated(adapter) || IsKnownIntelIntegrated(adapter)) return true;

        long dedicated = Math.Max(0, adapter.DedicatedVideoMemoryBytes);
        long shared = Math.Max(0, adapter.SharedSystemMemoryBytes);
        return (adapter.VendorId is 0x1002 or 0x8086)
            && dedicated <= IntegratedDedicatedMemoryCeilingBytes
            && shared >= IntegratedDedicatedMemoryCeilingBytes
            && shared > dedicated;
    }
}

/// <summary>Complete GPU inventory for the host. The aggregate fields are sums over every adapter
/// returned in <see cref="Adapters"/>; LargestDedicatedVideoMemoryBytes considers only non-software
/// adapters because an emulated adapter is not a GPU execution budget, and independent GPUs are
/// not one contiguous VRAM pool unless the runtime is configured for multi-device offload.</summary>
public sealed class GpuInventoryStatus
{
    public List<GpuAdapterStatus> Adapters { get; set; } = new();
    public long TotalDedicatedVideoMemoryBytes { get; set; }
    public long TotalDedicatedSystemMemoryBytes { get; set; }
    public long TotalSharedSystemMemoryBytes { get; set; }

    /// <summary>
    /// Transitional source-compatibility alias for the Best-in-Class runtime transport shim.
    /// The canonical contract remains <see cref="TotalSharedSystemMemoryBytes"/> and this alias is
    /// deliberately excluded from JSON so clients never see two names for the same measurement.
    /// Remove once every internal caller has been rebuilt against the canonical property.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long SharedSystemMemoryTotalBytes => TotalSharedSystemMemoryBytes;

    public long LargestDedicatedVideoMemoryBytes { get; set; }
    /// <summary>True only when the platform-specific inventory completed successfully. An empty
    /// but successful list is distinct from an unsupported/failed inventory.</summary>
    public bool Available { get; set; }
    /// <summary>"dxgi" on Windows when enumeration succeeds; otherwise a short honest reason such
    /// as "unsupported-platform" or "dxgi-error".</summary>
    public string Source { get; set; } = "unavailable";
    public string? Error { get; set; }
}

/// <summary>
/// The single adapter/backend pair selected for PaRuX text acceleration. This is distinct from
/// physical inventory: GpuPresent says hardware exists, while AcceleratorEligible is true only
/// when an installed PaRuX backend can target the selected adapter. Shared memory is a limit into
/// system RAM, never extra memory to add to the RAM pool.
/// </summary>
public sealed class RuntimeAcceleratorProfile
{
    public bool GpuPresent { get; set; }
    public bool AcceleratorEligible { get; set; }
    public string Backend { get; set; } = "cpu";
    public string Vendor { get; set; } = "none";
    public string? AdapterName { get; set; }
    public long DedicatedVideoMemoryBytes { get; set; }
    public long SharedSystemMemoryLimitBytes { get; set; }
    public long SystemRamBytes { get; set; }
    public long? UsableSystemRamBytes { get; set; }
    public bool SharedMemoryPrimary { get; set; }
    public string InventorySource { get; set; } = "unavailable";
    /// <summary>Optional same-adapter dedicated-memory budget and status validation time for read-only advice.</summary>
    public RuntimeDedicatedVramHeadroom? DedicatedHeadroom { get; set; }

}

/// <summary>Verified free dedicated bytes at a hardware status observation, not a reservation or launch promise.</summary>
public sealed record RuntimeDedicatedVramHeadroom(long RemainingBudgetBytes, DateTime StatusCheckedUtc);

/// <summary>One source-tagged whole-adapter dedicated VRAM observation from Core, in MiB.
/// It is not shared system RAM, a model allocation or proof of the active inference adapter.</summary>
public sealed record RuntimeDedicatedVramUsage(int UsedMib, string Source);

/// <summary>Additive JSON shape used by GET /api/v1/runtime/status. All original
/// RuntimeManagerStatus fields stay at the root with the same names/meaning, while the new GPU
/// inventory makes mixed/multi-GPU hardware observable without breaking older clients that ignore
/// unknown properties.</summary>
public sealed class RuntimeManagerHardwareStatus
{
    public List<RuntimeBackendStatus> Backends { get; set; } = new();
    public string? CurrentManagedProviderEndpoint { get; set; }
    public bool GpuDetected { get; set; }
    public int VramTotalMib { get; set; }
    public int? VramFreeMib { get; set; }
    /// <summary>Optional dedicated usage observation even when no text runtime is resident. Null means unconfirmed.</summary>
    public RuntimeDedicatedVramUsage? DedicatedVramUsage { get; set; }
    public long RamTotalBytes { get; set; }
    public long? RamAvailableBytes { get; set; }
    public double? CorporateSystemRamLimitPercent { get; set; }
    public long? CorporateAdmissibleBytes { get; set; }
    public bool GamingActive { get; set; }
    public bool GamingShutdownPending { get; set; }
    public string? LastGamingShutdownFailure { get; set; }
    public bool TextUnloadedForGaming { get; set; }
    public string? TextReloadOnDemandModelPath { get; set; }
    public string? ActiveRole { get; set; }
    public string? ActiveProfile { get; set; }
    public string? ActiveModelPath { get; set; }
    public string? ActiveVisionProjectorPath { get; set; }
    public bool ActiveHasVisionSupport { get; set; }
    public string LaunchPlanExplanation { get; set; } = string.Empty;
    public List<string> TextLaunchTrace { get; set; } = new();
    /// <summary>Corporate memory fallback notice (English) while the smaller bundled model serves instead of the default; null otherwise.</summary>
    public string? CorporateMemoryFallbackNotice { get; set; }
    /// <summary>Italian text of <see cref="CorporateMemoryFallbackNotice"/>.</summary>
    public string? CorporateMemoryFallbackNoticeIt { get; set; }
    /// <summary>Corporate memory notice (English) while the default model runs only because Windows can page idle programs out
    /// ("busy" admission); null otherwise. Nothing was closed and saved settings are unchanged.</summary>
    public string? CorporateMemoryBusyNotice { get; set; }
    /// <summary>Italian text of <see cref="CorporateMemoryBusyNotice"/>.</summary>
    public string? CorporateMemoryBusyNoticeIt { get; set; }
    /// <summary>Observed offload/VRAM report from the running text runtime's load log; the requested layer count is labelled as such.</summary>
    public RuntimeTextLoadReport? TextLoad { get; set; }

    public List<GpuAdapterStatus> GpuAdapters { get; set; } = new();
    public long GpuDedicatedVideoMemoryTotalBytes { get; set; }
    public long GpuDedicatedSystemMemoryTotalBytes { get; set; }
    public long GpuSharedSystemMemoryTotalBytes { get; set; }
    public long GpuLargestDedicatedVideoMemoryBytes { get; set; }
    public bool GpuInventoryAvailable { get; set; }
    public string GpuInventorySource { get; set; } = "unavailable";
    public string? GpuInventoryError { get; set; }
    /// <summary>One normalized adapter/backend decision shared by context planning and model-fit
    /// estimates. Null is accepted for older Core builds and deterministic legacy callers.</summary>
    public RuntimeAcceleratorProfile? AcceleratorProfile { get; set; }
}
