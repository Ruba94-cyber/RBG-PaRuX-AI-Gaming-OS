using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>The text runtime actually in use: which backend, its build tag and its real ownership.</summary>
internal sealed record ResolvedTextRuntime(string Backend, InstalledRuntime Runtime);

/// <summary>A newer-build observation for one installed text backend (read-only; nothing is downloaded).</summary>
internal sealed record RuntimeUpdateObservation(string Backend, string? InstalledTag, string LatestTag, ComponentOwnership Ownership);

internal static class InstalledRuntimeResolver
{
    private static readonly (string ComponentId, string Backend)[] Order =
    {
        ("llama-server-cuda", "text-cuda"),
        ("llama-server-vulkan", "text-vulkan")
    };

    /// <summary>First detected llama.cpp component, with the ownership the component inventory reports and the
    /// per-backend active build tag. Null when no text runtime is installed.</summary>
    internal static ResolvedTextRuntime? Resolve(IReadOnlyList<ComponentStatus> components, Func<string, string?> activeTag)
    {
        foreach ((string id, string backend) in Order)
        {
            ComponentStatus? c = components.FirstOrDefault(x => x.Id == id && x.Detected);
            if (c is not null) return new ResolvedTextRuntime(backend, new InstalledRuntime(activeTag(backend), c.Ownership, c.Path));
        }
        return null;
    }

    // A detected CUDA package is not evidence that a different installed
    // backend would be selected. Keep the existing update resolver separate.
    internal static InstalledRuntime? ResolveForStarter(IReadOnlyList<ComponentStatus> components, Func<string, string?> activeTag)
    {
        var detected = components.Where(x => x.Detected && x.Id is
            "llama-server-cuda" or "llama-server-vulkan" or "llama-server-cpu").Take(4).ToArray();
        if (detected.Length == 0) return null;
        if (detected.Length > 1)
            return new(null, ComponentOwnership.SYSTEM_DETECTED)
            {
                AmbiguousAdvicePackage = true,
                UnselectedManagedAdviceExecutables = CaptureDistinctManagedAdvicePackages(detected)
            };
        ComponentStatus component = detected[0];
        string? backend = component.Id switch
        {
            "llama-server-cuda" => "text-cuda",
            "llama-server-vulkan" => "text-vulkan",
            _ => null
        };
        bool managed = component.Ownership == ComponentOwnership.PARUX_MANAGED;
        return new(managed && backend is not null ? activeTag(backend) : null, component.Ownership, component.Path)
        { UniqueManagedAdvicePackage = managed };
    }

    private static IReadOnlyList<string>? CaptureDistinctManagedAdvicePackages(IReadOnlyList<ComponentStatus> detected)
    {
        if (detected.Count > 3) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var executables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packages = new List<string>(detected.Count);
        foreach (ComponentStatus item in detected)
        {
            // The companion scan is limited to already detected PaRuX-managed
            // packages. An external runtime or partial inventory is still ambiguous.
            if (item.Ownership != ComponentOwnership.PARUX_MANAGED || !ids.Add(item.Id)
                || string.IsNullOrWhiteSpace(item.Path)) return null;
            string? local;
            try { local = CorporateModelImportPolicy.GetApprovedLocalPath(item.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or System.Security.SecurityException or NotSupportedException) { return null; }
            if (local is null
                || !string.Equals(Path.GetFileName(local), "llama-server.exe", StringComparison.OrdinalIgnoreCase)
                || Path.GetDirectoryName(local) is not { } directory
                || !executables.Add(local) || !directories.Add(directory)) return null;
            packages.Add(local);
        }

        return packages.AsReadOnly();
    }
}

/// <summary>Pure ranking of discovery candidates against the current hardware. It states its criterion
/// (hardware fit versus what is installed) and never presents popularity or recency as quality.</summary>
internal static class MaintenanceCandidateRanker
{
    /// <summary>Per lane (standard/uncensored) and per capability.</summary>
    internal const int MaxPerLaneCapability = 5;
    internal const int MaxProposals = MaxPerLaneCapability * 8;
    internal const string Label = "candidate, not validated";

