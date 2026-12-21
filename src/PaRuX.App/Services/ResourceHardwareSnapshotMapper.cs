using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// Copy the Core's normalized hardware identity into the desktop monitor.
    /// Physical VRAM telemetry is not proof of an eligible local text backend.
    /// On an iGPU the DXGI shared aperture is part of system RAM, not dedicated VRAM.
    /// Kept pure so CPU, AMD, Intel, NVIDIA and eGPU transitions are testable.
    /// </summary>
    public static class ResourceHardwareSnapshotMapper
    {
        private const long MiB = 1024L * 1024L;

        internal const int MaximumNvidiaOutputChars = 32 * 1024;
        private const int MaximumGpuRows = 64;
        private const long MinimumMemoryTotalTolerance = 512 * MiB;
        private static readonly char[] AsciiNameSeparators = [' ', '\t'];

        internal sealed record NvidiaTelemetryRow(string Name, long UsedMb, long TotalMb, int Utilization);

        internal sealed record NvidiaTelemetrySample(NvidiaTelemetryRow First, IReadOnlyList<NvidiaTelemetryRow>? CompleteRows)
        {
            internal void PopulateStandalone(ResourceSnapshot snapshot)
            {
                snapshot.GpuAvailable = true;
                snapshot.GpuUsageMeasured = true;
                snapshot.GpuName = First.Name;
                snapshot.VramUsedMb = First.UsedMb;
                snapshot.VramTotalMb = First.TotalMb;
                snapshot.GpuUtilizationPercent = First.Utilization;
            }
        }

        internal static NvidiaTelemetrySample? ReadNvidiaSample(string output)
        {
            if (output.Length > MaximumNvidiaOutputChars) return null;
            using var reader = new StringReader(output);
            if (!TryReadNvidiaRow(reader.ReadLine(), out var first)) return null;
            var rows = new List<NvidiaTelemetryRow> { first };
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (rows.Count >= MaximumGpuRows || !TryReadNvidiaRow(line, out var other))
                    return new(first, null); // Standalone diagnostic only: evidence about other rows is incomplete.
                rows.Add(other);
            }
            return new(first, rows.AsReadOnly());
        }

        private static string? NormalizedName(string? value)
        {
            if (value is not { Length: > 0 and <= 256 }
                || value.Any(c => (char.IsControl(c) || char.IsWhiteSpace(c)) && c is not (' ' or '\t')))
                return null;
            string normalized = string.Join(' ', value.Split(AsciiNameSeparators, StringSplitOptions.RemoveEmptyEntries));
            return normalized.Length == 0 ? null : normalized;
        }

        private static bool TryReadNvidiaRow(string? line, out NvidiaTelemetryRow value)
        {
            value = null!;
            if (line == null) return false;
            string[] parts = line.Split(',');
            if (parts.Length != 4 || NormalizedName(parts[0]) is not { } name
                || !long.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long used)
                || !long.TryParse(parts[2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long total)
                || !int.TryParse(parts[3].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int utilization)
                || total <= 0 || used > total || utilization is < 0 or > 100)
                return false;
            value = new(name, used, total, utilization);
            return true;
        }

        private static NvidiaTelemetryRow? MatchNvidiaUsage(
            ResourceSnapshot snapshot, RuntimeManagerHardwareStatus status, RuntimeAcceleratorProfile profile,
            NvidiaTelemetrySample? cli)
        {
            long dedicated = Math.Max(0, profile.DedicatedVideoMemoryBytes) / MiB;
            if (cli is not { CompleteRows: { Count: > 0 and <= MaximumGpuRows } complete }
                || !snapshot.GpuUsageMeasured
                || CompleteDxgiInventory(status) is not { Count: > 0 } adapters
                || !string.Equals(profile.Vendor, "nvidia", StringComparison.Ordinal)
                || NormalizedName(profile.AdapterName) is not { } selected
                || !string.Equals(NormalizedName(snapshot.GpuName), cli.First.Name, StringComparison.OrdinalIgnoreCase)
                || snapshot.VramUsedMb != cli.First.UsedMb || snapshot.VramTotalMb != cli.First.TotalMb
                || snapshot.GpuUtilizationPercent != cli.First.Utilization
                || dedicated <= 0)
                return null;

            // This CLI query and the Core wire do not share a physical identifier.
            // Neither sample order nor adapter index is an identity witness.
            var rows = complete.Where(row => string.Equals(row.Name, selected, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (rows.Length != 1 || rows[0].UsedMb > dedicated
                || !HasCompatibleMemoryTotal(profile.DedicatedVideoMemoryBytes, rows[0].TotalMb))
                return null;

            int matches = 0;
            foreach (var adapter in adapters)
            {
                if (adapter == null) return null;
                if (adapter.IsSoftware || adapter.VendorId != 0x10de) continue;
                if (NormalizedName(adapter.Name) is not { } name) return null;
                if (string.Equals(name, selected, StringComparison.OrdinalIgnoreCase)
                    && (++matches > 1 || adapter.DedicatedVideoMemoryBytes != profile.DedicatedVideoMemoryBytes))
                    return null;
            }
            return matches == 1 ? rows[0] : null;
        }

        private static bool HasCompatibleMemoryTotal(long adapterBytes, long telemetryTotalMb)
        {
            if (adapterBytes <= 0 || telemetryTotalMb <= 0 || telemetryTotalMb > long.MaxValue / MiB)
                return false;
            long difference = Math.Abs(adapterBytes - telemetryTotalMb * MiB);
            // Same tolerance as Core's RuntimeGpuMemoryBudget: max(512 MiB, 2%).
            return difference <= Math.Max(MinimumMemoryTotalTolerance, adapterBytes / 50);
        }

        public static void Apply(ResourceSnapshot snapshot, RuntimeManagerHardwareStatus status) =>
            Apply(snapshot, status, null);

        internal static void Apply(ResourceSnapshot snapshot, RuntimeManagerHardwareStatus status, NvidiaTelemetrySample? cli)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(status);
            snapshot.CoreHardware = status;
            snapshot.GpuInventoryConflict = false;
            snapshot.SelectedNvidiaAdapterUnconfirmed = false;

            RuntimeAcceleratorProfile? profile = status.AcceleratorProfile;
            if (profile != null)
            {
                if (RequiresSelectedNvidiaInventory(profile))
                {
                    var current = CompleteDxgiInventory(status);
                    if (MatchSelectedWindowsNvidiaAdapter(current, profile) is null)
                    {
                        // An installed runtime or a second physical adapter
                        // does not corroborate the selected NVIDIA profile.
                        ClearGpuTelemetry(snapshot);
                        snapshot.SelectedNvidiaAdapterUnconfirmed = true;
                        snapshot.GpuBackendEligible = null;
                        snapshot.GpuAvailable = current?.Any(adapter => !adapter.IsSoftware) == true;
                        return;
                    }
                }
                // A normalized CPU profile does not make conflicting physical
                // observations agree. Capture the standalone evidence before
                // clearing its unattributed counters.
                if (!profile.GpuPresent && ConfirmsNoPhysicalAdapter(status))
                    snapshot.GpuInventoryConflict = snapshot.GpuAvailable && snapshot.GpuUsageMeasured;
                snapshot.GpuBackendEligible = profile.AcceleratorEligible;
                // If DXGI inventory failed, a genuine nvidia-smi reading still
                // proves physical presence (not executable backend eligibility).
                snapshot.GpuAvailable = profile.GpuPresent
                    || (snapshot.GpuAvailable && !status.GpuInventoryAvailable);
                snapshot.GpuMemoryIsShared = profile.SharedMemoryPrimary;
                snapshot.SharedGpuMemoryLimitMb = profile.SharedMemoryPrimary
                    ? Math.Max(0, profile.SharedSystemMemoryLimitBytes) / MiB : 0;

                if (!profile.GpuPresent)
                {
                    if (status.GpuInventoryAvailable) ClearGpuTelemetry(snapshot);
                    return;
                }

                string name = profile.AdapterName ?? string.Empty;
                NvidiaTelemetryRow? measured = profile.SharedMemoryPrimary ? null : MatchNvidiaUsage(snapshot, status, profile, cli);
                // A selected Core profile owns the display identity, even
                // if inventory cannot name the selected adapter.
                snapshot.GpuName = string.IsNullOrWhiteSpace(name) ? string.Empty : name;

                if (profile.SharedMemoryPrimary)
                {
                    // A previous nvidia-smi sample must not become a fake VRAM
                    // figure for the integrated adapter selected by Core.
                    snapshot.VramTotalMb = 0;
                    snapshot.VramUsedMb = 0;
                    snapshot.GpuUtilizationPercent = 0;
                    snapshot.GpuUsageMeasured = false;
                }
                else
                {
                    long dedicated = Math.Max(0, profile.DedicatedVideoMemoryBytes) / MiB;
                    // Unknown capacity for the selected adapter must not
                    // inherit an earlier sample's dedicated memory total.
                    snapshot.VramTotalMb = dedicated;
                    // Selected-adapter capacity is still available when telemetry
                    // cannot be safely attributed to it.
                    snapshot.GpuUsageMeasured = measured is not null;
                    snapshot.VramUsedMb = measured?.UsedMb ?? 0;
                    snapshot.GpuUtilizationPercent = measured?.Utilization ?? 0;
                }
                return;
            }

            // Older Core builds do not return AcceleratorProfile. Inventory can
            // describe physical capacity, but cannot certify backend eligibility.
            snapshot.GpuBackendEligible = null;
            var (adapter, shared) = (status.GpuAdapters ?? new())
                .Where(item => item is not null && !item.IsSoftware)
                .Select(item => (Adapter: item, Shared: GpuMemoryTopology.IsSharedMemoryPrimary(item)))
                // A firmware UMA reservation must not outrank an independent pool.
                .OrderByDescending(item => item.Shared ? 0 : Math.Max(0, item.Adapter.DedicatedVideoMemoryBytes))
                .ThenByDescending(item => item.Adapter.SharedSystemMemoryBytes)
                .FirstOrDefault();

            if (adapter == null)
            {
                if (ConfirmsNoPhysicalAdapter(status))
                {
                    // The unbound CLI observation and the complete DXGI inventory
                    // disagree. Neither identifies a current physical GPU here.
                    snapshot.GpuInventoryConflict = snapshot.GpuAvailable && snapshot.GpuUsageMeasured;
                    snapshot.GpuAvailable = false;
                    ClearGpuTelemetry(snapshot);
                }
                return;
            }
            snapshot.GpuAvailable = true;
            snapshot.GpuName = adapter.Name;
            snapshot.GpuMemoryIsShared = shared;
            snapshot.SharedGpuMemoryLimitMb = shared
                ? Math.Max(0, adapter.SharedSystemMemoryBytes) / MiB : 0;
            snapshot.VramTotalMb = shared ? 0 : Math.Max(0, adapter.DedicatedVideoMemoryBytes) / MiB;
            snapshot.VramUsedMb = 0;
            snapshot.GpuUtilizationPercent = 0;
            snapshot.GpuUsageMeasured = false;
        }

        internal static IReadOnlyList<GpuAdapterStatus>? CompleteDxgiInventory(RuntimeManagerHardwareStatus? status) =>
            status is { GpuInventoryAvailable: true, GpuInventorySource: "dxgi",
                GpuAdapters: { Count: <= MaximumGpuRows } adapters }
            && string.IsNullOrEmpty(status.GpuInventoryError)
            && adapters.All(adapter => adapter is not null && adapter.Index >= 0
                && adapter.DedicatedVideoMemoryBytes >= 0 && adapter.DedicatedSystemMemoryBytes >= 0
                && adapter.SharedSystemMemoryBytes >= 0)
            && adapters.Select(adapter => adapter.Index).Distinct().Count() == adapters.Count
                ? adapters : null;

        private static bool ConfirmsNoPhysicalAdapter(RuntimeManagerHardwareStatus? status) =>
            CompleteDxgiInventory(status)?.All(adapter => adapter.IsSoftware) == true;

        internal static bool RequiresSelectedNvidiaInventory(RuntimeAcceleratorProfile? profile) =>
            profile is { InventorySource: "dxgi", Vendor: "nvidia", Backend: "text-cuda" or "text-vulkan" };

        // This read-only status check joins the reported name/capacity to one
        // physical row in a complete snapshot, not to an active runtime or LUID.
        internal static GpuAdapterStatus? MatchSelectedWindowsNvidiaAdapter(
            IReadOnlyList<GpuAdapterStatus>? completeInventory, RuntimeAcceleratorProfile profile)
        {
            if (!RequiresSelectedNvidiaInventory(profile) || completeInventory is null
                || profile is not { GpuPresent: true, AcceleratorEligible: true, SharedMemoryPrimary: false,
                    DedicatedVideoMemoryBytes: > 0 }
                || NormalizedName(profile.AdapterName) is not { } expected)
                return null;

            GpuAdapterStatus? match = null;
            foreach (var adapter in completeInventory)
            {
                if (adapter.IsSoftware || adapter.VendorId != 0x10de) continue;
                if (NormalizedName(adapter.Name) is not { } actual) return null;
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) continue;
                if (match is not null || adapter.DedicatedVideoMemoryBytes != profile.DedicatedVideoMemoryBytes)
                    return null;
                match = adapter;
            }
            return match;
        }

        // Core only emits the root Windows metric after binding the counter to
        // the selected device. The client confirms that same status projection,
        // never promotes older nested usage, and makes no live inference claim.
        internal static int? ReadSelectedWindowsDedicatedUsage(RuntimeManagerHardwareStatus? status,
            IReadOnlyList<GpuAdapterStatus>? completeInventory) =>
            status is { DedicatedVramUsage: { Source: "windows-system-dedicated-usage", UsedMib: >= 0 and int used },
                AcceleratorProfile: { } profile }
            && MatchesSelectedDiscreteWindowsAdapter(completeInventory, profile)
            && used <= profile.DedicatedVideoMemoryBytes / MiB ? used : null;

        internal static bool HasConflictingSelectedWindowsVulkanCapacity(RuntimeManagerHardwareStatus? status) =>
            status?.AcceleratorProfile is { GpuPresent: true, AcceleratorEligible: true,
                SharedMemoryPrimary: false, DedicatedVideoMemoryBytes: > 0,
                InventorySource: "dxgi", Backend: "text-vulkan", Vendor: "amd" or "intel" } profile
            && CompleteDxgiInventory(status) is { } inventory
            && !MatchesSelectedDiscreteWindowsAdapter(inventory, profile);

        internal static bool MatchesSelectedDiscreteWindowsAdapter(IReadOnlyList<GpuAdapterStatus>? completeInventory,
            RuntimeAcceleratorProfile profile) =>
            !profile.SharedMemoryPrimary
            && MatchSelectedWindowsVulkanAdapter(completeInventory, profile) is { } physical
            && GpuMemoryTopology.IsNonNvidiaDiscreteMemoryTarget(physical);

        internal static GpuAdapterStatus? MatchSelectedWindowsVulkanAdapter(IReadOnlyList<GpuAdapterStatus>? completeInventory,
            RuntimeAcceleratorProfile profile)
        {
            if (completeInventory is null
                || profile is not { GpuPresent: true, AcceleratorEligible: true, InventorySource: "dxgi",
                    Backend: "text-vulkan", Vendor: "amd" or "intel" }
                || NormalizedName(profile.AdapterName) is not { } name)
                return null;

            uint vendor = profile.Vendor == "amd" ? 0x1002u : 0x8086u;
            var matching = completeInventory.Where(adapter => !adapter.IsSoftware && adapter.VendorId == vendor
                && string.Equals(NormalizedName(adapter.Name), name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return matching is [var physical]
                && GpuMemoryTopology.IsSharedMemoryPrimary(physical) == profile.SharedMemoryPrimary
                && (profile.SharedMemoryPrimary ? 0 : physical.DedicatedVideoMemoryBytes) == profile.DedicatedVideoMemoryBytes
                ? physical : null;
        }

        private static int? SelectedWindowsDedicatedUsage(ResourceSnapshot snapshot)
        {
            if (snapshot.GpuMemoryIsShared || snapshot.GpuInventoryConflict || !snapshot.GpuAvailable
                || snapshot.CoreHardware is not { AcceleratorProfile: { } profile } status
                || NormalizedName(profile.AdapterName) is not { } name
                || !string.Equals(NormalizedName(snapshot.GpuName), name, StringComparison.OrdinalIgnoreCase)
                || snapshot.VramTotalMb != profile.DedicatedVideoMemoryBytes / MiB)
                return null;

            return ReadSelectedWindowsDedicatedUsage(status, CompleteDxgiInventory(status));
        }

        private static void ClearGpuTelemetry(ResourceSnapshot snapshot)
        {
            snapshot.GpuName = string.Empty;
            snapshot.GpuMemoryIsShared = false;
            snapshot.SharedGpuMemoryLimitMb = 0;
            snapshot.VramTotalMb = 0;
            snapshot.VramUsedMb = 0;
            snapshot.GpuUtilizationPercent = 0;
            snapshot.GpuUsageMeasured = false;
        }

        public static string DescribeGpu(ResourceSnapshot snapshot, bool italian = false)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            string T(string en, string it) => italian ? it : en;
            if (snapshot.GpuInventoryConflict)
                return T("GPU observations disagree; current adapter and VRAM use not confirmed",
                    "Le rilevazioni GPU sono discordanti; adattatore attuale e utilizzo della VRAM non confermati");
            if (snapshot.SelectedNvidiaAdapterUnconfirmed)
                return T("Selected NVIDIA adapter and its memory are not confirmed by the current inventory",
                    "L’inventario attuale non conferma l’adattatore NVIDIA selezionato e la sua memoria");
            if (!snapshot.GpuAvailable)
                return ConfirmsNoPhysicalAdapter(snapshot.CoreHardware)
                    && snapshot.CoreHardware?.AcceleratorProfile?.GpuPresent != true
                    ? T("No GPU detected; CPU/RAM fallback", "Nessuna GPU rilevata; uso di CPU e RAM")
                    : T("GPU detection unavailable; adapter and VRAM use not confirmed",
                        "Rilevamento GPU non disponibile; adattatore e utilizzo della VRAM non confermati");

            var culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
            string name = string.IsNullOrWhiteSpace(snapshot.GpuName) ? "GPU" : snapshot.GpuName;
            string memory = snapshot.GpuMemoryIsShared
                ? snapshot.SharedGpuMemoryLimitMb > 0
                    ? T("up to ", "fino a ") + snapshot.SharedGpuMemoryLimitMb.ToString("N0", culture)
                        + T(" MiB shared system RAM (not VRAM)", " MiB di RAM di sistema condivisa (non VRAM)")
                    : T("shared system RAM (capacity unknown)", "RAM di sistema condivisa (capacità sconosciuta)")
                : snapshot.VramTotalMb > 0
                    ? snapshot.VramTotalMb.ToString("N0", culture) + T(" MiB dedicated VRAM", " MiB di VRAM dedicata")
                    : T("GPU memory capacity unknown", "Capacità della memoria GPU sconosciuta");
            string eligibility = snapshot.GpuBackendEligible == false
                ? T(" · no eligible local GPU backend; CPU fallback", " · nessun backend GPU locale idoneo; uso della CPU")
                : snapshot.GpuBackendEligible == null
                    ? T(" · backend eligibility not confirmed", " · idoneità del backend non confermata")
                    : string.Empty;
            return name + " · " + memory + eligibility;
        }

        internal static string DescribeDedicatedUsage(ResourceSnapshot snapshot, bool italian)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (!snapshot.GpuAvailable || snapshot.GpuInventoryConflict || snapshot.SelectedNvidiaAdapterUnconfirmed)
                return string.Empty;
            var culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
            if (snapshot.GpuUsageMeasured && !snapshot.GpuMemoryIsShared)
                return snapshot.VramUsedMb.ToString("N0", culture)
                    + (italian ? " MiB usati · " : " MiB used · ")
                    + snapshot.GpuUtilizationPercent.ToString(culture)
                    + (italian ? "% di utilizzo" : "% util");
            if (SelectedWindowsDedicatedUsage(snapshot) is int used)
            {
                string amount = used.ToString("N0", culture);
                return italian ? $"{amount} MiB di VRAM dedicata in uso (ultimo campione Core per l’adattatore, attività GPU non misurata)"
                    : $"{amount} MiB dedicated VRAM in use (last Core sample for the adapter, GPU activity not measured)";
            }
            return italian ? "utilizzo in tempo reale non disponibile" : "live usage unavailable";
        }
    }
}
