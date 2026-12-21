using System.Runtime.InteropServices;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record ExecutionResourceSnapshot(
    double? SystemRamUsedPercent,
    IReadOnlyList<GpuPerformanceTelemetryDto> Gpus,
    double SystemRamReclaimablePercent = 0);

internal sealed record ExecutionResourceDecision(
    bool Allowed,
    bool TelemetryComplete,
    double? SystemRamUsedPercent,
    double? MaximumVramUsedPercent,
    double? MaximumGpuTemperatureC,
    string Message)
{
    // Media may reclaim its own cached working set only for a RAM-only refusal.
    // Unknown/future refusal producers do not imply permission to evict.
    internal bool IsRamOnlyRefusal { get; init; }
}

/// <summary>
/// Measured admission guard for the resource limits carried by Execution Profiles. It consumes the
/// existing nvidia-smi telemetry service and OS physical-memory counters; it never fabricates GPU
/// temperature/VRAM data when a driver does not expose them. Unknown telemetry is explicit and does
/// not make AMD/iGPU/older-driver machines unusable, while every value that is known is enforced
/// fail-closed against the active profile.
///
/// Current VRAM occupancy is opt-in per call. A text-model swap must not be rejected just because
/// the old model is occupying memory that the swap itself will release; additive workloads such as
/// local training can request strict current-VRAM admission because they coexist with other loads.
/// </summary>
internal static class ExecutionResourceGuard
{
    public static async Task<ExecutionResourceDecision> CheckCurrentAsync(
        ModelExecutionProfile profile,
        bool enforceCurrentVram,
        CancellationToken ct,
        long reclaimableSystemRamBytes = 0,
        bool enforceCurrentSystemRam = true,
        IGpuPerformanceTelemetrySnapshotProvider? gpuTelemetryProvider = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ExecutionResourceBudget budget = profile.Budget
            ?? throw new InvalidDataException("Execution Profile contains no resource budget.");

        gpuTelemetryProvider ??= CachedGpuPerformanceTelemetrySnapshotProvider.Shared;
        GpuPerformanceTelemetrySnapshot? telemetry = enforceCurrentVram
            ? await gpuTelemetryProvider.GetSnapshotAsync(ct).ConfigureAwait(false)
            : await gpuTelemetryProvider.GetLatestForResourceGuardAsync(ct).ConfigureAwait(false);
        List<GpuPerformanceTelemetryDto> gpus = telemetry?.Devices.ToList() ?? new List<GpuPerformanceTelemetryDto>();
        SystemRamSnapshot? ram = TryGetSystemRamSnapshot();
        double? usedPercent = ram?.UsedPercent;
        ulong totalBytes = ram?.TotalBytes ?? 0;
        double reclaimablePercent = totalBytes > 0 && reclaimableSystemRamBytes > 0
            ? Math.Clamp(reclaimableSystemRamBytes * 100d / totalBytes, 0d, 100d)
            : 0d;
        return Evaluate(
            new ExecutionResourceSnapshot(usedPercent, gpus, reclaimablePercent),
            budget,
            enforceCurrentVram,
            enforceCurrentSystemRam);
    }

