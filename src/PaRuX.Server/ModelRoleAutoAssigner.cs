using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Scans models currently available on local disk at execution time and automatically maps
/// each role (standard, coding, reasoning, planner, reviewer, vision, uncensored, fast)
/// to the optimal local model based on capability detection and hardware fit.
/// </summary>
public static class ModelRoleAutoAssigner
{
    public static RoleAutoAssignResponse AutoAssignRoles(
        IReadOnlyList<ManagedModelInfo> availableModels,
        RuntimeManagerStatus? status,
        GpuInventoryStatus? inventory,
        IReadOnlyList<ModelBenchmarkSummary>? benchmarkSummaries = null)
    {
        var response = new RoleAutoAssignResponse();
        if (availableModels == null || availableModels.Count == 0)
        {
            var fallbackModels = new List<ManagedModelInfo>();
            if (File.Exists(LocalAiPaths.StandardModel))
            {
                var fi = new FileInfo(LocalAiPaths.StandardModel);
                fallbackModels.Add(new ManagedModelInfo { FileName = fi.Name, FilePath = fi.FullName, SizeBytes = fi.Length });
            }
            if (File.Exists(LocalAiPaths.SmallModel))
            {
                var fi = new FileInfo(LocalAiPaths.SmallModel);
                fallbackModels.Add(new ManagedModelInfo { FileName = fi.Name, FilePath = fi.FullName, SizeBytes = fi.Length });
            }
            if (fallbackModels.Count == 0)
            {
                response.Success = false;
                response.Summary = "No local models available on disk to assign to roles.";
                return response;
            }
            availableModels = fallbackModels;
        }

        RuntimeHardwareProfile? profile = status != null ? RuntimeHardwareProfileResolver.Resolve(status, inventory) : null;
        long vram = profile?.AcceleratorEligible == true ? profile.Value.DedicatedVideoMemoryBytes : 0;
        long ram = status?.RamTotalBytes ?? 0;

        var scoredModels = availableModels
            .Where(m => File.Exists(m.FilePath))
            .Select(m =>
            {
                var caps = FirstModelAdvisor.InferCapabilities(m.FileName, m.Alias, m.RepoId);
                var contentProfile = FirstModelAdvisor.InferContentProfile(m.FileName, m.Alias);
                var suitability = FirstModelAdvisor.Classify(m.SizeBytes, vram, ram);
                return new
                {
                    Model = m,
                    Capabilities = caps,
                    ContentProfile = contentProfile,
                    Suitability = suitability,
                    IsGpuFit = suitability == ModelSuitability.FitsOnGpu,
                    IsRamFit = suitability is ModelSuitability.FitsOnGpu or ModelSuitability.SplitWithRam or ModelSuitability.CpuOnly
                };
            })
            .Where(m => m.IsRamFit)
            .ToList();

        if (scoredModels.Count == 0)
        {
            response.Success = false;
            response.Summary = "Available local models exceed available system memory.";
            return response;
        }

        var standardPick = scoredModels
            .Where(m => m.ContentProfile == ModelContentProfileIds.Standard)
            .OrderByDescending(m => m.IsGpuFit)
            .ThenByDescending(m => m.Model.SizeBytes)
            .FirstOrDefault() ?? scoredModels.First();

        Assign(response, "standard", standardPick.Model, "Best general-chat fit for available hardware (" + standardPick.Suitability + ").");

        var codingPick = scoredModels
            .Where(m => m.Capabilities.Contains(ModelCapabilityIds.Coding) && m.ContentProfile == ModelContentProfileIds.Standard)
            .OrderByDescending(m => m.IsGpuFit)
            .ThenByDescending(m => m.Model.SizeBytes)
            .FirstOrDefault() ?? standardPick;
        Assign(response, "coding", codingPick.Model, codingPick == standardPick
            ? "Assigned standard model as general coding fallback."
            : "Specialized coding candidate matching available hardware.");

        var reasoningPick = scoredModels
            .Where(m => m.Capabilities.Contains(ModelCapabilityIds.Reasoning) && m.ContentProfile == ModelContentProfileIds.Standard)
            .OrderByDescending(m => m.IsGpuFit)
            .ThenByDescending(m => m.Model.SizeBytes)
            .FirstOrDefault() ?? standardPick;
        Assign(response, "reasoning", reasoningPick.Model, reasoningPick == standardPick
            ? "Assigned standard model as general reasoning fallback."
            : "Specialized multi-step reasoning candidate matching available hardware.");

        var visionPick = scoredModels
            .Where(m => m.Capabilities.Contains(ModelCapabilityIds.Vision))
            .OrderByDescending(m => m.IsGpuFit)
            .ThenByDescending(m => m.Model.SizeBytes)
            .FirstOrDefault();
        if (visionPick != null)
        {
            Assign(response, "vision", visionPick.Model, "Vision-language model candidate matching available hardware.");
        }

        var uncensoredPick = scoredModels
            .Where(m => m.ContentProfile == ModelContentProfileIds.Uncensored)
            .OrderByDescending(m => m.IsGpuFit)
            .ThenByDescending(m => m.Model.SizeBytes)
            .FirstOrDefault();
        if (uncensoredPick != null)
        {
            Assign(response, "uncensored", uncensoredPick.Model, "Explicit uncensored candidate matching available hardware.");
        }

        var fast = SelectFastRole(scoredModels.Where(m => m.ContentProfile == ModelContentProfileIds.Standard)
            .Select(m => (m.Model, m.IsGpuFit)).ToArray(), profile, inventory, benchmarkSummaries);
        if (fast.Model is { } fastPick)
            Assign(response, "fast", fastPick, fast.Reason);

        Assign(response, "planner", reasoningPick.Model, "Assigned reasoning specialist for planning and task decomposition.");
        Assign(response, "reviewer", codingPick.Model, "Assigned coding specialist for code reviews and audits.");

        response.Success = true;
        response.Summary = $"Automatically assigned {response.Assignments.Count} roles from {scoredModels.Count} available local models."
            + (response.Skipped.Count > 0 ? $" {response.Skipped.Count} role(s) were left unchanged (your own assignments are never replaced)." : string.Empty);
        return response;
    }

