using System.Diagnostics;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Backend decision for Corporate Lite Offline: the bundled, hash-pinned llama.cpp Vulkan engine (GPU offload) when
/// it is present AND a usable, non-software adapter exists AND IT has not switched it off; otherwise the validated
/// bundled CPU engine, which stays the safe default. Everything here is pure (no process, no network, no install):
/// the caller launches, and on any Vulkan failure falls back to CPU and records why.
///
/// Memory stays fail-closed. A GPU offload never admits a model the CPU plan would refuse: the Vulkan plan uses the
/// same profile RAM ceiling (<see cref="CorporateCpuMemoryPlanner"/>) and adds the driver/compute overhead, because an
/// integrated GPU's "video memory" is ordinary system RAM. A model larger than what the adapter can address
/// (dedicated plus shared) is never offloaded.
/// </summary>
internal static class CorporateGpuBackendPolicy
{
    /// <summary>IT switch. "0", "false", "off", "no", "cpu" or "disabled" force CPU-only; anything else (or unset) allows Vulkan.</summary>
    internal const string DisableEnvironmentVariable = "PARUX_CORPORATE_GPU";

    /// <summary>How long a model that failed on Vulkan stays on CPU before Vulkan is tried again.</summary>
    internal static readonly TimeSpan FailureMemory = TimeSpan.FromMinutes(10);

    /// <summary>The Vulkan attempt must become healthy within this time or the launch falls back to CPU.</summary>
    internal static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(150);

    /// <summary>An adapter with less dedicated video memory than this is an integrated GPU sharing system RAM.</summary>
    internal const long IntegratedDedicatedCeilingBytes = 2L * 1024 * 1024 * 1024;
    internal const double IntegratedOverheadMib = 768;
    internal const double DiscreteOverheadMib = 384;

    internal enum Backend { Cpu, Vulkan }

    internal sealed record Decision(Backend Backend, string Reason, GpuAdapterStatus? Adapter = null)
    {
        internal bool UseVulkan => Backend == Backend.Vulkan;
    }

    /// <summary>
    /// "force", "integrated" or "always" also lets an INTEGRATED (shared-memory) GPU run the model. The default is the CPU
    /// there: on the Intel UHD reference PC the Vulkan offload measured 3.6 tok/s against 6.5 tok/s on the CPU engine
    /// (first reply 107 s versus 22 s). A discrete GPU keeps Vulkan by default.
    /// </summary>
    internal static bool AllowsIntegratedByEnvironment(string? value)
    {
        string v = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return v is "force" or "integrated" or "always";
    }

