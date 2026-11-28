using System.Globalization;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

internal sealed class FirstModelAdvisorContext
{
    public RuntimeManagerStatus? Status { get; init; }
    public GpuInventoryStatus? Inventory { get; init; }
    public IEnumerable<ManagedModelInfo>? LocalModels { get; init; }
    public InstalledRuntime? Runtime { get; init; }
    public IReadOnlyList<RecommendedModel>? Catalog { get; init; }
    public ModelDiscoveryCatalog? DiscoveryCatalog { get; init; }
    public MediaCatalogue? MediaCatalogue { get; init; }
    public AiStorageBudgetStatus? StorageBudget { get; init; }
    public IReadOnlyDictionary<string, double>? MeasuredTokensPerSecondByPath { get; init; }
    public IReadOnlyDictionary<string, string>? AssignedRolesByPath { get; init; }
    public bool IsStoreEdition { get; init; }
    public bool OfflineMode { get; init; }
    public bool ComfyUiInstalled { get; init; } = true;
    public bool SpeechEngineInstalled { get; init; } = true;
    public bool OnnxRetrievalInstalled { get; init; } = true;
}

/// <summary>
/// Unified, hardware-aware model advisor for onboarding, Model Hub, and role assignment.
/// Evaluates local installed models, curated seeds, live Hugging Face discovery candidates,
/// and media/RAG/audio/video capabilities against detected GPU/VRAM/UMA/RAM/disk/backend/Store
/// constraints while keeping compatibility estimates strictly separate from measured quality/speed.
/// </summary>
public static class FirstModelAdvisor
{
    private const double RuntimeOverheadFactor = 1.25;
    private const long Gib = 1024L * 1024 * 1024;
    private const long Mib = 1024L * 1024;

    public static GpuAdapterStatus? SelectPrimaryAdapter(IEnumerable<GpuAdapterStatus>? adapters) =>
        adapters?
            .Where(adapter => !adapter.IsSoftware && adapter.DedicatedVideoMemoryBytes > 0)
            .OrderByDescending(adapter => adapter.DedicatedVideoMemoryBytes)
            .FirstOrDefault();

    public static ModelSuitability Classify(long modelBytes, long vramBytes, long ramBytes)
        => Classify(modelBytes, vramBytes, ramBytes, sharedMemoryPrimary: false);

    private static ModelSuitability Classify(
        long modelBytes, long acceleratorMemoryBytes, long ramBytes, bool sharedMemoryPrimary,
        long? usableSystemRamOverride = null)
    {
        if (modelBytes <= 0) return ModelSuitability.Unknown;

        long needed = (long)(modelBytes * RuntimeOverheadFactor);
        long usableRam = usableSystemRamOverride.HasValue
            ? Math.Max(0, usableSystemRamOverride.Value)
            : RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(Math.Max(0, ramBytes));

        if (acceleratorMemoryBytes > 0 && needed <= acceleratorMemoryBytes) return ModelSuitability.FitsOnGpu;
        if (sharedMemoryPrimary)
        {
            if (acceleratorMemoryBytes > 0 && needed <= usableRam) return ModelSuitability.SplitWithRam;
            return ModelSuitability.TooLarge;
        }
        if (acceleratorMemoryBytes > 0 && needed <= acceleratorMemoryBytes + usableRam) return ModelSuitability.SplitWithRam;
        if (needed <= usableRam) return ModelSuitability.CpuOnly;
        return ModelSuitability.TooLarge;
    }

    public static FirstModelAdvice Advise(RuntimeManagerHardwareStatus? hardware)
    {
        RuntimeAcceleratorProfile? accelerator = hardware?.AcceleratorProfile;
        if (accelerator != null)
        {
            long ramBytes = Math.Max(0, hardware?.RamTotalBytes ?? accelerator.SystemRamBytes);
            bool sharedMemoryPrimary = accelerator.AcceleratorEligible && accelerator.SharedMemoryPrimary;
            long usableRamBytes = Math.Max(0, accelerator.UsableSystemRamBytes
                ?? RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(ramBytes));
            long acceleratorMemoryBytes = !accelerator.AcceleratorEligible
                ? 0
                : sharedMemoryPrimary
                    ? Math.Min(Math.Max(0, accelerator.SharedSystemMemoryLimitBytes), usableRamBytes)
                    : Math.Max(0, accelerator.DedicatedVideoMemoryBytes);
            return AdviseCore(
                acceleratorMemoryBytes,
                ramBytes,
                accelerator.AdapterName ?? string.Empty,
                sharedMemoryPrimary,
                usableRamBytes,
                accelerator.GpuPresent,
                accelerator.AcceleratorEligible,
                null);
        }

        GpuAdapterStatus? largest = SelectPrimaryAdapter(hardware?.GpuAdapters);
        long vram = largest?.DedicatedVideoMemoryBytes ?? 0;
        string gpuName = largest?.Name ?? string.Empty;

        if (vram <= 0)
        {
            vram = hardware?.GpuLargestDedicatedVideoMemoryBytes ?? 0;
            if (vram <= 0 && hardware is { VramTotalMib: > 0 })
                vram = (long)hardware.VramTotalMib * Mib;
            gpuName = string.Empty;
        }

        long hostRam = Math.Max(0, hardware?.RamTotalBytes ?? 0);
        return AdviseCore(vram, hostRam, gpuName,
            sharedMemoryPrimary: false,
            usableSystemRamOverride: RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(hostRam),
            physicalGpuPresent: vram > 0,
            acceleratorEligible: true,
            null);
    }

    public static FirstModelAdvice Advise(RuntimeManagerStatus? status, GpuInventoryStatus? inventory,
        IEnumerable<ManagedModelInfo>? availableLocalModels = null, InstalledRuntime? runtime = null)
        => Advise(new FirstModelAdvisorContext
        {
            Status = status,
            Inventory = inventory,
            LocalModels = availableLocalModels,
            Runtime = runtime
        });

    internal static FirstModelAdvice Advise(FirstModelAdvisorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Status == null)
        {
            return AdviseCore(0, 0, string.Empty, false, null, false, true, context);
        }

        RuntimeHardwareProfile profile = RuntimeHardwareProfileResolver.Resolve(context.Status, context.Inventory);
        long acceleratorMemoryBytes = !profile.AcceleratorEligible
            ? 0
            : profile.SharedMemoryPrimary
                ? Math.Min(profile.SharedSystemMemoryLimitBytes, profile.UsableSystemRamBytes)
                : profile.DedicatedVideoMemoryBytes;