    internal readonly record struct FastRoleSelection(ManagedModelInfo? Model, double? SavedRate, bool TiedAtTop)
    {
        internal string Reason => (SavedRate, TiedAtTop) switch
        {
            (double rate, true) =>
                $"Tied for the highest saved llama-bench decode rate among fitting Standard files in the same recorded workload and device-label group ({rate:G4} tok/s); selected the smallest among the tied files. Not a current Chat test.",
            (double rate, false) =>
                $"Highest saved llama-bench decode rate among fitting Standard files in the same recorded workload and device-label group ({rate:G4} tok/s; not a current Chat test).",
            _ => "Smallest fitting Standard file (comparable speed unavailable) matching available hardware."
        };
    }

    /// <summary>Rank explicit Fast assignments only when every model in the best fit tier has
    /// comparable installed-file history for the selected adapter/backend. These are historical
    /// labels and file observations, not current runtime, driver, or cryptographic identity.</summary>
    internal static FastRoleSelection SelectFastRole(
        IReadOnlyList<(ManagedModelInfo Model, bool IsGpuFit)> standard,
        RuntimeHardwareProfile? profile, GpuInventoryStatus? inventory,
        IReadOnlyList<ModelBenchmarkSummary>? summaries)
    {
        if (standard.Count == 0) return default;
        bool gpuTier = standard.Any(row => row.IsGpuFit);
        var tier = standard.Where(row => row.IsGpuFit == gpuTier).Select(row => row.Model)
            .OrderBy(row => row.SizeBytes).ToArray();
        var fallback = new FastRoleSelection(tier[0], SavedRate: null, TiedAtTop: false);

        if (!gpuTier || tier.Length < 2 || summaries is null
            || profile is not { AcceleratorEligible: true, AdapterName: { Length: > 0 } adapterName, InventorySource: "dxgi" }
            || inventory is not { Available: true, Source: "dxgi", Error: null })
            return fallback;
        string? backend = profile.Value.Backend switch
        {
            "text-cuda" => "CUDA",
            "text-vulkan" => "Vulkan",
            _ => null
        };
        if (backend is null) return fallback;
        // A saved device label is not a physical adapter identity, and CUDA bench did not pin
        // a device. Reject mixed hardware or an incomplete, contradictory inventory rather
        // than attributing historical measurements by name inside a hybrid topology.
        GpuAdapterStatus[] observedAdapters = inventory.Adapters.Where(adapter => !adapter.IsSoftware).Take(2).ToArray();
        if (observedAdapters.Length != 1
            || observedAdapters[0] is not { DedicatedVideoMemoryBytes: > 0,
                DxgiLuid: not (null or 0), DeviceId: > 0 } observedAdapter
            || profile.Value.SelectedDxgiLuid != observedAdapter.DxgiLuid
            || profile.Value.SelectedDxgiDeviceId != observedAdapter.DeviceId
            || !string.Equals(observedAdapter.Name, adapterName, StringComparison.OrdinalIgnoreCase)
            || (backend == "CUDA" && observedAdapter.VendorId != 0x10DE)
            || (backend == "Vulkan" && observedAdapter.VendorId is not (0x10DE or 0x1002 or 0x8086)))
            return fallback;
        string hardware = backend + " | " + adapterName;

        var byPath = summaries.ToLookup(summary => summary.ModelPath, StringComparer.OrdinalIgnoreCase);
        var modelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var winner = fallback;
        string? cohortBuild = null;
        DateTime now = DateTime.UtcNow;
        foreach (ManagedModelInfo model in tier)
        {
            if (!modelPaths.Add(model.FilePath) || model.SplitSet is not null) return fallback;
            ModelBenchmarkSummary[] rows = byPath[model.FilePath].Take(2).ToArray();
            if (rows.Length != 1) return fallback;
            ModelBenchmarkSummary row = rows[0];
            if (row.AverageTokensPerSecond is not double observed || !double.IsFinite(observed) || observed <= 0
                || row is not { LastMeasuredUtc: { Kind: DateTimeKind.Utc } recorded, CompletedRunCount: > 0,
                    MeasuredGeneratedTokens: LlamaBenchRunner.DecodeWorkloadTokens,
                    MeasuredRepetitions: LlamaBenchRunner.DecodeWorkloadRepetitions }
                || recorded <= model.LastWriteTimeUtc || recorded > now
                || !ModelBenchmarkService.MatchesInstalledSpeedObservation(model, row)
                || !string.Equals(row.Backend, backend, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(row.HardwareKey, hardware, StringComparison.OrdinalIgnoreCase)
                || !IsSameOrdinaryFileObservation(model, row.ObservedInputFileStamp))
                return fallback;
            // An absent build label is not evidence that two measurements used
            // the same runner. Legacy rates remain available for inspection.
            if (string.IsNullOrWhiteSpace(row.ReportedBenchBuild)) return fallback;
            if (winner.SavedRate is null) cohortBuild = row.ReportedBenchBuild;
            else if (!string.Equals(cohortBuild, row.ReportedBenchBuild, StringComparison.Ordinal)) return fallback;
            if (winner.SavedRate is not double previous || observed > previous)
                winner = new FastRoleSelection(model, observed, TiedAtTop: false);
            else if (observed == previous)
                // Ascending size order already retained the smallest file at this rate.
                winner = winner with { TiedAtTop = true };
        }
        return winner;

        static bool IsSameOrdinaryFileObservation(ManagedModelInfo model, string? admittedStamp)
        {
            // The shared catalogue projection checked this custody before reporting
            // a historical rate. It has to survive one more local admission.
            if (admittedStamp is null) return false;
            try
            {
                var file = new FileInfo(model.FilePath);
                return ModelBenchmarkInput.ReadSingleFileObservation(file) == admittedStamp
                    && file.Length == model.SizeBytes && file.LastWriteTimeUtc == model.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
    }

    private static void Assign(RoleAutoAssignResponse response, string role, ManagedModelInfo model, string reason)
    {
        // Never replaces an override the user owns, and reports instead of swallowing failures.
        if (!LocalAiPaths.TrySetAutoAssignedRoleOverride(role, model.FilePath, out string? skipped))
        {
            response.Skipped.Add(role + ": " + skipped);
            return;
        }
        response.Assignments.Add(new RoleAutoAssignItem
        {
            Role = role,
            ModelPath = model.FilePath,
            ModelName = model.Alias ?? model.FileName,
            Reason = reason
        });
    }
}