    private static readonly System.Text.RegularExpressions.Regex RdnaIntegratedName = new(
        @"\bRadeon(?:\s*\((?:TM|R)\)|\s*[™®])?\s+(?:Graphics\s+)?(?:(?:6[0-9]{2}|7[0-9]{2}|8[0-9]{2})M|8[0-9]{2}S)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// An integrated GPU that is fast enough to beat the CPU engine: AMD RDNA2/RDNA3/RDNA3.5 Radeon 660M-890M (the 760M and
    /// 780M of Ryzen 5/7/9 PRO 7000/8000 laptops). Measured on the Radeon 780M: Qwen3-4B Q4_K_M decodes at about 24-29
    /// tok/s on Vulkan (execution plan, 2026-11-21), several times the CPU engine. The 760M is the same architecture with
    /// fewer compute units; it is NOT measured here. Intel UHD/Gen9-11 and Radeon Vega iGPUs are not in this class (an
    /// Intel UHD measured 3.6 tok/s on Vulkan against 6.5 on the CPU engine).
    /// </summary>
    internal static bool IsCapableIntegrated(GpuAdapterStatus adapter) =>
        adapter.VendorId == 0x1002 && !string.IsNullOrWhiteSpace(adapter.Name) && RdnaIntegratedName.IsMatch(adapter.Name);

    internal static bool IsDisabledByEnvironment(string? value)
    {
        string v = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return v is "0" or "false" or "off" or "no" or "cpu" or "disabled";
    }

    internal static bool IsIntegrated(GpuAdapterStatus adapter) =>
        adapter.DedicatedVideoMemoryBytes < IntegratedDedicatedCeilingBytes;

    /// <summary>The best non-software adapter: discrete before integrated, then the most dedicated, then the most shared memory.</summary>
    internal static GpuAdapterStatus? PickAdapter(GpuInventoryStatus? inventory)
    {
        if (inventory is not { Available: true }) return null;
        return inventory.Adapters
            .Where(a => !a.IsSoftware && !string.IsNullOrWhiteSpace(a.Name) && a.VendorId != 0x1414 /* Microsoft Basic Render */)
            .OrderBy(a => IsIntegrated(a) ? 1 : 0)
            .ThenByDescending(a => a.DedicatedVideoMemoryBytes)
            .ThenByDescending(a => a.SharedSystemMemoryBytes)
            .FirstOrDefault();
    }

    /// <summary>The pure backend decision. A Corporate-only edition rule: the standard editions never reach this code.</summary>
    internal static Decision Decide(bool corporate, string? disableEnvironmentValue, bool vulkanRuntimePresent,
        GpuInventoryStatus? inventory, Func<GpuAdapterStatus, bool> recentlyFailed)
    {
        if (!corporate) return new Decision(Backend.Cpu, "Not a Corporate launch.");
        if (IsDisabledByEnvironment(disableEnvironmentValue))
            return new Decision(Backend.Cpu, DisableEnvironmentVariable + " disables GPU use; running on the CPU (IT policy).");
        if (!vulkanRuntimePresent)
            return new Decision(Backend.Cpu, "The bundled Vulkan runtime is not present; running on the CPU.");
        GpuAdapterStatus? adapter = PickAdapter(inventory);
        if (adapter is null)
            return new Decision(Backend.Cpu, "No usable GPU adapter was detected; running on the CPU.");
        if (recentlyFailed(adapter))
            return new Decision(Backend.Cpu, "Vulkan failed for this model on this or an unconfirmed adapter recently; running on the CPU until it is retried.");
        if (IsIntegrated(adapter) && !IsCapableIntegrated(adapter) && !AllowsIntegratedByEnvironment(disableEnvironmentValue))
            return new Decision(Backend.Cpu, "Only an older or entry-level integrated GPU (" + adapter.Name + ", shared memory) is present; such GPUs measured slower than the CPU engine, so the CPU is used. Set "
                + DisableEnvironmentVariable + "=force to try the GPU anyway.", adapter);
        return new Decision(Backend.Vulkan, "Vulkan adapter " + adapter.Name + (IsIntegrated(adapter) ? " (integrated, shared memory)" : " (discrete)") + ".", adapter);
    }

    /// <summary>Driver, command-buffer and compute-buffer overhead of a Vulkan offload on top of the CPU estimate.</summary>
    internal static double OverheadMib(GpuAdapterStatus adapter) =>
        IsIntegrated(adapter) ? IntegratedOverheadMib : DiscreteOverheadMib;

    private static double AdapterCapacityMib(GpuAdapterStatus adapter) =>
        (Math.Max(0, adapter.DedicatedVideoMemoryBytes) + (double)Math.Max(0, adapter.SharedSystemMemoryBytes))
        / 1048576d;

    /// <summary>
    /// RAM admission for the Vulkan launch. Same ceiling, same snapshot, same context ladder as the CPU plan, with the
    /// adapter overhead added to every candidate. Whatever lands in an iGPU's shared memory is counted against the same
    /// RAM budget, never on top of it. The result may use a smaller context than the CPU plan, or not fit at all, in
    /// which case the caller runs the (already admitted) CPU plan.
    /// </summary>
    internal static CorporateCpuMemoryPlanner.Plan PlanVulkan(SystemRamSnapshot? ram, double maxSystemRamPercent,
        long reclaimableOwnedTextBytes, Func<int, double> cpuEstimateMib, GpuAdapterStatus adapter)
    {
        double overhead = OverheadMib(adapter);
        return CorporateCpuMemoryPlanner.Select(ram, maxSystemRamPercent, reclaimableOwnedTextBytes, ctx =>
        {
            double estimate = cpuEstimateMib(ctx);
            return double.IsFinite(estimate) && estimate > 0 ? estimate + overhead : double.NaN;
        }, maximumFootprintMib: AdapterCapacityMib(adapter));
    }

    // A runtime failure on one graphics adapter is not a failure on a separately
    // observed adapter. A missing boot-local identity cannot prove a device change.
    private const int MaxRememberedFailures = 256;
    private static readonly object Gate = new();
    private readonly record struct FailureKey(string ModelPath, long? AdapterLuid);
    private static readonly Dictionary<FailureKey, long> FailedAt = new();

    private static long? ObservedLuid(GpuAdapterStatus adapter) =>
        adapter.DxgiLuid is long luid && luid != 0 ? luid : null;

    internal static void MarkFailed(string modelPath, GpuAdapterStatus adapter, long? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) return;
        var key = new FailureKey(modelPath.ToUpperInvariant(), ObservedLuid(adapter));
        lock (Gate)
        {
            long now = timestamp ?? Stopwatch.GetTimestamp();
            if (FailedAt.Count >= MaxRememberedFailures && !FailedAt.ContainsKey(key))
            {
                var earliest = FailedAt.MinBy(entry => entry.Value);
                FailedAt.Remove(earliest.Key);
            }
            FailedAt[key] = now;
        }
    }

    internal static bool RecentlyFailed(string modelPath, GpuAdapterStatus adapter, long? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) return false;
        string model = modelPath.ToUpperInvariant();
        long? adapterLuid = ObservedLuid(adapter);
        lock (Gate)
        {
            long now = timestamp ?? Stopwatch.GetTimestamp();
            bool Active(long recorded) => now >= recorded && Stopwatch.GetElapsedTime(recorded, now) < FailureMemory;
            if (adapterLuid is long luid)
            {
                // Both observed identities must be known to conclude that an older
                // failure belonged to a different device.
                return (FailedAt.TryGetValue(new FailureKey(model, luid), out long same) && Active(same))
                    || (FailedAt.TryGetValue(new FailureKey(model, null), out long unknown) && Active(unknown));
            }

            return FailedAt.Any(entry => entry.Key.ModelPath == model && Active(entry.Value));
        }
    }

    internal static void ResetForTests() { lock (Gate) FailedAt.Clear(); }
}