        return AdviseCore(
            acceleratorMemoryBytes,
            Math.Max(0, context.Status.RamTotalBytes),
            profile.AdapterName ?? string.Empty,
            profile.AcceleratorEligible && profile.SharedMemoryPrimary,
            profile.UsableSystemRamBytes,
            profile.GpuPresent,
            profile.AcceleratorEligible,
            context);
    }

    public static FirstModelAdvice Advise(long vram, long ram, string gpuName,
        IEnumerable<ManagedModelInfo>? availableLocalModels = null, InstalledRuntime? runtime = null,
        IReadOnlyList<RecommendedModel>? catalog = null)
        => AdviseCore(vram, ram, gpuName, sharedMemoryPrimary: false, usableSystemRamOverride: null,
            physicalGpuPresent: vram > 0, acceleratorEligible: true,
            new FirstModelAdvisorContext
            {
                LocalModels = availableLocalModels,
                Runtime = runtime,
                Catalog = catalog
            });

    private static FirstModelAdvice AdviseCore(
        long vram,
        long ram,
        string gpuName,
        bool sharedMemoryPrimary,
        long? usableSystemRamOverride,
        bool physicalGpuPresent,
        bool acceleratorEligible,
        FirstModelAdvisorContext? context)
    {
        var candidates = new List<FirstModelCandidate>();
        var seenRepoAndQuant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool isStore = context?.IsStoreEdition ?? false;
        bool offline = context?.OfflineMode ?? false;
        AiStorageBudgetStatus? storage = context?.StorageBudget;
        long? freeDisk = storage?.DestinationFreeBytes;
        long? quotaHeadroom = storage?.QuotaHeadroomBytes;

        // 1. Already-installed local GGUF models (never force downloads when a fitting local model exists).
        if (context?.LocalModels != null)
        {
            foreach (ManagedModelInfo local in context.LocalModels)
            {
                if (local.SizeBytes <= 0 || string.IsNullOrWhiteSpace(local.FilePath)) continue;
                string fileNameWithoutExt = Path.GetFileNameWithoutExtension(local.FileName);
                string id = "local:" + fileNameWithoutExt;
                string title = (local.Alias ?? fileNameWithoutExt) + " (Installed)";
                List<string> caps = InferCapabilities(local.FileName, local.Alias, local.RepoId);
                string contentProfile = InferContentProfile(local.FileName, local.Alias, local.RepoId);
                string quant = string.IsNullOrWhiteSpace(local.Quantization)
                    ? GgufFileNaming.QuantizationOrUnknown(local.FileName) : local.Quantization;

                double? measuredTps = local.LastBenchmarkTokensPerSecond;
                if (measuredTps is null && context.MeasuredTokensPerSecondByPath != null
                    && context.MeasuredTokensPerSecondByPath.TryGetValue(local.FilePath, out double foundTps) && foundTps > 0)
                    measuredTps = foundTps;

                string? assignedRole = null;
                bool isAssigned = context.AssignedRolesByPath != null
                    && context.AssignedRolesByPath.TryGetValue(local.FilePath, out assignedRole);

                RecommendedModel rec = new()
                {
                    Id = id,
                    Title = title,
                    Category = "Installed local model",
                    Description = "Available on disk: " + local.FilePath,
                    HuggingFaceRepoId = local.RepoId ?? string.Empty,
                    ApproxParams = ExtractParamHint(local.FileName),
                    QuantHint = quant,
                    CapabilityIds = caps,
                    ContentProfileId = contentProfile,
                    EstimatedSizeBytes = local.SizeBytes,
                    EstimatedRuntimeMemoryFactor = 1.15,
                    SourceKind = "installed",
                    HasVisionProjector = !string.IsNullOrWhiteSpace(local.ProjectorFileName),
                    SizeBasis = "exact_local_file",
                    RequiredBackend = "text"
                };

                if (!string.IsNullOrWhiteSpace(local.RepoId))
                    seenRepoAndQuant.Add(local.RepoId + "|" + quant);

                FirstModelCandidate candidate = BuildCandidate(
                    rec, vram, ram, gpuName, sharedMemoryPrimary, usableSystemRamOverride,
                    context?.Runtime, storage, isStore, true, isAssigned, assignedRole,
                    measuredTps, isLocalFile: true, context);
                if (candidate.Rank > 0) candidate.Rank += 1000;
                candidates.Add(candidate);
            }
        }

        // 2. Curated seeds.
        foreach (RecommendedModel model in context?.Catalog ?? RecommendedModelsService.List)
        {
            string quantKey = model.HuggingFaceRepoId + "|" + GgufFileNaming.QuantizationOrUnknown(model.QuantHint);
            seenRepoAndQuant.Add(quantKey);
            candidates.Add(BuildCandidate(
                model, vram, ram, gpuName, sharedMemoryPrimary, usableSystemRamOverride,
                context?.Runtime, storage, isStore, isInstalled: false, isAssigned: false, assignedRole: null,
                measuredTps: null, isLocalFile: false, context));
        }

        // 3. Live Hugging Face discovery candidates (non-ignored, active, sized GGUFs).
        if (context?.DiscoveryCatalog?.Candidates != null)
        {
            foreach (ModelDiscoveryCandidate disc in context.DiscoveryCatalog.Candidates
                         .Where(c => c.Disposition == "active" && c.DeclaredSizeBytes is > 0)
                         .OrderByDescending(c => c.DiscoveryCohorts.Contains("popular") ? 1 : 0)
                         .ThenBy(c => c.RepoId, StringComparer.OrdinalIgnoreCase)
                         .Take(40))
            {
                string quant = GgufFileNaming.QuantizationOrUnknown(disc.RepoFilePath);
                if (string.Equals(quant, "unknown", StringComparison.OrdinalIgnoreCase)) continue;
                // Keep reasonable quants for candidate discovery (IQ4_XS..Q6_K)
                if (QuantLadderPolicy.NominalBitsPerWeight(quant) is < 4.2 or > 7.0) continue;
                string key = disc.RepoId + "|" + quant;
                if (!seenRepoAndQuant.Add(key)) continue;

                List<string> caps = InferCapabilities(disc.RepoFilePath, null, disc.RepoId, disc.DeclaredTags);
                string lane = ModelLaneClassifier.Assign(disc.RepoId, disc.RepoFilePath, disc.DeclaredTags).Lane;
                string shortName = disc.RepoId.Split('/').Last().Replace("-GGUF", string.Empty, StringComparison.OrdinalIgnoreCase);

                RecommendedModel rec = new()
                {
                    Id = "disc:" + disc.Key[..Math.Min(12, disc.Key.Length)],
                    Title = shortName + " (" + quant + ")",
                    Category = "Discovered Hugging Face candidate",
                    Description = "Discovered via Hugging Face (" + string.Join(", ", disc.DiscoveryCohorts) + "). Verify licence and run local evaluation before promoting.",
                    HuggingFaceRepoId = disc.RepoId,
                    ApproxParams = ExtractParamHint(disc.RepoFilePath),
                    QuantHint = quant,
                    CapabilityIds = caps,
                    ContentProfileId = lane,
                    EstimatedSizeBytes = disc.DeclaredSizeBytes!.Value,
                    SourceKind = "discovered",
                    DeclaredLicense = disc.DeclaredLicense,
                    HasVisionProjector = caps.Contains(ModelCapabilityIds.Vision),
                    SizeBasis = "exact_hf_listing",
                    RequiredBackend = "text"
                };

                candidates.Add(BuildCandidate(
                    rec, vram, ram, gpuName, sharedMemoryPrimary, usableSystemRamOverride,
                    context.Runtime, storage, isStore, isInstalled: false, isAssigned: false, assignedRole: null,
                    measuredTps: null, isLocalFile: false, context));
            }
        }

        List<FirstModelCandidate> ordered = candidates
            .OrderByDescending(c => c.Rank)
            .ThenByDescending(c => c.Model.EstimatedSizeBytes)
            .ToList();

        FirstModelCandidate? best = ordered.FirstOrDefault(c => c.Rank > 0);
        List<FirstModelCapabilityGroup> groups = BuildCapabilityGroups(ordered, context);
        List<FirstModelTierAlternative> generalAlternatives = groups
            .FirstOrDefault(g => g.CapabilityId == ModelCapabilityIds.GeneralChat && g.ContentProfileId == ModelContentProfileIds.Standard)
            ?.Alternatives ?? new List<FirstModelTierAlternative>();

        (string freshness, string? catalogWarning) = ResolveCatalogFreshness(context);

        return new FirstModelAdvice
        {
            HardwareSummary = DescribeHardware(
                vram, ram, gpuName, sharedMemoryPrimary, physicalGpuPresent || vram > 0, acceleratorEligible),
            GpuDetected = physicalGpuPresent || vram > 0,
            VramBytes = vram,
            RamBytes = ram,
            RecommendedId = best?.Model.Id,
            Headline = best == null
                ? "PaRuX could not estimate a comfortable general-chat starter from this shortlist. "
                  + "You can still compare task-specific candidates in Model Hub."
                : best.Model.Id.StartsWith("local:", StringComparison.Ordinal)
                    ? "Locally available model ready to use: " + best.Model.Title + ". " + best.Reason
                      + " This model is already present on this PC and ready to run immediately without downloading."
                    : "General-chat starter candidate: " + best.Model.Title + ". " + best.Reason
                      + " This is a hardware-fit estimate, not a task-quality winner; other tasks may need different models.",
            IsStoreEdition = isStore,
            OfflineMode = offline,
            CatalogFreshness = freshness,
            DiscoveryLastSuccessUtc = context?.DiscoveryCatalog?.LastSuccessUtc,
            CatalogWarning = catalogWarning,
            DestinationFreeBytes = freeDisk,
            QuotaHeadroomBytes = quotaHeadroom,
            Candidates = ordered,
            CapabilityGroups = groups,
            Alternatives = generalAlternatives
        };
    }

    private static FirstModelCandidate BuildCandidate(
        RecommendedModel model,
        long vram,
        long ram,
        string gpuName,
        bool sharedMemoryPrimary,
        long? usableSystemRamOverride,
        InstalledRuntime? runtime,
        AiStorageBudgetStatus? storage,
        bool isStoreEdition,
        bool isInstalled,
        bool isAssigned,
        string? assignedRole,
        double? measuredTps,
        bool isLocalFile,
        FirstModelAdvisorContext? context)
    {
        double runtimeMemoryFactor = RuntimeMemoryFactorFor(model);
        ModelSuitability suitability = Classify(
            model.EstimatedSizeBytes, vram, ram, runtimeMemoryFactor, sharedMemoryPrimary, usableSystemRamOverride);

        (string confidence, string basis, string confReason) = EstimateReliability(
            model, vram, ram, sharedMemoryPrimary, isLocalFile);

        (string diskStatus, string? diskMsg) = EvaluateDisk(model.EstimatedSizeBytes, storage, isInstalled);
        (string licStatus, string? licDeclared) = EvaluateLicense(model);
        (string backendStatus, string? backendMsg) = EvaluateBackend(model, isStoreEdition, context);

        string reason = (isInstalled ? "Locally available on disk. " : string.Empty)
            + Explain(suitability, model, vram, ram, gpuName, runtimeMemoryFactor, sharedMemoryPrimary);

        string requirements = BuildRequirementsSummary(model, isStoreEdition);
        string tradeoffs = BuildTradeoffsSummary(model, suitability, diskStatus, isInstalled);

        int rank = RankOf(suitability, model);
        if (diskStatus is "not_enough_space" or "quota_exceeded") rank = Math.Min(rank, 50);

        var candidate = new FirstModelCandidate
        {
            Model = model,
            Suitability = suitability.ToString(),
            Reason = reason,
            Rank = rank,
            EstimateConfidence = confidence,
            EstimateBasis = basis,
            ConfidenceReason = confReason,
            RequirementsSummary = requirements,
            TradeoffsSummary = tradeoffs,
            DiskStatus = diskStatus,
            DiskMessage = diskMsg,
            BackendAvailability = backendStatus,
            BackendMessage = backendMsg,
            LicenseStatus = licStatus,
            DeclaredLicense = licDeclared,
            HasComparableBenchmark = measuredTps is > 0,
            MeasuredTokensPerSecond = measuredTps is > 0 ? Math.Round(measuredTps.Value, 1) : null,
            MeasuredPerformanceNote = measuredTps is > 0
                ? $"{measuredTps.Value:0.1} tok/s measured locally on this hardware"
                : "Not benchmarked on this PC yet",
            HasComparableQualityEvidence = false,
            QualityEvidenceState = "unmeasured",
            MeasuredQualityNote = "No comparable local task-quality evaluation yet",
            IsInstalled = isInstalled,
            IsCurrentlyAssigned = isAssigned,
            AssignedRole = assignedRole
        };

        return ApplyRuntimeRequirement(candidate, runtime, isStoreEdition);
    }

    private static (string Confidence, string Basis, string Reason) EstimateReliability(
        RecommendedModel model, long vram, long ram, bool sharedMemoryPrimary, bool isLocalFile)
    {
        if (model.EstimatedSizeBytes <= 0 || (vram <= 0 && ram <= 0))
            return ("unknown", "unknown", "Hardware memory or model file size is not available.");

        if (isLocalFile)
        {
            return sharedMemoryPrimary
                ? ("medium", "file-size-heuristic", "Exact local file size; shared UMA memory bandwidth varies at runtime.")
                : ("high", "file-size-heuristic", "Exact local file size evaluated against detected hardware.");
        }

        if (string.Equals(model.SizeBasis, "exact_hf_listing", StringComparison.OrdinalIgnoreCase))
        {
            return sharedMemoryPrimary
                ? ("medium", "catalog-estimate", "Exact repository file size; shared UMA memory and exact quant choice affect runtime footprint.")
                : ("medium", "catalog-estimate", "Exact repository file size with conservative KV/runtime overhead estimate.");
        }

        return ("low", "parameter-estimate", "Estimated from approximate size; verify exact quantisation file size before download.");
    }

    private static (string Status, string? Message) EvaluateDisk(
        long neededBytes, AiStorageBudgetStatus? storage, bool isInstalled)
    {
        if (isInstalled || neededBytes <= 0 || storage == null) return ("unknown", null);

        long headroom = storage.QuotaHeadroomBytes ?? Math.Max(0, storage.LimitBytes - storage.UsedBytes);
        if (neededBytes > headroom)
            return ("quota_exceeded", $"Exceeds PaRuX AI storage quota by {Gb(neededBytes - headroom)}.");

        if (storage.DestinationFreeBytes is long free)
        {
            if (neededBytes > free)
                return ("not_enough_space", $"Not enough disk space: {Gb(neededBytes - free)} short.");
            long tightThreshold = Math.Max(2 * Gib, neededBytes / 10);
            if (free - neededBytes < tightThreshold)
                return ("tight", $"Fits on disk, leaving {Gb(free - neededBytes)} free.");
            return ("ok", $"Disk space OK ({Gb(free)} free).");
        }

        return ("unknown", null);
    }

    private static (string Status, string? Declared) EvaluateLicense(RecommendedModel model)
    {
        if (model.IsGated) return ("gated", model.DeclaredLicense);
        string? lic = model.DeclaredLicense;
        if (string.IsNullOrWhiteSpace(lic)) return ("undeclared", null);
        return ModelLicenseReviewRules.RequiresReview(lic, metadataRetrieved: true)
            ? ("review_required", lic)
            : ("permissive", lic);
    }

    private static (string Status, string? Message) EvaluateBackend(
        RecommendedModel model, bool isStoreEdition, FirstModelAdvisorContext? context)
    {
        string backend = model.RequiredBackend ?? "text";
        if (backend == "comfyui" && context is { ComfyUiInstalled: false })
        {
            return isStoreEdition
                ? ("store_requires_locate", "Microsoft Store edition: locate an existing ComfyUI installation in Settings/Runtime (in-app executable download disabled).")
                : ("installable", "Requires the ComfyUI media runtime (installable from Model Hub or Runtime Manager).");
        }
        if (backend == "speech" && context is { SpeechEngineInstalled: false })
        {
            return isStoreEdition
                ? ("store_requires_locate", "Microsoft Store edition: locate an existing Speech runtime (in-app executable download disabled).")
                : ("installable", "Requires the local Speech runtime.");
        }
        if (backend == "onnx-retrieval" && context is { OnnxRetrievalInstalled: false })
        {
            return isStoreEdition
                ? ("store_requires_locate", "Microsoft Store edition: locate an existing ONNX retrieval runtime.")
                : ("installable", "Requires the local ONNX retrieval engine.");
        }
        return ("ready", null);
    }

    private static string BuildRequirementsSummary(RecommendedModel model, bool isStoreEdition)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(model.ApproxParams)) parts.Add(model.ApproxParams);
        if (!string.IsNullOrWhiteSpace(model.QuantHint)) parts.Add(model.QuantHint);
        if (model.EstimatedSizeBytes > 0) parts.Add(Gb(model.EstimatedSizeBytes));
        if (model.HasVisionProjector) parts.Add("mmproj projector");
        if (isStoreEdition && model.RequiredBackend is "comfyui" or "speech")
            parts.Add("Store: external runtime locate required if missing");
        return string.Join(" · ", parts);
    }

    private static string BuildTradeoffsSummary(
        RecommendedModel model, ModelSuitability suitability, string diskStatus, bool isInstalled)
    {
        if (isInstalled) return "Already on disk; ready immediately with zero download.";
        return suitability switch
        {
            ModelSuitability.FitsOnGpu => diskStatus == "tight"
                ? "Fits comfortably in GPU memory, but leaves tight disk space."
                : "Fits in GPU memory; verify exact quant and context length before download.",
            ModelSuitability.SplitWithRam => "Spills partially into system RAM, which reduces generation speed compared to full-GPU fit.",
            ModelSuitability.CpuOnly => "Runs on CPU/RAM only; expect significantly slower generation than GPU acceleration.",
            ModelSuitability.TooLarge => "Exceeds available GPU + conservative RAM capacity; pick a smaller model or quantisation.",
            _ => "Memory fit cannot be confirmed without hardware telemetry."
        };
    }

    private static FirstModelCandidate ApplyRuntimeRequirement(
        FirstModelCandidate candidate, InstalledRuntime? runtime, bool isStoreEdition)
    {
        ModelRuntimeAssessment a = ModelRuntimeRequirements.Evaluate(
            candidate.Model.HuggingFaceRepoId, null, runtime?.BuildTag,
            runtime?.Ownership ?? ComponentOwnership.SYSTEM_DETECTED);
        if (a.Verdict == RuntimeRequirementVerdict.NotApplicable) return candidate;

        candidate.RuntimeRequirementState = a.Verdict.ToString();
        if (a.Verdict == RuntimeRequirementVerdict.Satisfied) return candidate;

        candidate.RuntimeRequirementMessage = a.Message;
        candidate.Reason = a.Message + " " + candidate.Reason;
        if (isStoreEdition && a.Verdict == RuntimeRequirementVerdict.NeedsRuntimeUpdate)
        {
            candidate.BackendAvailability = "store_requires_locate";
            candidate.BackendMessage = "Microsoft Store edition: locate a newer compatible llama.cpp runtime (in-app runtime download disabled).";
        }
        else
        {
            candidate.BackendAvailability = a.Verdict == RuntimeRequirementVerdict.NeedsRuntimeUpdate
                ? "needs_runtime_update" : "needs_user_action";
            candidate.BackendMessage = a.Message;
        }
        candidate.Rank = 0;
        return candidate;
    }

    private static (string Freshness, string? Warning) ResolveCatalogFreshness(FirstModelAdvisorContext? context)
    {
        if (context?.DiscoveryCatalog == null) return ("curated_only", null);
        if (context.OfflineMode)
            return ("cached", "Offline mode is active; showing local, curated, and previously cached models.");
        ModelDiscoveryCatalog cat = context.DiscoveryCatalog;
        if (!string.IsNullOrWhiteSpace(cat.LastErrorCode))
            return ("stale", $"Discovery refresh reported '{cat.LastErrorCode}'; showing curated and last cached candidates.");
        if (cat.LastSuccessUtc is { } last && DateTime.UtcNow - last > TimeSpan.FromHours(24))
            return ("stale", "Discovery cache is older than 24 hours; refresh Model Hub when online.");
        return cat.LastSuccessUtc.HasValue ? ("live", null) : ("curated_only", null);
    }

    private static List<FirstModelCapabilityGroup> BuildCapabilityGroups(
        List<FirstModelCandidate> candidates, FirstModelAdvisorContext? context)
    {
        var groups = new List<FirstModelCapabilityGroup>
        {
            BuildTextGroup(ModelCapabilityIds.GeneralChat, "General chat", ModelContentProfileIds.Standard,
                "Hardware-fit shortlist only. Quality and sustained speed for this exact file/runtime/task have not been validated."),
            BuildTextGroup(ModelCapabilityIds.Reasoning, "Multi-step reasoning", ModelContentProfileIds.Standard,
                "Reasoning-focused candidates are not winners until fixed reasoning tasks and reliability are measured."),
            BuildTextGroup(ModelCapabilityIds.Coding, "Coding", ModelContentProfileIds.Standard,
                "Code-specialist candidates require passing the same tests and patch tasks as the incumbent."),
            BuildDocumentsRagGroup(candidates, context),
            BuildTextGroup(ModelCapabilityIds.Vision, "Image understanding (vision)", ModelContentProfileIds.Standard,
                "Vision-language candidates require a paired mmproj projector; visual quality is not measured here."),
            BuildTextGroup(ModelCapabilityIds.GeneralChat, "General chat — uncensored preference", ModelContentProfileIds.Uncensored,
                "This is an explicit content preference, not a capability score or default. PaRuX safety controls still apply."),
            BuildMediaGroup(ModelCapabilityIds.ImageGenerate, "Image generation",
                "Workflow-compatible checkpoint candidates; same-prompt image quality and generation time are not yet compared.", context),
            BuildMediaGroup(ModelCapabilityIds.ImageEdit, "Image editing",
                "Workflow-compatible editing candidates; edit fidelity and generation time are not yet compared.", context),
            BuildMediaGroup(ModelCapabilityIds.VideoGenerate, "Video generation",
                context?.MediaCatalogue != null
                    ? "Workflow-compatible video checkpoint candidates; generation speed depends heavily on VRAM and clip length."
                    : "No supported video candidate with matching local quality/performance evidence is in this starter catalog.",
                context)
        };

        if (context?.MediaCatalogue != null)
        {
            groups.Add(BuildAudioGroup(context));
        }

        return groups;

        FirstModelCapabilityGroup BuildTextGroup(
            string capabilityId, string title, string contentProfileId, string evidenceNote)
        {
            List<FirstModelCandidate> groupCandidates = candidates
                .Where(candidate => candidate.Model.ContentProfileId == contentProfileId
                    && candidate.Model.CapabilityIds.Contains(capabilityId, StringComparer.Ordinal))
                .OrderByDescending(candidate => candidate.Rank)
                .ThenByDescending(candidate => candidate.Model.EstimatedSizeBytes)
                .ToList();

            List<FirstModelTierAlternative> alternatives = BuildAlternatives(groupCandidates, context?.IsStoreEdition ?? false);
            return new FirstModelCapabilityGroup
            {
                CapabilityId = capabilityId,
                Title = title,
                ContentProfileId = contentProfileId,
                EvidenceState = ModelAdviceEvidenceStates.Provisional,
                EvidenceNote = evidenceNote,
                TextCandidates = groupCandidates,
                Alternatives = alternatives
            };
        }
    }

    private static FirstModelCapabilityGroup BuildDocumentsRagGroup(
        List<FirstModelCandidate> candidates, FirstModelAdvisorContext? context)
    {
        List<FirstModelCandidate> ragCandidates = candidates
            .Where(c => c.Model.ContentProfileId == ModelContentProfileIds.Standard
                && c.Model.CapabilityIds.Contains(ModelCapabilityIds.DocumentsRag, StringComparer.Ordinal))
            .OrderByDescending(c => c.Rank)
            .ThenBy(c => c.Model.EstimatedSizeBytes)
            .ToList();

        var alternatives = BuildAlternatives(ragCandidates, context?.IsStoreEdition ?? false);
        if (context?.OnnxRetrievalInstalled == true && alternatives.All(a => a.Tier != "installed"))
        {
            alternatives.Insert(0, new FirstModelTierAlternative
            {
                Tier = "installed",
                CandidateId = "builtin:onnx-e5-mmarco",
                Title = "Built-in ONNX Retrieval (multilingual-e5-small + mmarco)",
                Reason = "Pinned local ONNX embedding & reranker baseline ready for document search.",
                Tradeoff = "Compact 384-dim baseline; optional GGUF embedders below can be evaluated for larger corpora.",
                EstimateConfidence = "high",
                IsInstalled = true,
                IsAvailableInCurrentEdition = true,
                HasMeasuredEvidence = false
            });
        }

        return new FirstModelCapabilityGroup
        {
            CapabilityId = ModelCapabilityIds.DocumentsRag,
            Title = "Documents & RAG (embeddings / rerankers)",
            ContentProfileId = ModelContentProfileIds.Standard,
            EvidenceState = ModelAdviceEvidenceStates.Provisional,
            EvidenceNote = "Document retrieval uses local ONNX embeddings/rerankers by default; GGUF embedders are optional alternatives.",
            TextCandidates = ragCandidates,
            Alternatives = alternatives
        };
    }

    private static FirstModelCapabilityGroup BuildMediaGroup(
        string capabilityId, string title, string evidenceNote, FirstModelAdvisorContext? context)
    {
        if (context?.MediaCatalogue == null)
        {
            return new FirstModelCapabilityGroup
            {
                CapabilityId = capabilityId,
                Title = title,
                EvidenceState = ModelAdviceEvidenceStates.Provisional,
                EvidenceNote = evidenceNote,
                MediaCandidates = RecommendedCheckpointsService.List
                    .Where(candidate => string.Equals(candidate.CapabilityId, capabilityId, StringComparison.Ordinal))
                    .ToList()
            };
        }

        List<RecommendedCheckpoint> checkpoints = new();
        foreach (MediaCatalogueFamily fam in context.MediaCatalogue.Families
                     .Where(f => f.IsSupported && string.Equals(f.Capability, capabilityId, StringComparison.Ordinal)))
        {
            foreach (MediaCatalogueVariant v in fam.Variants.Where(v => v.Lane == "standard" && !string.IsNullOrWhiteSpace(v.Repository)))
            {
                checkpoints.Add(new RecommendedCheckpoint
                {
                    Id = v.Id,
                    Title = v.Title,
                    Type = capabilityId switch
                    {
                        ModelCapabilityIds.ImageEdit => "edit",
                        ModelCapabilityIds.VideoGenerate => "video",
                        _ => "image"
                    },
                    CapabilityId = capabilityId,
                    Description = v.BaseCompat,
                    HuggingFaceRepoId = v.Repository!,
                    FileName = v.FileName,
                    DownloadUrl = v.DownloadUrl ?? string.Empty,
                    EstimatedSizeBytes = v.SizeBytes ?? 0
                });
            }
        }

        var alternatives = new List<FirstModelTierAlternative>();
        bool storeBlocks = context.IsStoreEdition && !context.ComfyUiInstalled;
        if (checkpoints.Count > 0)
        {
            var orderedBySize = checkpoints.OrderBy(c => c.EstimatedSizeBytes > 0 ? c.EstimatedSizeBytes : long.MaxValue).ToList();
            RecommendedCheckpoint fastPick = orderedBySize.First();
            RecommendedCheckpoint qualityPick = orderedBySize.Last();
            RecommendedCheckpoint balancedPick = orderedBySize[orderedBySize.Count / 2];

            alternatives.Add(new FirstModelTierAlternative
            {
                Tier = "fast",
                CandidateId = fastPick.Id,
                Title = fastPick.Title,
                Reason = $"Smallest supported checkpoint ({Gb(fastPick.EstimatedSizeBytes)}) for faster loading and lower VRAM demand.",
                Tradeoff = storeBlocks ? "Store edition: requires locating an existing ComfyUI installation." : "Smaller precision/footprint.",
                EstimateConfidence = fastPick.EstimatedSizeBytes > 0 ? "medium" : "low",
                IsAvailableInCurrentEdition = !storeBlocks
            });
            if (balancedPick.Id != fastPick.Id)
            {
                alternatives.Add(new FirstModelTierAlternative
                {
                    Tier = "balanced",
                    CandidateId = balancedPick.Id,
                    Title = balancedPick.Title,
                    Reason = $"Balanced supported checkpoint ({Gb(balancedPick.EstimatedSizeBytes)}).",
                    Tradeoff = storeBlocks ? "Store edition: requires locating an existing ComfyUI installation." : "Requires ComfyUI runtime.",
                    EstimateConfidence = balancedPick.EstimatedSizeBytes > 0 ? "medium" : "low",
                    IsAvailableInCurrentEdition = !storeBlocks
                });
            }
            if (qualityPick.Id != fastPick.Id && qualityPick.Id != balancedPick.Id)
            {
                alternatives.Add(new FirstModelTierAlternative
                {
                    Tier = "quality",
                    CandidateId = qualityPick.Id,
                    Title = qualityPick.Title,
                    Reason = $"Largest supported checkpoint ({Gb(qualityPick.EstimatedSizeBytes)}) for higher capacity.",
                    Tradeoff = "Higher VRAM/RAM requirement and longer generation time.",
                    EstimateConfidence = qualityPick.EstimatedSizeBytes > 0 ? "medium" : "low",
                    IsAvailableInCurrentEdition = !storeBlocks
                });
            }
        }

        return new FirstModelCapabilityGroup
        {
            CapabilityId = capabilityId,
            Title = title,
            EvidenceState = ModelAdviceEvidenceStates.Provisional,
            EvidenceNote = evidenceNote,
            MediaCandidates = checkpoints,
            Alternatives = alternatives
        };
    }

    private static FirstModelCapabilityGroup BuildAudioGroup(FirstModelAdvisorContext context)
    {
        bool storeSpeechBlocked = context.IsStoreEdition && !context.SpeechEngineInstalled;
        bool storeComfyBlocked = context.IsStoreEdition && !context.ComfyUiInstalled;

        var alts = new List<FirstModelTierAlternative>
        {
            new()
            {
                Tier = "fast",
                CandidateId = "engine:parakeet-stt",
                Title = "Parakeet TDT 0.6B v3 (Speech-to-Text)",
                Reason = "Built-in local speech transcription engine.",
                Tradeoff = storeSpeechBlocked ? "Microsoft Store edition: locate an existing Speech runtime." : "Fixed engine model (not swappable in Model Hub).",
                EstimateConfidence = "high",
                IsInstalled = context.SpeechEngineInstalled,
                IsAvailableInCurrentEdition = !storeSpeechBlocked
            },
            new()
            {
                Tier = "balanced",
                CandidateId = "engine:kokoro-tts",
                Title = "Kokoro-82M (Text-to-Speech)",
                Reason = "Built-in local neural voice synthesis engine.",
                Tradeoff = storeSpeechBlocked ? "Microsoft Store edition: locate an existing Speech runtime." : "Fixed engine model (not swappable in Model Hub).",
                EstimateConfidence = "high",
                IsInstalled = context.SpeechEngineInstalled,
                IsAvailableInCurrentEdition = !storeSpeechBlocked
            },
            new()
            {
                Tier = "quality",
                CandidateId = "engine:ace-step-1.5-turbo",
                Title = "ACE-Step 1.5 Turbo (Music Generation)",
                Reason = "Built-in ComfyUI music generation workflow (Create > Music).",
                Tradeoff = storeComfyBlocked ? "Microsoft Store edition: locate an existing ComfyUI installation." : "Requires ComfyUI runtime.",
                EstimateConfidence = "medium",
                IsInstalled = context.ComfyUiInstalled,
                IsAvailableInCurrentEdition = !storeComfyBlocked
            }
        };

        return new FirstModelCapabilityGroup
        {
            CapabilityId = ModelCapabilityIds.AudioMusic,
            Title = "Audio (speech & music)",
            ContentProfileId = ModelContentProfileIds.Standard,
            EvidenceState = ModelAdviceEvidenceStates.Provisional,
            EvidenceNote = "PaRuX uses dedicated local engines for STT (Parakeet), TTS (Kokoro), and Music (ACE-Step 1.5 Turbo).",
            Alternatives = alts
        };
    }

    private static List<FirstModelTierAlternative> BuildAlternatives(
        List<FirstModelCandidate> groupCandidates, bool isStoreEdition)
    {
        var result = new List<FirstModelTierAlternative>();
        if (groupCandidates.Count == 0) return result;

        var runnable = groupCandidates.Where(c => c.Rank > 0 && c.Suitability != nameof(ModelSuitability.TooLarge)).ToList();
        if (runnable.Count == 0) return result;

        // 1. Installed alternative (already on disk)
        FirstModelCandidate? installed = runnable.FirstOrDefault(c => c.IsInstalled);
        if (installed != null)
        {
            installed.RecommendedTier ??= "installed";
            result.Add(ToAlternative("installed", installed, isStoreEdition,
                "Already installed on this PC; ready to use without downloading."));
        }

        // 2. Fast alternative: prefer measured fastest on GPU, else smallest comfortable GPU/RAM fit (excluding installed pick)
        var fastPool = runnable.Where(c => c.Model.Id != installed?.Model.Id).ToList();
        FirstModelCandidate? fast = fastPool
            .Where(c => c.HasComparableBenchmark && c.Suitability == nameof(ModelSuitability.FitsOnGpu))
            .OrderByDescending(c => c.MeasuredTokensPerSecond)
            .FirstOrDefault()
            ?? fastPool
                .Where(c => c.Suitability == nameof(ModelSuitability.FitsOnGpu))
                .OrderBy(c => c.Model.EstimatedSizeBytes)
                .FirstOrDefault()
            ?? fastPool.OrderBy(c => c.Model.EstimatedSizeBytes).FirstOrDefault();

        if (fast != null && result.All(a => a.CandidateId != fast.Model.Id))
        {
            fast.RecommendedTier ??= "fast";
            string reason = fast.HasComparableBenchmark
                ? $"Fastest measured on this PC ({fast.MeasuredTokensPerSecond:0.1} tok/s)."
                : $"Smallest fitting footprint ({Gb(fast.Model.EstimatedSizeBytes)}) for lower memory pressure; speed not yet benchmarked.";
            result.Add(ToAlternative("fast", fast, isStoreEdition, reason));
        }

        // 3. Balanced alternative: curated/installed GPU-fitting mid-size (or best runnable)
        var gpuFits = runnable.Where(c => c.Suitability == nameof(ModelSuitability.FitsOnGpu))
            .OrderByDescending(c => c.Model.SourceKind is "installed" or "curated" ? 1 : 0)
            .ThenByDescending(c => c.Model.EstimatedSizeBytes)
            .ToList();
        FirstModelCandidate? balanced = gpuFits.Count >= 3
            ? gpuFits[gpuFits.Count / 2]
            : gpuFits.FirstOrDefault(c => c.Model.Id != fast?.Model.Id) ?? gpuFits.FirstOrDefault() ?? runnable.First();
        if (balanced != null && result.All(a => a.CandidateId != balanced.Model.Id))
        {
            balanced.RecommendedTier ??= "balanced";
            result.Add(ToAlternative("balanced", balanced, isStoreEdition,
                $"Balanced {Gb(balanced.Model.EstimatedSizeBytes)} candidate with GPU headroom and verified repository metadata."));
        }

        // 4. Quality alternative: largest runnable candidate (GPU first, then split/RAM)
        FirstModelCandidate? quality = runnable
            .OrderByDescending(c => c.Suitability == nameof(ModelSuitability.FitsOnGpu) ? 2 : c.Suitability == nameof(ModelSuitability.SplitWithRam) ? 1 : 0)
            .ThenByDescending(c => c.Model.EstimatedSizeBytes)
            .FirstOrDefault();
        if (quality != null && result.All(a => a.CandidateId != quality.Model.Id))
        {
            quality.RecommendedTier ??= "quality";
            string reason = quality.Suitability == nameof(ModelSuitability.SplitWithRam)
                ? $"Largest runnable candidate ({Gb(quality.Model.EstimatedSizeBytes)}), using GPU + system RAM offload."
                : $"Largest GPU-fitting candidate ({Gb(quality.Model.EstimatedSizeBytes)}) in this hardware tier.";
            result.Add(ToAlternative("quality", quality, isStoreEdition, reason));
        }

        return result;
    }

    private static FirstModelTierAlternative ToAlternative(
        string tier, FirstModelCandidate candidate, bool isStoreEdition, string reason) => new()
        {
            Tier = tier,
            CandidateId = candidate.Model.Id,
            Title = candidate.Model.Title,
            Reason = reason,
            Tradeoff = candidate.TradeoffsSummary ?? string.Empty,
            EstimateConfidence = candidate.EstimateConfidence,
            IsInstalled = candidate.IsInstalled,
            IsAvailableInCurrentEdition = !isStoreEdition || candidate.BackendAvailability != "store_requires_locate",
            HasMeasuredEvidence = candidate.HasComparableBenchmark || candidate.HasComparableQualityEvidence
        };

    private static int RankOf(ModelSuitability suitability, RecommendedModel model)
    {
        int baseRank = suitability switch
        {
            ModelSuitability.FitsOnGpu => 400,
            ModelSuitability.SplitWithRam => 200,
            ModelSuitability.CpuOnly => 100,
            _ => 0
        };
        if (baseRank == 0) return 0;

        bool generalPurpose = model.CapabilityIds.Contains(ModelCapabilityIds.GeneralChat, StringComparer.Ordinal);
        bool uncensored = model.ContentProfileId == ModelContentProfileIds.Uncensored;

        if (uncensored) return baseRank - 60;
        return generalPurpose ? baseRank + 20 : baseRank;
    }

    private static double RuntimeMemoryFactorFor(RecommendedModel model) =>
        model.EstimatedRuntimeMemoryFactor is > 1.0 and <= 2.0
            ? model.EstimatedRuntimeMemoryFactor.Value
            : RuntimeOverheadFactor;

    private static ModelSuitability Classify(long modelBytes, long vramBytes, long ramBytes, double factor)
        => Classify(modelBytes, vramBytes, ramBytes, factor, sharedMemoryPrimary: false);

    private static ModelSuitability Classify(
        long modelBytes,
        long acceleratorMemoryBytes,
        long ramBytes,
        double factor,
        bool sharedMemoryPrimary,
        long? usableSystemRamOverride = null)
    {
        if (modelBytes <= 0) return ModelSuitability.Unknown;

        long needed = (long)(modelBytes * factor);
        long usableRam = usableSystemRamOverride.HasValue
            ? Math.Max(0, usableSystemRamOverride.Value)
            : RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(Math.Max(0, ramBytes));

        if (acceleratorMemoryBytes > 0 && needed <= acceleratorMemoryBytes) return ModelSuitability.FitsOnGpu;
        if (sharedMemoryPrimary)
        {
            if (acceleratorMemoryBytes > 0 && needed <= usableRam) return ModelSuitability.SplitWithRam;
            return ModelSuitability.TooLarge;
        }
        if (acceleratorMemoryBytes > 0 && needed <= acceleratorMemoryBytes + usableRam) return ModelSuitability.SplitWithRam;
        if (needed <= usableRam) return ModelSuitability.CpuOnly;
        return ModelSuitability.TooLarge;
    }

    private static string Explain(
        ModelSuitability suitability, RecommendedModel model, long vram, long ram, string gpuName,
        double runtimeMemoryFactor, bool sharedMemoryPrimary)
    {
        string size = Gb(model.EstimatedSizeBytes);
        string gpu = string.IsNullOrWhiteSpace(gpuName) ? "your GPU" : gpuName;
        string needed = Gb((long)(model.EstimatedSizeBytes * runtimeMemoryFactor));

        return suitability switch
        {
            ModelSuitability.FitsOnGpu =>
                $"About {size} of weights, {needed} once the KV cache and compute buffers are counted, "
                + (sharedMemoryPrimary
                    ? $"which fits within {gpu}'s {Gb(vram)} shared system-memory limit for the accelerator. This is not dedicated VRAM, and real speed depends on memory bandwidth."
                    : $"which fits entirely in {gpu}'s {Gb(vram)} of video memory."),
            ModelSuitability.SplitWithRam =>
                $"About {size} of weights, {needed} once the KV cache and compute buffers are counted, "
                + (sharedMemoryPrimary
                    ? $"more than {gpu}'s {Gb(vram)} shared-memory aperture but within conservative usable system RAM; that accelerator aperture is part of RAM and is not added twice. "
                    : $"more than {gpu}'s {Gb(vram)} of video memory, so part of it runs in system RAM. ")
                + "Actual throughput depends on the runtime and offload ratio; PaRuX has no matching local benchmark unless shown separately.",
            ModelSuitability.CpuOnly =>
                $"About {size} of weights, {needed} with runtime overhead, which fits in system RAM "
                + $"({Gb(ram)} total) and runs on the processor without GPU acceleration.",
            ModelSuitability.TooLarge =>
                $"About {size} of weights, {needed} with runtime overhead - more than this machine can "
                + (sharedMemoryPrimary
                    ? "hold within the shared-memory limit and conservative usable system RAM together."
                    : "hold in video memory and RAM together. It would swap to disk."),
            _ => "PaRuX could not size this model for your hardware."
        };
    }

    private static string DescribeHardware(
        long vram,
        long ram,
        string gpuName,
        bool sharedMemoryPrimary,
        bool physicalGpuPresent,
        bool acceleratorEligible)
    {
        if (physicalGpuPresent && !acceleratorEligible)
        {
            string detectedGpu = string.IsNullOrWhiteSpace(gpuName) ? "A physical GPU" : gpuName;
            return $"{detectedGpu} detected, but no compatible PaRuX text backend is installed; {Gb(ram)} of system RAM. Current fit advice is CPU/RAM-only.";
        }
        if (vram <= 0)
        {
            return ram > 0
                ? $"No dedicated GPU detected, {Gb(ram)} of system RAM. Models will run on the processor."
                : "PaRuX could not read this machine's memory, so these suggestions are generic.";
        }
        string gpu = string.IsNullOrWhiteSpace(gpuName) ? "GPU" : gpuName;
        if (sharedMemoryPrimary)
            return $"{gpu} with up to {Gb(vram)} of shared system memory for acceleration; {Gb(ram)} of RAM total (one shared pool, not extra VRAM).";
        return $"{gpu} with {Gb(vram)} of video memory, {Gb(ram)} of system RAM.";
    }

    private static string Gb(long bytes) =>
        bytes <= 0 ? "an unknown amount" : (bytes / 1024d / 1024d / 1024d).ToString("0.#", CultureInfo.InvariantCulture) + " GB";

    public static List<string> InferCapabilities(string? fileName, string? alias = null, string? repoId = null, IEnumerable<string>? tags = null)
    {
        var caps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string category in ModelCategoryClassifier.CapabilitiesOf(fileName, alias, repoId))
            caps.Add(CapabilityId(category));

        string primary = ModelCategoryClassifier.Classify(repoId ?? string.Empty, new[] { fileName ?? string.Empty, alias ?? string.Empty }, tags);
        if (primary is ModelCategoryClassifier.Embedding or ModelCategoryClassifier.Reranker)
        {
            caps.Add(ModelCapabilityIds.DocumentsRag);
            return caps.ToList();
        }
        if (primary == ModelCategoryClassifier.Coding) caps.Add(ModelCapabilityIds.Coding);
        else if (primary == ModelCategoryClassifier.Vision) caps.Add(ModelCapabilityIds.Vision);
        else if (primary == ModelCategoryClassifier.Reasoning) caps.Add(ModelCapabilityIds.Reasoning);

        caps.Add(ModelCapabilityIds.GeneralChat);
        return caps.ToList();
    }

    private static string CapabilityId(string category) => category switch
    {
        ModelCategoryClassifier.Coding => ModelCapabilityIds.Coding,
        ModelCategoryClassifier.Vision => ModelCapabilityIds.Vision,
        ModelCategoryClassifier.Reasoning => ModelCapabilityIds.Reasoning,
        ModelCategoryClassifier.Embedding or ModelCategoryClassifier.Reranker => ModelCapabilityIds.DocumentsRag,
        _ => category
    };

    public static string InferContentProfile(string? fileName, string? alias = null, string? repoId = null) =>
        ModelLaneClassifier.Assign(repoId, string.IsNullOrWhiteSpace(alias) ? fileName : $"{fileName} {alias}", null).Lane;

    public static string ExtractParamHint(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;
        var match = System.Text.RegularExpressions.Regex.Match(fileName, @"(?i)(\d+(?:\.\d+)?)\s*[bm]");
        if (match.Success) return match.Value.ToUpperInvariant();
        return string.Empty;
    }
}

public enum ModelSuitability
{
    Unknown,
    FitsOnGpu,
    SplitWithRam,
    CpuOnly,
    TooLarge
}