    internal static List<MaintenanceProposal> Rank(
        IReadOnlyList<ModelDiscoveryCandidate> candidates,
        IReadOnlyList<ManagedModelInfo> installed,
        HardwareSnapshot hardware,
        IReadOnlyDictionary<string, string> alreadyProposed, DateTime observedUtc)
    {
        // The persisted inventory fingerprint tracks changes; it is not executable memory.
        // In particular, DXGI can report reservations on UMA or retain rows on a failed read.
        long ram = Math.Max(0, hardware.SystemRamBytes);
        long usableRam = FirstModelAdvisor.ResolveUsableSystemRamBytes(ram, hardware.RuntimeStatus?.RamAvailableBytes);
        RuntimeHardwareProfile? profile = hardware is
            { RuntimeStatus: { } status, Gpu: { Available: true, Error: null or "" } inventory }
            ? RuntimeHardwareProfileResolver.Resolve(status, inventory, ram)
            : null;
        bool shared = profile is { AcceleratorEligible: true, SharedMemoryPrimary: true };
        long acceleratorBytes = profile is not { AcceleratorEligible: true } eligible ? 0
            : shared ? Math.Min(eligible.SharedSystemMemoryLimitBytes, usableRam) : eligible.DedicatedVideoMemoryBytes;
        ModelSuitability Fit(long size) => FirstModelAdvisor.Classify(size, acceleratorBytes, ram, shared, usableRam);
        InstalledRuntime? runtime = hardware.Runtime;

        var installedFits = installed
            .Where(m => !m.FileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
            .Select(m => (Lane: ModelLaneClassifier.Assign(m.RepoId, m.FileName, null).Lane,
                          Cap: FirstModelAdvisor.InferCapabilities(m.FileName, repoId: m.RepoId),
                          Fit: Fit(m.SizeBytes)))
            .ToList();

        var scored = new List<(ModelDiscoveryCandidate C, ModelSuitability Fit, string Cap, string Reason, int Cohort, ModelLaneAssignment Lane)>();
        foreach (ModelDiscoveryCandidate c in candidates)
        {
            if (c.Disposition != "active" || c.IgnoredUtc is not null || c.LastSeenUtc != observedUtc) continue;
            if (alreadyProposed.TryGetValue(c.Key, out string? rev) && rev == c.Revision) continue;
            // These are optional hardware-fit suggestions, not the manual Discover inventory.
            // Unknown access or terms require review before a model is suggested by default.
            // Compare whole runnable files, never the size of one shard of a split model.
            if (!c.PublicUngatedVerified
                || ModelLicenseReviewRules.RequiresReview(c.DeclaredLicense, metadataRetrieved: true)
                || c.DeclaredSizeBytes is not > 0
                || !VerifiedDownload.IsValidSha256(c.DeclaredSha256)) continue;
            string file = Path.GetFileName(c.RepoFilePath);
            if (file.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
                || GgufFileNaming.TryParseSplitPart(file, out _)) continue;

            ModelSuitability fit = Fit(c.DeclaredSizeBytes.Value);
            int rank = FitRank(fit);
            if (rank >= 99) continue; // too large / unknown: never proposed

            ModelLaneAssignment lane = ModelLaneClassifier.Assign(c.RepoId, file, c.DeclaredTags);
            List<string> capabilities = FirstModelAdvisor.InferCapabilities(file, repoId: c.RepoId, tags: c.DeclaredTags);
            // This proposal lane runs text candidates. Do not turn a RAG-only
            // model or an explicit incompatible publisher task into Chat coverage.
            if (!capabilities.Contains(ModelCapabilityIds.GeneralChat)
                || !GeneralChatPublisherPipeline.AllowsGeneralChat(c.DeclaredPipelineTag)) continue;
            string cap = PrimaryCapability(capabilities);
            // This catalogue contains one text GGUF, not an observed compatible
            // companion. Keep manual discovery but do not suggest it as Vision.
            if (cap == ModelCapabilityIds.Vision) continue;
            // An alternate cannot cover a Standard capability, or vice versa.
            // A display alias is not metadata about an installed model.
            ModelSuitability installedFit = installedFits
                .Where(i => i.Lane == lane.Lane && i.Cap.Contains(cap))
                .Select(i => i.Fit).OrderBy(FitRank).FirstOrDefault();
            int bestInstalled = FitRank(installedFit);
            if (rank >= bestInstalled) continue; // does not beat what is installed on the stated criterion

            string reason = bestInstalled >= 99
                ? $"Criterion: hardware fit. No comparable installed model covers {cap} in this lane; this candidate is estimated to {Describe(fit, shared)}."
                : $"Criterion: hardware fit. Estimated to {Describe(fit, shared)}, better than the best installed {cap} model ({Describe(installedFit, shared)}).";
            int cohort = ModelDiscoveryObservation.HasRevisionBoundTrending(c) ? 0
                : c.DiscoveryCohorts.Any(x => x is "new" or "recently_updated") ? 1 : 2;
            if (cohort == 0) reason += " Listed in Hugging Face Trending, not a local quality or speed result.";
            scored.Add((c, fit, cap, reason, cohort, lane));
        }

        var result = new List<MaintenanceProposal>();
        // Each lane keeps its own bounded list per capability. Publisher signals break
        // equal-fit ties only; they never override hardware fit or stand in for local evidence.
        var ranked = scored
            .GroupBy(x => (x.Lane.Lane, x.Cap))
            .OrderBy(g => g.Key.Lane == ModelLaneClassifier.Standard ? 0 : 1).ThenBy(g => g.Key.Cap, StringComparer.Ordinal)
            .SelectMany(g => g.OrderBy(x => FitRank(x.Fit)).ThenBy(x => x.Cohort)
                .ThenByDescending(x => x.C.PublisherUpdatedUtc is { } updated && updated <= observedUtc ? updated : DateTime.MinValue)
                .ThenByDescending(x => Math.Max(0, x.C.PublisherDownloads ?? 0))
                .ThenBy(x => x.C.Key, StringComparer.Ordinal).Take(MaxPerLaneCapability));
        foreach (var s in ranked)
        {
            ModelRuntimeAssessment rt = ModelRuntimeRequirements.Evaluate(
                s.C.RepoId, s.C.DeclaredArchitecture, runtime?.BuildTag, runtime?.Ownership ?? ComponentOwnership.SYSTEM_DETECTED,
                runtime?.Directory);
            bool needsRuntime = rt.Verdict is RuntimeRequirementVerdict.NeedsRuntimeUpdate or RuntimeRequirementVerdict.NeedsUserAction;
            string reason = needsRuntime ? s.Reason + " Needs runtime update before use: " + rt.Message : s.Reason;
            result.Add(new MaintenanceProposal
            {
                Kind = needsRuntime ? "candidate_needs_runtime_update" : "new_candidate",
                Key = s.C.Key,
                Repo = s.C.RepoId,
                Revision = s.C.Revision,
                RepoFilePath = s.C.RepoFilePath,
                PublisherSha256 = s.C.DeclaredSha256,
                PublisherObservedUtc = s.C.LastSeenUtc,
                Cohorts = s.C.DiscoveryCohorts.Take(4).ToList(),
                SizeBytes = s.C.DeclaredSizeBytes,
                FitClass = shared ? s.Fit switch
                {
                    ModelSuitability.FitsOnGpu => "FitsSharedGpu",
                    ModelSuitability.SplitWithRam => "SharedGpuWithRam",
                    _ => s.Fit.ToString()
                } : s.Fit.ToString(),
                License = s.C.DeclaredLicense,
                Capability = s.Cap,
                Lane = s.Lane.Lane,
                LaneEvidence = s.Lane.Evidence,
                Reason = Clip(reason),
                Detail = Label + ". " + Clip(reason) + (needsRuntime ? "" : " Review in Model Hub before any download.")
            });
        }
        return result;
    }

    internal static int FitRank(ModelSuitability fit) => fit switch
    {
        ModelSuitability.FitsOnGpu => 0,
        ModelSuitability.SplitWithRam => 1,
        ModelSuitability.CpuOnly => 2,
        _ => 99
    };

    private static string Describe(ModelSuitability fit, bool shared) => fit switch
    {
        ModelSuitability.FitsOnGpu => shared ? "fit inside the accelerator's shared system-RAM limit" : "fit in dedicated GPU memory",
        ModelSuitability.SplitWithRam => shared ? "fit in system RAM with a shared-memory accelerator" : "need a GPU/RAM split",
        ModelSuitability.CpuOnly => "fit the conservative system-RAM budget (CPU estimate only)",
        _ => "not fit this machine"
    };

    private static string PrimaryCapability(List<string> caps) =>
        caps.Contains(ModelCapabilityIds.Coding) ? ModelCapabilityIds.Coding
        : caps.Contains(ModelCapabilityIds.Vision) ? ModelCapabilityIds.Vision
        : caps.Contains(ModelCapabilityIds.Reasoning) ? ModelCapabilityIds.Reasoning
        : ModelCapabilityIds.GeneralChat;

    private static string Clip(string v) => v.Length <= 300 ? v : v[..300];
}