    internal static ExecutionResourceDecision Evaluate(
        ExecutionResourceSnapshot snapshot,
        ExecutionResourceBudget budget,
        bool enforceCurrentVram,
        bool enforceCurrentSystemRam = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(budget);
        ValidateBudget(budget);

        List<double> temperatures = snapshot.Gpus
            .Where(gpu => gpu.TemperatureC.HasValue && double.IsFinite(gpu.TemperatureC.Value))
            .Select(gpu => gpu.TemperatureC!.Value)
            .ToList();
        double? maxTemperature = temperatures.Count == 0 ? null : temperatures.Max();

        List<double> vramPercentages = snapshot.Gpus
            .Where(gpu => gpu.MemoryTotalMib is > 0 && gpu.MemoryUsedMib is >= 0)
            .Select(gpu => Math.Clamp(gpu.MemoryUsedMib!.Value * 100d / gpu.MemoryTotalMib!.Value, 0d, 100d))
            .ToList();
        double? maxVramUsed = vramPercentages.Count == 0 ? null : vramPercentages.Max();

        double? admissionRamUsed = snapshot.SystemRamUsedPercent.HasValue
            ? Math.Max(0d, snapshot.SystemRamUsedPercent.Value - snapshot.SystemRamReclaimablePercent)
            : null;

        var violations = new List<string>();
        // Refusing is right; refusing without saying what would clear the refusal leaves the person
        // stuck in front of a threshold they have no stated way to get under. The usual cause of
        // each of these is specific enough to name.
        var remedies = new List<string>();
        bool overRam = enforceCurrentSystemRam
            && admissionRamUsed.HasValue
            && admissionRamUsed.Value > budget.MaxSystemRamPercent;
        if (overRam)
        {
            string reclaimNote = snapshot.SystemRamReclaimablePercent > 0
                ? $" after excluding {snapshot.SystemRamReclaimablePercent:0.0}% held by the PaRuX runtime being replaced"
                : string.Empty;
            violations.Add($"system RAM {admissionRamUsed.GetValueOrDefault():0.0}% > {budget.MaxSystemRamPercent}%{reclaimNote}");
            remedies.Add(snapshot.SystemRamReclaimablePercent > 0
                ? "free memory used by other applications"
                : "free system memory by closing heavy applications or stopping any loaded model or media runtime in Runtime Manager");
        }
        if (maxTemperature.HasValue && maxTemperature.Value > budget.MaxGpuTemperatureC)
        {
            violations.Add($"GPU temperature {maxTemperature.Value:0.0}°C > {budget.MaxGpuTemperatureC}°C");
            remedies.Add("let the GPU cool down and start the job again");
        }
        if (enforceCurrentVram && maxVramUsed.HasValue && maxVramUsed.Value > budget.MaxVramPercent)
        {
            violations.Add($"GPU VRAM {maxVramUsed.Value:0.0}% > {budget.MaxVramPercent}%");
            remedies.Add("free video memory by stopping the runtime that currently holds it in Runtime Manager");
        }

        bool ramKnown = !enforceCurrentSystemRam || snapshot.SystemRamUsedPercent.HasValue;
        bool gpuTelemetryKnown = snapshot.Gpus.Count > 0;
        bool temperatureKnown = gpuTelemetryKnown && maxTemperature.HasValue;
        bool vramKnown = !enforceCurrentVram || (gpuTelemetryKnown && maxVramUsed.HasValue);

        var unknown = new List<string>();
        if (enforceCurrentSystemRam && !ramKnown) unknown.Add("system RAM usage");
        if (!gpuTelemetryKnown) unknown.Add("GPU telemetry");
        else
        {
            if (!temperatureKnown) unknown.Add("GPU temperature");
            if (enforceCurrentVram && !vramKnown) unknown.Add("GPU VRAM usage");
        }
        bool complete = unknown.Count == 0;

        if (violations.Count > 0)
        {
            return new ExecutionResourceDecision(
                false,
                complete,
                admissionRamUsed,
                maxVramUsed,
                maxTemperature,
                "Execution Profile resource admission rejected the workload: " + string.Join("; ", violations) + ". "
                + "To run it, " + string.Join("; ", remedies) + ".")
            {
                IsRamOnlyRefusal = overRam && violations.Count == 1
            };
        }

        string message = unknown.Count == 0
            ? "Execution Profile resource admission passed measured hardware guardrails."
            : "Execution Profile resource admission passed all available measurements; unavailable telemetry: "
                + string.Join(", ", unknown) + ".";
        return new ExecutionResourceDecision(
            true,
            complete,
            admissionRamUsed,
            maxVramUsed,
            maxTemperature,
            message);
    }

    private static void ValidateBudget(ExecutionResourceBudget budget)
    {
        if (budget.MaxGpuTemperatureC is < 60 or > 95)
            throw new InvalidDataException("Execution Profile GPU temperature guard must be between 60 and 95°C.");
        if (budget.MaxSystemRamPercent is < 40 or > 98)
            throw new InvalidDataException("Execution Profile system RAM guard must be between 40 and 98 percent.");
        if (budget.MaxVramPercent is < 40 or > 99)
            throw new InvalidDataException("Execution Profile VRAM guard must be between 40 and 99 percent.");
    }

    internal static double? TryGetSystemRamUsedPercent() => TryGetSystemRamSnapshot()?.UsedPercent;

    internal static SystemRamSnapshot? TryGetSystemRamSnapshot()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatusEx();
                if (!GlobalMemoryStatusEx(status)) return null;
                (ulong? commitAvailable, ulong? kernel) = TryGetWindowsCommitInfo();
                // GlobalMemoryStatusEx reports the page-file figure the CURRENT process may still commit, which is never
                // above the system-wide headroom; use it only when GetPerformanceInfo is unavailable.
                return SystemRamSnapshot.TryCreate(status.TotalPhys, status.AvailPhys,
                    commitAvailable ?? status.AvailPageFile, kernel);
            }

            if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
            {
                long? totalKib = null;
                long? availableKib = null;
                foreach (string line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) totalKib = ParseMemInfoKib(line);
                    else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) availableKib = ParseMemInfoKib(line);
                    if (totalKib.HasValue && availableKib.HasValue) break;
                }
                if (totalKib is > 0 && availableKib is >= 0 && availableKib.Value <= totalKib.Value)
                    return SystemRamSnapshot.TryCreate(
                        checked((ulong)totalKib.Value * 1024UL),
                        checked((ulong)availableKib.Value * 1024UL));
            }
        }
        catch { }
        return null;
    }

    private static (ulong? CommitAvailable, ulong? Kernel) TryGetWindowsCommitInfo()
    {
        try
        {
            var info = new PerformanceInformation();
            info.Size = (uint)Marshal.SizeOf<PerformanceInformation>();
            if (!GetPerformanceInfo(out info, info.Size) || info.PageSize == 0) return (null, null);
            ulong page = (ulong)info.PageSize;
            ulong commitFree = info.CommitLimit > info.CommitTotal ? (ulong)(info.CommitLimit - info.CommitTotal) : 0UL;
            return (commitFree * page, (ulong)(info.KernelPaged + info.KernelNonpaged) * page);
        }
        catch { return (null, null); }
    }

    private static long? ParseMemInfoKib(string line)
    {
        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], out long value) && value >= 0 ? value : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MemoryStatusEx
    {
        public uint Length = (uint)Marshal.SizeOf<MemoryStatusEx>();
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PerformanceInformation info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx buffer);
}
