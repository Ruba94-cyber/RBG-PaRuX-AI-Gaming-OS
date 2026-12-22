using System.Globalization;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

internal sealed class FirstModelAdvisorContext
{
    public RuntimeManagerStatus? Status { get; init; }
    public GpuInventoryStatus? Inventory { get; init; }
    internal RuntimeSelectedDedicatedHeadroom? MeasuredHeadroom { get; init; }
    public IEnumerable<ManagedModelInfo>? LocalModels { get; init; }
    internal IReadOnlyDictionary<ManagedModelInfo, ManagedSplitSetAdmission.ReviewSnapshot>? RecordedInstalledSplitAdvice { get; init; }
    public InstalledRuntime? Runtime { get; init; }
    internal Func<FileStream, string, ExactCandidateFileId?>? RuntimeStarterFileIdentity { get; init; }
    internal Func<long>? RuntimeStarterClock { get; init; }
    public IReadOnlyList<RecommendedModel>? Catalog { get; init; }
    public ModelDiscoveryCatalog? DiscoveryCatalog { get; init; }
    /// <summary>Desktop setup recommends installed models or current publisher-pinned text files.
    /// Cached files and first-offline examples remain available for browsing only.</summary>
    public bool DiscoveryFirst { get; init; }
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    public MediaCatalogue? MediaCatalogue { get; init; }
    public AiStorageBudgetStatus? StorageBudget { get; init; }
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
    private static readonly TimeSpan ProviderObservationTtl = TimeSpan.FromHours(24);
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

    internal static ModelSuitability Classify(
        long modelBytes, long acceleratorMemoryBytes, long ramBytes, bool sharedMemoryPrimary,
        long? usableSystemRamOverride = null)
        => Classify(modelBytes, acceleratorMemoryBytes, ramBytes, RuntimeOverheadFactor,
            sharedMemoryPrimary, usableSystemRamOverride);

    public static FirstModelAdvice Advise(RuntimeManagerHardwareStatus? hardware)
    {
        RuntimeAcceleratorProfile? accelerator = hardware?.AcceleratorProfile;
        if (accelerator != null)
        {
            long ramBytes = Math.Max(0, hardware?.RamTotalBytes ?? accelerator.SystemRamBytes);
            bool sharedMemoryPrimary = accelerator.AcceleratorEligible && accelerator.SharedMemoryPrimary;
            long usableRamBytes = Math.Min(
                ResolveUsableSystemRamBytes(ramBytes, hardware?.RamAvailableBytes),
                Math.Max(0, accelerator.UsableSystemRamBytes
                    ?? RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(ramBytes)));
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
            usableSystemRamOverride: ResolveUsableSystemRamBytes(hostRam, hardware?.RamAvailableBytes),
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
        DateTime observedUtc = context.Clock.GetUtcNow().UtcDateTime;
        RuntimeDedicatedVramHeadroom? guidedHeadroom = context is
            { DiscoveryFirst: true, OfflineMode: false, Inventory: { } inventory, MeasuredHeadroom: { } measured }
            && context.Status is { GamingActive: false, GamingShutdownPending: false }
            ? RuntimeSelectedDedicatedHeadroom.BindStatus(measured, profile, inventory, observedUtc,
                context.Status.VramFreeMib, context.Status.DedicatedVramUsage).DedicatedHeadroom
            : null;
        long usableRamBytes = Math.Min(
            ResolveUsableSystemRamBytes(context.Status.RamTotalBytes, context.Status.RamAvailableBytes),
            profile.UsableSystemRamBytes);
        long acceleratorMemoryBytes = !profile.AcceleratorEligible
            ? 0
            : profile.SharedMemoryPrimary
                ? Math.Min(profile.SharedSystemMemoryLimitBytes, usableRamBytes)
                : profile.DedicatedVideoMemoryBytes;

        FirstModelAdvice advice = Build(guidedHeadroom, observedUtc);
        if (guidedHeadroom is null) return advice;

        DateTime publishedUtc = context.Clock.GetUtcNow().UtcDateTime;
        // A report taking long enough to outlive the admitted snapshot keeps
        // the ordinary capacity estimate. Never acquire a second GPU sample here.
        return publishedUtc >= observedUtc
            && publishedUtc - guidedHeadroom.StatusCheckedUtc <= CachedGpuPerformanceTelemetrySnapshotProvider.MaximumSampleAge
            ? advice : Build(null, publishedUtc);

        FirstModelAdvice Build(RuntimeDedicatedVramHeadroom? headroom, DateTime now) => AdviseCore(
            acceleratorMemoryBytes,
            Math.Max(0, context.Status.RamTotalBytes),
            profile.AdapterName ?? string.Empty,
            profile.AcceleratorEligible && profile.SharedMemoryPrimary,
            usableRamBytes,
            profile.GpuPresent,
            profile.AcceleratorEligible,
            context, headroom, now);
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

    internal static long ResolveUsableSystemRamBytes(long totalRamBytes, long? liveAvailableRamBytes)
    {
        long conservativeTotalBudget = RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(Math.Max(0, totalRamBytes));
        // Windows available RAM already includes reclaimable standby memory. Cap the conservative
        // total-RAM budget with that live snapshot; do not subtract the reserve a second time.
        // Missing samples retain the conservative total-RAM estimate for older callers;
        // zero is a valid measured boundary and permits no RAM fit.
        return liveAvailableRamBytes is >= 0
            ? Math.Min(conservativeTotalBudget, liveAvailableRamBytes.Value)
            : conservativeTotalBudget;
    }

    private static string DescribeMemorySnapshot(long? liveAvailableRamBytes) => liveAvailableRamBytes is >= 0
        ? $" Current available system RAM is {GbMeasured(liveAvailableRamBytes.Value)} at this snapshot; the advisor has no live commit-headroom sample, so load-time memory admission can still reject a model."
        : string.Empty;

    private static FirstModelAdvice AdviseCore(
        long vram,
        long ram,
        string gpuName,
        bool sharedMemoryPrimary,
        long? usableSystemRamOverride,
        bool physicalGpuPresent,
        bool acceleratorEligible,
        FirstModelAdvisorContext? context,
        RuntimeDedicatedVramHeadroom? guidedHeadroom = null,
        DateTime? observedUtc = null)
    {
        var candidates = new List<FirstModelCandidate>();
        var seenRepoAndQuant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var occupiedManagedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool isStore = context?.IsStoreEdition ?? false;
        bool offline = context?.OfflineMode ?? false;
        DateTime utcNow = observedUtc ?? (context?.Clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        DateTime? broadObservation = ReadBroadCatalogueObservation(context?.DiscoveryCatalog, utcNow);
        (string freshness, string? catalogWarning) = ResolveCatalogFreshness(context, utcNow, broadObservation);
        AiStorageBudgetStatus? storage = context?.StorageBudget;
        long? freeDisk = storage?.DestinationFreeBytes;
        long? quotaHeadroom = storage?.QuotaHeadroomBytes;

        var installedPublisherRows = context is { DiscoveryFirst: true, DiscoveryCatalog: { Candidates: { } observedRows } }
            ? observedRows.ToLookup(row => row.RepoId, StringComparer.OrdinalIgnoreCase)
            : null;

        // 1. Already-installed local GGUF models (never force downloads when a fitting local model exists).
        if (context is { LocalModels: { } localModels } installedContext)
        {
            foreach (ManagedModelInfo local in localModels)
            {
                if (!string.IsNullOrWhiteSpace(local.FileName)) occupiedManagedNames.Add(local.FileName);
                if (!string.IsNullOrWhiteSpace(local.ProjectorFileName)) occupiedManagedNames.Add(local.ProjectorFileName);
                if (local.SplitSet?.PartFileNames is { } parts)
                    foreach (string part in parts)
                        if (!string.IsNullOrWhiteSpace(part)) occupiedManagedNames.Add(part);
                if (local.SizeBytes <= 0 || string.IsNullOrWhiteSpace(local.FilePath)) continue;
                string fileNameWithoutExt = Path.GetFileNameWithoutExtension(local.FileName);
                string id = "local:" + fileNameWithoutExt;
                string title = (local.Alias ?? fileNameWithoutExt) + " (Installed)";
                List<string> caps = InferCapabilities(local.FileName, local.Alias, local.RepoId);
                string contentProfile = InferContentProfile(local.FileName, local.Alias, local.RepoId);
                string quant = string.IsNullOrWhiteSpace(local.Quantization)
                    ? GgufFileNaming.QuantizationOrUnknown(local.FileName) : local.Quantization;

                string? assignedRole = null;
                bool isAssigned = installedContext.AssignedRolesByPath != null
                    && installedContext.AssignedRolesByPath.TryGetValue(local.FilePath, out assignedRole);

                RecommendedModel rec = new()
                {
                    Id = id,
                    Title = title,
                    Category = "Installed local model",
                    Description = "Available on this PC.",
                    HuggingFaceRepoId = local.RepoId ?? string.Empty,
                    ApproxParams = ExtractParamHint(local.FileName),
                    QuantHint = quant,
                    CapabilityIds = caps,
                    ContentProfileId = contentProfile,
                    EstimatedSizeBytes = local.SizeBytes,
                    EstimatedRuntimeMemoryFactor = 1.15,
                    SourceKind = "installed",
                    InstalledObservationWriteUtc = local.LastWriteTimeUtc.Kind == DateTimeKind.Utc &&
                        local.LastWriteTimeUtc != default ? local.LastWriteTimeUtc : null,
                    HasVisionProjector = !string.IsNullOrWhiteSpace(local.ProjectorFileName),
                    HasObservedRecordedProjectorPair = local.HasObservedRecordedProjectorPair
                        && !string.IsNullOrWhiteSpace(local.ProjectorFileName),
                    SizeBasis = "exact_local_file",
                    RequiredBackend = "text"
                };

                if (!string.IsNullOrWhiteSpace(local.RepoId))
                    seenRepoAndQuant.Add(local.RepoId + "|" + quant);

                FirstModelCandidate candidate = BuildCandidate(
                    rec, vram, ram, gpuName, sharedMemoryPrimary, usableSystemRamOverride,
                    installedContext.Runtime, storage, isStore, true, isAssigned, assignedRole,
                    isLocalFile: true, installedContext);
                if (!isAssigned && contentProfile == ModelContentProfileIds.Standard && installedPublisherRows is not null
                    && local.RepoId is { } installedRepoId
                    && HasExactNonStandardInstalledPublisherHint(local, installedPublisherRows[installedRepoId],
                        installedContext, utcNow, caps.Contains(ModelCapabilityIds.GeneralChat, StringComparer.Ordinal)))
                {
                    // A stored receipt and publisher tag can veto automatic setup,
                    // not classify the current bytes or alter explicit routing/selection.
                    candidate.Rank = 0;
                    candidate.Reason += " Matching recorded publisher metadata marks this artifact as outside the Standard starter lane. Select it manually if appropriate.";
                }
                // The installed bonus is decided once every downloadable candidate is known (see below).
                candidates.Add(candidate);
            }
        }

        // 2. Legacy seeds only supplement non-desktop callers or first-offline browsing.
        bool discoveryFirst = context?.DiscoveryFirst == true;
        using RuntimeStarterPackageConsensus? starterConsensus = discoveryFirst && !offline && freshness == "live"
            && context is { DiscoveryCatalog.Candidates.Count: > 0,
                Status: { GamingActive: false, GamingShutdownPending: false } }
            ? RuntimeStarterPackageConsensus.Capture(context.Runtime?.UnselectedManagedAdviceExecutables,
                context.RuntimeStarterFileIdentity, context.RuntimeStarterClock) : null;
        bool hasDiscovery = context?.DiscoveryCatalog?.LastSuccessUtc.HasValue == true;
        var ambiguousManagedDestinations = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<ModelDiscoveryCandidate> observations = discoveryFirst
            ? PublishedDiscoveryRows(context?.DiscoveryCatalog, ambiguousManagedDestinations)
            : context?.DiscoveryCatalog?.Candidates ?? Enumerable.Empty<ModelDiscoveryCandidate>();
        Dictionary<string, List<ModelDiscoveryCandidate>> discoveredByRepo = observations
            .Where(c => c.Disposition == "active" && c.DeclaredSizeBytes is > 0)
            .GroupBy(c => c.RepoId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var catalogRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<RecommendedModel> seeds = discoveryFirst && (!offline || hasDiscovery)
            ? Array.Empty<RecommendedModel>()
            : context?.Catalog ?? RecommendedModelsService.List;
        foreach (RecommendedModel catalogModel in seeds)
        {
            RecommendedModel model = catalogModel;
            if (!string.IsNullOrWhiteSpace(model.HuggingFaceRepoId)) catalogRepos.Add(model.HuggingFaceRepoId);
            // Any catalog model gets the same per-PC choice once the repository's real files are known (live listing).
            if (model.QuantVariants.Count == 0 && model.RequiredBackend == "text" && !model.IsFixedEngineModel
                && discoveredByRepo.TryGetValue(model.HuggingFaceRepoId ?? string.Empty, out List<ModelDiscoveryCandidate>? files))
            {
                List<RecommendedModelQuantVariant> live = ListingVariants(files);
                if (live.Count > 0)
                {
                    model = model.Clone();
                    model.QuantVariants = live;
                }
            }
            string quantKey = model.HuggingFaceRepoId + "|" + GgufFileNaming.QuantizationOrUnknown(model.QuantHint);
            seenRepoAndQuant.Add(quantKey);
            candidates.Add(BuildCandidate(
                model, vram, ram, gpuName, sharedMemoryPrimary, usableSystemRamOverride,
                context?.Runtime, storage, isStore, isInstalled: false, isAssigned: false, assignedRole: null,
                isLocalFile: false, context));
        }

        // 3. Live Hugging Face discovery candidates (non-ignored, active, sized GGUFs).
        if (context?.DiscoveryCatalog?.Candidates != null)
        {
            // Evaluate every active cached candidate before ranking. A popularity/RepoId pre-slice
            // can hide a newer or less popular model that is the only one fitting this machine.
            // The discovery catalog is already bounded by ModelDiscoveryCatalogStore.
            foreach ((string repoId, List<ModelDiscoveryCandidate> observedFiles) in discoveredByRepo)
            {
                if (catalogRepos.Contains(repoId)) continue;      // a catalog model already advises this repository
                // The live guided setup installs the exact publisher file (or every
                // part of one complete set) into the flat managed library. A matching
                // quantization is not an existing file, and an occupied basename is
                // not an invitation to replace or update the installed model.
                List<ModelDiscoveryCandidate> files = discoveryFirst && !offline
                    ? observedFiles.Where(file => !occupiedManagedNames.Contains(file.RepoFilePath[(file.RepoFilePath.LastIndexOf('/') + 1)..])).ToList()
                    : observedFiles;
                List<RecommendedModelQuantVariant> variants = ListingVariants(files);
                if (!discoveryFirst || offline)
                    variants = variants.Where(v => !seenRepoAndQuant.Contains(repoId + "|" + v.Label)).ToList();
                if (variants.Count == 0) continue;

                // Keep the advisory variants intact. Exact guided setup uses a
                // separate file roster whose Windows destinations are unambiguous.
                List<ModelDiscoveryCandidate>? deployableFiles = discoveryFirst && !offline
                    ? files.Where(file => !ambiguousManagedDestinations.Contains(file.Key)).ToList() : null;
                ModelDiscoveryCandidate disc = (deployableFiles is { Count: > 0 } ? deployableFiles : files)
                    .OrderByDescending(f => f.DeclaredSizeBytes).First();
                List<string> caps = InferCapabilities(disc.RepoFilePath, null, repoId, disc.DeclaredTags);
                string lane = ModelLaneClassifier.Assign(repoId, disc.RepoFilePath, disc.DeclaredTags).Lane;
                string shortName = repoId.Split('/').Last().Replace("-GGUF", string.Empty, StringComparison.OrdinalIgnoreCase);

                // Broad details remain advisory until a fitting exact artifact is bound.
                // A download must derive affirmative evidence from its own selected parts.
                bool publicUngatedVerified = files.All(file => file is
                {
                    Provider: "huggingface", PublicUngatedVerified: true, LastSeenUtc.Kind: DateTimeKind.Utc
                } && file.LastSeenUtc != default);
                DateTime? providerObservedUtc = publicUngatedVerified ? files.Min(file => file.LastSeenUtc) : null;

                RecommendedModel rec = new()
                {
                    Id = "disc:" + disc.Key[..Math.Min(12, disc.Key.Length)],
                    Title = shortName,
                    Category = "Discovered Hugging Face candidate",
                    Description = "Discovered via Hugging Face (" + string.Join(", ", files.SelectMany(f => f.DiscoveryCohorts).Distinct()) + "). Verify licence and run local evaluation before promoting.",
                    HuggingFaceRepoId = repoId,
                    ApproxParams = ExtractParamHint(disc.RepoFilePath),
                    QuantHint = "chosen for this PC",
                    CapabilityIds = caps,
                    ContentProfileId = lane,
                    EstimatedSizeBytes = variants.Min(v => v.TotalBytes),
                    SourceKind = "discovered",
                    PublisherUpdatedUtc = disc.PublisherUpdatedUtc,
                    PublisherDownloads = disc.PublisherDownloads,
                    PublicUngatedVerified = publicUngatedVerified,
                    ProviderObservedUtc = providerObservedUtc,
                    PublisherTrending = context?.DiscoveryCatalog is { } catalogue
                        && ModelDiscoveryObservation.CurrentBroadObservation(catalogue, utcNow) is { } observed
                        && files.All(file => file.Revision == disc.Revision
                            && ModelDiscoveryObservation.HasRevisionBoundTrending(file)
                            && ModelDiscoveryObservation.CandidateMetadataUtc(catalogue, file, utcNow) == observed),
                    DeclaredLicense = disc.DeclaredLicense,
                    HasVisionProjector = false,
                    SizeBasis = "exact_hf_listing",
                    RequiredBackend = "text",
                    Architecture = files.Select(f => f.DeclaredArchitecture).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)),
                    MixtureOfExperts = MixtureOfExpertsNaming.LooksLike(repoId),
                    QuantVariants = variants
                };

                candidates.Add(BuildCandidate(
                    rec, vram, ram, gpuName, sharedMemoryPrimary, usableSystemRamOverride,
                    context?.Runtime, storage, isStore, isInstalled: false, isAssigned: false, assignedRole: null,
                    isLocalFile: false, context, deployableFiles,
                    discoveryFirst && freshness == "live" && lane == ModelContentProfileIds.Standard ? guidedHeadroom : null,
                    starterConsensus));
            }
        }

        // A later inspection can retire the held package set. Do not rank
        // earlier matches from the same observation once it is no longer current.
        if (starterConsensus is not null && !starterConsensus.IsCurrent())
            foreach (var candidate in candidates.Where(candidate => candidate is
                { RuntimeRequirementState: "Satisfied", Model.SourceKind: "discovered" }))
                ApplyRuntimeAssessment(candidate, new(RuntimeRequirementVerdict.Unverified,
                    "The detected runtime package observation changed or expired. Text compatibility has not been verified.",
                    false), isStore);

        bool CanRecommendDownload(FirstModelCandidate candidate) =>
            !offline && candidate.Model.SourceKind == "discovered" && candidate.LicenseStatus == "permissive"
            && candidate.BackendAvailability is "ready" or "installable"
            && candidate.DiskStatus is not ("not_enough_space" or "quota_exceeded")
            && freshness == "live" && candidate.Model is { PublicUngatedVerified: true, ProviderObservedUtc: { } observed,
                ProviderRevision: not null, ProviderFiles.Count: > 0 }
            && observed <= utcNow && utcNow - observed <= ProviderObservationTtl;

        ApplyInstalledPreference(candidates, discoveryFirst ? CanRecommendDownload : null);

        List<FirstModelCandidate> ordered = candidates
            .OrderByDescending(c => c.Rank)
            // Below safety and fit, prefer actual public observations. These fields
            // do not set measured speed/quality and cannot enable promotion.
            .ThenByDescending(c => discoveryFirst && c.Model.PublisherTrending)
            .ThenByDescending(c => discoveryFirst ? c.Model.PublisherUpdatedUtc : null)
            .ThenByDescending(c => discoveryFirst ? c.Model.PublisherDownloads : null)
            .ThenByDescending(c => c.Model.EstimatedSizeBytes)
            .ToList();

        // A task-specific or explicit content-preference candidate may still be browsed,
        // but must never become the default standard general-chat starter.
        FirstModelCandidate? best = ordered.FirstOrDefault(candidate =>
            FirstModelStarterEligibility.CanRecommend(candidate)
            && (!discoveryFirst || candidate.IsInstalled || CanRecommendDownload(candidate)));
        List<FirstModelCapabilityGroup> groups = BuildCapabilityGroups(ordered, context,
            discoveryFirst ? candidate => candidate.IsInstalled || CanRecommendDownload(candidate) : null);
        List<FirstModelTierAlternative> generalAlternatives = groups
            .FirstOrDefault(g => g.CapabilityId == ModelCapabilityIds.GeneralChat && g.ContentProfileId == ModelContentProfileIds.Standard)
            ?.Alternatives ?? new List<FirstModelTierAlternative>();

        return new FirstModelAdvice
        {
            HardwareSummary = DescribeHardware(
                vram, ram, gpuName, sharedMemoryPrimary, physicalGpuPresent || vram > 0, acceleratorEligible)
                + DescribeMemorySnapshot(context?.Status?.RamAvailableBytes),
            GpuDetected = physicalGpuPresent || vram > 0,
            VramBytes = vram,
            RamBytes = ram,
            RecommendedId = best?.Model.Id,
            Headline = best == null
                ? discoveryFirst && offline
                    ? "PaRuX is offline and has no installed general-chat starter to recommend. You can browse saved options in Model Hub."
                    : "PaRuX could not estimate a comfortable general-chat starter from this shortlist. "
                      + "You can still compare task-specific candidates in Model Hub."
                : best.Model.Id.StartsWith("local:", StringComparison.Ordinal)
                    ? "Locally available model ready to use: " + best.Model.Title + ". " + best.Reason
                      + " This model is already present on this PC and ready to run immediately without downloading."
                    : "General-chat starter candidate: " + best.Model.Title + ". " + best.Reason
                      + " This is a hardware-fit estimate, not a task-quality winner; other tasks may need different models.",
            IsStoreEdition = isStore,
            DiscoveryFirst = discoveryFirst,
            OfflineMode = offline,
            CatalogFreshness = freshness,
            DiscoveryLastSuccessUtc = context?.DiscoveryCatalog?.LastSuccessUtc,
            DiscoveryLastBroadSuccessUtc = broadObservation,
            CatalogWarning = catalogWarning,
            DestinationFreeBytes = freeDisk,
            QuotaHeadroomBytes = quotaHeadroom,
            Candidates = ordered,
            CapabilityGroups = groups,
            Alternatives = generalAlternatives
        };
    }

    /// <summary>An installed model that is not much smaller than the best download keeps PaRuX from downloading anything.</summary>
    internal const double InstalledPreferenceMinimumSizeRatio = 0.40;
    internal const int InstalledPreferenceBonus = 1000;

    /// <summary>
    /// Installed models are preferred (no download needed) only when they are a fair match for this PC: at least
    /// <see cref="InstalledPreferenceMinimumSizeRatio"/> of the size of the best downloadable starter the hardware runs at the
    /// same or a better fit. A small helper model installed for another job (for example Create's 4B prompt assistant on a
    /// 16 GB card) no longer outranks a far better chat model; it stays listed as installed and usable.
    /// </summary>
    internal static void ApplyInstalledPreference(List<FirstModelCandidate> candidates,
        Func<FirstModelCandidate, bool>? eligibleDownload = null)
    {
        foreach (FirstModelCandidate local in candidates.Where(c => c.IsInstalled && c.Model.SourceKind == "installed" && c.Rank > 0).ToList())
        {
            FirstModelCandidate? bestDownload = candidates
                .Where(c => !c.IsInstalled && c.Rank >= local.Rank && FirstModelStarterEligibility.CanRecommend(c)
                    && (eligibleDownload is null || eligibleDownload(c)))
                .OrderByDescending(c => c.Rank).ThenByDescending(c => c.Model.EstimatedSizeBytes)
                .FirstOrDefault();
            if (bestDownload is null || bestDownload.Model.EstimatedSizeBytes <= 0
                || local.Model.EstimatedSizeBytes >= bestDownload.Model.EstimatedSizeBytes * InstalledPreferenceMinimumSizeRatio)
            {
                local.Rank += InstalledPreferenceBonus;
            }
        }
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
        bool isLocalFile,
        FirstModelAdvisorContext? context,
        IReadOnlyList<ModelDiscoveryCandidate>? discoveryFiles = null,
        RuntimeDedicatedVramHeadroom? guidedHeadroom = null, RuntimeStarterPackageConsensus? starterConsensus = null)
    {
        long? observedBudget = !sharedMemoryPrimary && guidedHeadroom is { RemainingBudgetBytes: >= 0 } observed
            && observed.RemainingBudgetBytes <= vram ? observed.RemainingBudgetBytes : null;
        model = ChooseAndBindPublisherQuant(model, vram, ram, sharedMemoryPrimary, usableSystemRamOverride,
            discoveryFiles, storage, observedBudget, out bool usedBudget, out bool floorAdmitted, out bool publisherPolicyConflict);
        if (usedBudget) vram = observedBudget!.Value;
        double runtimeMemoryFactor = RuntimeMemoryFactorFor(model);
        ModelSuitability suitability = Classify(
            ResidentBytes(model, ram), vram, ram, runtimeMemoryFactor, sharedMemoryPrimary, usableSystemRamOverride);

        (string confidence, string basis, string confReason) = EstimateReliability(
            model, vram, ram, sharedMemoryPrimary, isLocalFile);

        (string diskStatus, string? diskMsg) = EvaluateDisk(model.EstimatedSizeBytes, storage, isInstalled);
        (string licStatus, string? licDeclared) = EvaluateLicense(model);
        (string backendStatus, string? backendMsg) = EvaluateBackend(model, isStoreEdition, context);

        string reason = (isInstalled ? "Locally available on disk. " : string.Empty)
            + Explain(suitability, model, vram, ram, gpuName, runtimeMemoryFactor, sharedMemoryPrimary,
                usableSystemRamOverride ?? RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(ram),
                context?.Status?.RamAvailableBytes, usedBudget);
        if (usedBudget)
            reason += " The exact text offer estimate uses this selected Vulkan adapter's observed dedicated budget ("
                + GbMeasured(vram) + ", " + guidedHeadroom!.StatusCheckedUtc.ToString("HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)
                + "). It is not a reservation, runtime compatibility check, or measured speed.";
        else if (model.SourceKind == "discovered" && model.ContentProfileId == ModelContentProfileIds.Standard
            && context is { DiscoveryFirst: true })
            reason += " This is a capacity estimate, not current adapter-bound dedicated-memory evidence.";

        string requirements = BuildRequirementsSummary(model, isStoreEdition);
        string tradeoffs = BuildTradeoffsSummary(model, suitability, diskStatus, isInstalled);

        int rank = RankOf(suitability, model);
        if (diskStatus is "not_enough_space" or "quota_exceeded") rank = Math.Min(rank, 50);
        if (context?.DiscoveryFirst == true && model.SourceKind == "discovered" && !floorAdmitted)
        {
            rank = 0;
            reason += " No listed quantization fits at the automatic quality floor; this is a manual review only.";
        }

        if (publisherPolicyConflict)
        {
            rank = 0;
            reason += " The selected publisher file set has incompatible task metadata or inconsistent licence, capability or architecture information; review it manually.";
        }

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
            // Legacy benchmark summaries are keyed by file path; they cannot attest the current
            // model bytes, runtime build, accelerator or workload for a starter comparison.
            HasComparableBenchmark = false,
            MeasuredPerformanceNote = "No comparable speed verified for this starter",
            HasComparableQualityEvidence = false,
            QualityEvidenceState = "unmeasured",
            MeasuredQualityNote = "No comparable local task-quality evaluation yet",
            IsInstalled = isInstalled,
            IsCurrentlyAssigned = isAssigned,
            AssignedRole = assignedRole
        };

        return ApplyRuntimeRequirement(candidate, runtime, isStoreEdition, starterConsensus);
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
        else if (model.CapabilityIds.Contains(ModelCapabilityIds.Vision, StringComparer.Ordinal))
            parts.Add("mmproj projector not verified");
        if (isStoreEdition && model.RequiredBackend is "comfyui" or "speech")
            parts.Add("Store: external runtime locate required if missing");
        return string.Join(" · ", parts);
    }

    private static string BuildTradeoffsSummary(
        RecommendedModel model, ModelSuitability suitability, string diskStatus, bool isInstalled)
    {
        if (isInstalled) return suitability switch
        {
            ModelSuitability.TooLarge => "Already on disk, but not enough usable memory. Choose a smaller model or quantisation.",
            ModelSuitability.Unknown => "Already on disk. Memory fit has not been confirmed.",
            _ => "Already on disk; no download needed."
        };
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
        FirstModelCandidate candidate, InstalledRuntime? runtime, bool isStoreEdition,
        RuntimeStarterPackageConsensus? starterConsensus)
    {
        ModelRuntimeAssessment a = ModelRuntimeRequirements.EvaluateForStarter(
            candidate.Model.HuggingFaceRepoId, candidate.Model.Architecture, runtime,
            exactDeclaredArchitecture: candidate.Model is
            {
                SourceKind: "discovered", PublicUngatedVerified: true, ProviderRevision: not null, ProviderFiles.Count: > 0
            }, starterConsensus: starterConsensus);
        if (a.Verdict == RuntimeRequirementVerdict.Satisfied && runtime?.AmbiguousAdvicePackage == true)
            candidate.RuntimeRequirementMessage = "All detected managed packages list this text family; exact execution is not verified.";
        return ApplyRuntimeAssessment(candidate, a, isStoreEdition);
    }

    private static FirstModelCandidate ApplyRuntimeAssessment(FirstModelCandidate candidate, ModelRuntimeAssessment a, bool isStoreEdition)
    {
        if (a.Verdict == RuntimeRequirementVerdict.NotApplicable) return candidate;

        candidate.RuntimeRequirementState = a.Verdict.ToString();
        if (a.Verdict == RuntimeRequirementVerdict.Satisfied) return candidate;

        candidate.RuntimeRequirementMessage = a.Message;
        candidate.Reason = a.Message + " " + candidate.Reason;
        if (a.Verdict == RuntimeRequirementVerdict.Unverified)
        {
            candidate.BackendAvailability = "runtime_unverified";
            candidate.BackendMessage = a.Message;
        }
        else if (isStoreEdition && a.Verdict == RuntimeRequirementVerdict.NeedsRuntimeUpdate)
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

    private static DateTime? ReadBroadCatalogueObservation(ModelDiscoveryCatalog? catalogue, DateTime utcNow) =>
        catalogue is { LastBroadSuccessUtc: { Kind: DateTimeKind.Utc } broad,
            LastSuccessUtc: { Kind: DateTimeKind.Utc } latest }
        && utcNow.Kind == DateTimeKind.Utc && broad > DateTime.UnixEpoch && broad <= latest && latest <= utcNow
            ? broad : null;

    private static (string Freshness, string? Warning) ResolveCatalogFreshness(FirstModelAdvisorContext? context,
        DateTime utcNow, DateTime? broadObservation)
    {
        if (context?.DiscoveryCatalog == null) return ("curated_only", null);
        if (context.OfflineMode)
            return ("cached", "Offline mode is active; showing local, curated, and previously cached models.");
        ModelDiscoveryCatalog cat = context.DiscoveryCatalog;
        if (!string.IsNullOrWhiteSpace(cat.LastErrorCode))
            return ("stale", $"Discovery refresh reported '{cat.LastErrorCode}'; showing curated and last cached candidates.");
        // A later exact-repository success can admit exact files for ordinary
        // browsing, but cannot refresh coverage for default Guided advice.
        if (context.DiscoveryFirst && cat.BroadRefreshFailed)
            return ("stale", "The broad discovery refresh did not succeed. An exact repository lookup did not refresh the catalogue.");
        if (cat.LastSuccessUtc is not { } latest) return ("curated_only", null);
        if (latest.Kind != DateTimeKind.Utc || latest == default || latest > utcNow)
            return ("stale", "Discovery cache time could not be verified; refresh Model Hub when online.");
        if (context.DiscoveryFirst && broadObservation is null)
            return ("stale", "No broad discovery time could be verified. Exact repository results are available for browsing only.");
        DateTime reference = context.DiscoveryFirst ? broadObservation!.Value : latest;
        return utcNow - reference <= ProviderObservationTtl
            ? ("live", null)
            : ("stale", context.DiscoveryFirst
                ? "The last broad discovery is older than 24 hours; refresh Model Hub when online."
                : "Discovery cache is older than 24 hours; refresh Model Hub when online.");
    }

    private static List<FirstModelCapabilityGroup> BuildCapabilityGroups(
        List<FirstModelCandidate> candidates, FirstModelAdvisorContext? context,
        Func<FirstModelCandidate, bool>? canOfferAlternative)
    {
        var groups = new List<FirstModelCapabilityGroup>();
        foreach (string lane in new[] { ModelContentProfileIds.Standard, ModelContentProfileIds.Uncensored })
        {
            string suffix = lane == ModelContentProfileIds.Uncensored ? " — uncensored" : string.Empty;
            string laneNote = lane == ModelContentProfileIds.Uncensored
                ? "Explicit uncensored content preference; PaRuX safety controls still apply."
                : "Hardware-fit shortlist only. Quality and sustained speed for this exact file/runtime/task have not been validated.";

            groups.Add(BuildTextGroup(ModelCapabilityIds.GeneralChat, "General chat" + suffix, lane, laneNote));
            groups.Add(BuildTextGroup(ModelCapabilityIds.Reasoning, "Multi-step reasoning" + suffix, lane,
                lane == ModelContentProfileIds.Uncensored
                    ? "Uncensored reasoning candidates; evaluate correctness on fixed tasks."
                    : "Reasoning-focused candidates are not winners until fixed reasoning tasks and reliability are measured."));
            groups.Add(BuildTextGroup(ModelCapabilityIds.Coding, "Coding" + suffix, lane,
                lane == ModelContentProfileIds.Uncensored
                    ? "Uncensored code-specialist candidates; evaluate on real coding tests."
                    : "Code-specialist candidates require passing the same tests and patch tasks as the incumbent."));
            groups.Add(BuildDocumentsRagGroup(candidates, context, lane, canOfferAlternative));
            groups.Add(BuildTextGroup(ModelCapabilityIds.Vision, "Image understanding (vision)" + suffix, lane,
                "A discovered text-only fit is not a Vision recommendation without a verified projector pairing. Vision runtime fit and quality are not measured here."));
            groups.Add(BuildMediaGroup(ModelCapabilityIds.ImageGenerate, "Image generation" + suffix, lane,
                "Workflow-compatible checkpoint candidates; same-prompt image quality and generation time are not yet compared.", context));
            groups.Add(BuildMediaGroup(ModelCapabilityIds.ImageEdit, "Image editing" + suffix, lane,
                "Workflow-compatible editing candidates; edit fidelity and generation time are not yet compared.", context));
            groups.Add(BuildMediaGroup(ModelCapabilityIds.VideoGenerate, "Video generation" + suffix, lane,
                context?.MediaCatalogue != null
                    ? "Workflow-compatible video checkpoint candidates; generation speed depends heavily on VRAM and clip length."
                    : "No supported video candidate with matching local quality/performance evidence is in this starter catalog.",
                context));
            groups.Add(BuildAudioTranscribeGroup(context, lane));
            groups.Add(BuildAudioSpeakGroup(context, lane));
            groups.Add(BuildAudioMusicGroup(context, lane));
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

            // A text-only publisher pin or a legacy filename match does not
            // certify a paired Vision candidate. Keep both manually browsable.
            Func<FirstModelCandidate, bool>? canOfferTaskAlternative = canOfferAlternative;
            if (capabilityId == ModelCapabilityIds.Vision)
                canOfferTaskAlternative = c => (c.Model.RequiredBackend is not (null or "text") || c.Model.HasObservedRecordedProjectorPair)
                    && (canOfferAlternative?.Invoke(c) ?? true);
            List<FirstModelTierAlternative> alternatives = BuildAlternatives(
                groupCandidates, context?.IsStoreEdition ?? false, canOfferTaskAlternative);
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
        List<FirstModelCandidate> candidates, FirstModelAdvisorContext? context, string contentProfileId,
        Func<FirstModelCandidate, bool>? canOfferAlternative)
    {
        List<FirstModelCandidate> ragCandidates = candidates
            .Where(c => c.Model.ContentProfileId == contentProfileId
                && c.Model.CapabilityIds.Contains(ModelCapabilityIds.DocumentsRag, StringComparer.Ordinal))
            .OrderByDescending(c => c.Rank)
            .ThenBy(c => c.Model.EstimatedSizeBytes)
            .ToList();

        var alternatives = BuildAlternatives(ragCandidates, context?.IsStoreEdition ?? false, canOfferAlternative);
        if (contentProfileId == ModelContentProfileIds.Standard
            && context?.OnnxRetrievalInstalled == true
            && alternatives.All(a => a.Tier != "installed"))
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
            Title = contentProfileId == ModelContentProfileIds.Uncensored
                ? "Documents & RAG — uncensored"
                : "Documents & RAG (embeddings / rerankers)",
            ContentProfileId = contentProfileId,
            EvidenceState = ModelAdviceEvidenceStates.Provisional,
            EvidenceNote = contentProfileId == ModelContentProfileIds.Uncensored
                ? "Uncensored QA models tagged for document retrieval; local ONNX embeddings remain standard."
                : "Document retrieval uses local ONNX embeddings/rerankers by default; GGUF embedders are optional alternatives.",
            TextCandidates = ragCandidates,
            Alternatives = alternatives
        };
    }

    private static FirstModelCapabilityGroup BuildMediaGroup(
        string capabilityId, string title, string contentProfileId, string evidenceNote, FirstModelAdvisorContext? context)
    {
        if (context?.MediaCatalogue == null)
        {
            return new FirstModelCapabilityGroup
            {
                CapabilityId = capabilityId,
                Title = title,
                ContentProfileId = contentProfileId,
                EvidenceState = ModelAdviceEvidenceStates.Provisional,
                EvidenceNote = evidenceNote,
                MediaCandidates = contentProfileId == ModelContentProfileIds.Standard
                    ? RecommendedCheckpointsService.List
                        .Where(candidate => string.Equals(candidate.CapabilityId, capabilityId, StringComparison.Ordinal))
                        .ToList()
                    : new List<RecommendedCheckpoint>()
            };
        }

        List<RecommendedCheckpoint> checkpoints = CollectMediaCheckpoints(context.MediaCatalogue, capabilityId, contentProfileId);
        if (capabilityId == ModelCapabilityIds.VideoGenerate && checkpoints.Count == 0)
        {
            evidenceNote = "No supported video candidate with matching local quality/performance evidence is in this starter catalog.";
        }
        bool storeBlocks = context.IsStoreEdition && !context.ComfyUiInstalled;
        List<FirstModelTierAlternative> alternatives = BuildMediaAlternatives(checkpoints, storeBlocks, "Requires ComfyUI runtime.", "Store edition: requires locating an existing ComfyUI installation.");

        return new FirstModelCapabilityGroup
        {
            CapabilityId = capabilityId,
            Title = title,
            ContentProfileId = contentProfileId,
            EvidenceState = ModelAdviceEvidenceStates.Provisional,
            EvidenceNote = evidenceNote,
            MediaCandidates = checkpoints,
            Alternatives = alternatives
        };
    }

    private static List<RecommendedCheckpoint> CollectMediaCheckpoints(
        MediaCatalogue catalogue, string capabilityId, string contentProfileId)
    {
        var checkpoints = new List<RecommendedCheckpoint>();
        string checkpointType = capabilityId switch
        {
            ModelCapabilityIds.ImageEdit => "edit",
            ModelCapabilityIds.VideoGenerate => "video",
            ModelCapabilityIds.AudioMusic => "music",
            ModelCapabilityIds.AudioSpeak => "speech-tts",
            ModelCapabilityIds.AudioTranscribe => "speech-stt",
            _ => "image"
        };
        foreach (MediaCatalogueFamily fam in catalogue.Families
                     .Where(f => f.IsSupported && string.Equals(f.Capability, capabilityId, StringComparison.Ordinal)))
        {
            foreach (MediaCatalogueVariant v in fam.Variants.Where(v => v.Lane == contentProfileId && !string.IsNullOrWhiteSpace(v.Repository)))
            {
                checkpoints.Add(new RecommendedCheckpoint
                {
                    Id = v.Id,
                    Title = v.Title,
                    Type = checkpointType,
                    CapabilityId = capabilityId,
                    Description = v.BaseCompat,
                    HuggingFaceRepoId = v.Repository!,
                    FileName = v.FileName,
                    DownloadUrl = v.DownloadUrl ?? string.Empty,
                    EstimatedSizeBytes = v.SizeBytes ?? 0
                });
            }
        }
        return checkpoints;
    }

    private static List<FirstModelTierAlternative> BuildMediaAlternatives(
        List<RecommendedCheckpoint> checkpoints, bool storeBlocks, string runtimeNote, string storeTradeoff)
    {
        var alternatives = new List<FirstModelTierAlternative>();
        if (checkpoints.Count == 0) return alternatives;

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
            Tradeoff = storeBlocks ? storeTradeoff : "Smaller precision/footprint.",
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
                Tradeoff = storeBlocks ? storeTradeoff : runtimeNote,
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
                Tradeoff = storeBlocks ? storeTradeoff : "Higher VRAM/RAM requirement and longer generation time.",
                EstimateConfidence = qualityPick.EstimatedSizeBytes > 0 ? "medium" : "low",
                IsAvailableInCurrentEdition = !storeBlocks
            });
        }
        return alternatives;
    }

    private static FirstModelCapabilityGroup BuildAudioTranscribeGroup(FirstModelAdvisorContext? context, string contentProfileId) =>
        BuildFixedSpeechGroup(context, contentProfileId, ModelCapabilityIds.AudioTranscribe,
            "Speech-to-Text (STT)", "engine:parakeet-stt", "Parakeet TDT 0.6B v3 (Speech-to-Text)", "fast",
            "Local transcription uses the fixed Parakeet TDT 0.6B v3 snapshot.");

    private static FirstModelCapabilityGroup BuildAudioSpeakGroup(FirstModelAdvisorContext? context, string contentProfileId) =>
        BuildFixedSpeechGroup(context, contentProfileId, ModelCapabilityIds.AudioSpeak,
            "Text-to-Speech (TTS)", "engine:kokoro-tts", "Kokoro-82M (Text-to-Speech)", "balanced",
            "Local synthesis uses the fixed Kokoro-82M engine and its local voices.");

    private static FirstModelCapabilityGroup BuildFixedSpeechGroup(
        FirstModelAdvisorContext? context, string contentProfileId, string capabilityId, string title,
        string routeId, string routeTitle, string tier, string routeNote)
    {
        bool storeBlocked = context is { IsStoreEdition: true, SpeechEngineInstalled: false };
        bool standard = contentProfileId == ModelContentProfileIds.Standard;
        const string assetNote = "Runtime package detection does not verify local model or voice assets.";
        // The Speech runtime has no catalogue-to-loader selection contract. A catalogue listing,
        // however complete, cannot determine which files the actual speech request will open.
        var alternatives = new List<FirstModelTierAlternative>();
        if (standard)
        {
            alternatives.Add(new FirstModelTierAlternative
            {
                Tier = tier,
                CandidateId = routeId,
                Title = routeTitle,
                Reason = "Fixed local Speech route. " + assetNote,
                Tradeoff = storeBlocked ? "Microsoft Store edition: locate an existing Speech runtime."
                    : "Open Speech & Audio to configure the runtime and check local assets.",
                EstimateConfidence = "unknown",
                IsInstalled = false,
                IsAvailableInCurrentEdition = !storeBlocked
            });
        }

        return new FirstModelCapabilityGroup
        {
            CapabilityId = capabilityId,
            Title = standard ? title : title + " — uncensored",
            ContentProfileId = contentProfileId,
            EvidenceState = ModelAdviceEvidenceStates.Provisional,
            EvidenceNote = routeNote + " " + assetNote + " Catalogue entries cannot select an alternate Speech model.",
            Alternatives = alternatives
        };
    }

    private static FirstModelCapabilityGroup BuildAudioMusicGroup(FirstModelAdvisorContext? context, string contentProfileId)
    {
        bool storeBlocked = context is { IsStoreEdition: true, ComfyUiInstalled: false };
        bool installed = context?.ComfyUiInstalled ?? false;
        List<RecommendedCheckpoint> checkpoints = context?.MediaCatalogue != null
            ? CollectMediaCheckpoints(context.MediaCatalogue, ModelCapabilityIds.AudioMusic, contentProfileId)
            : new List<RecommendedCheckpoint>();

        var alts = BuildMediaAlternatives(checkpoints, storeBlocked, "Requires ComfyUI runtime.", "Microsoft Store edition: locate an existing ComfyUI installation.");
        if (contentProfileId == ModelContentProfileIds.Standard && alts.All(a => a.CandidateId != "ace-step-1.5-turbo"))
        {
            alts.Add(new FirstModelTierAlternative
            {
                Tier = "quality",
                CandidateId = "engine:ace-step-1.5-turbo",
                Title = "ACE-Step 1.5 Turbo (Music Generation)",
                Reason = "Built-in ComfyUI music generation workflow (Create > Music).",
                Tradeoff = storeBlocked ? "Microsoft Store edition: locate an existing ComfyUI installation." : "Requires ComfyUI runtime.",
                EstimateConfidence = "medium",
                IsInstalled = installed,
                IsAvailableInCurrentEdition = !storeBlocked
            });
        }

        return new FirstModelCapabilityGroup
        {
            CapabilityId = ModelCapabilityIds.AudioMusic,
            Title = contentProfileId == ModelContentProfileIds.Uncensored ? "Music generation — uncensored" : "Music generation",
            ContentProfileId = contentProfileId,
            EvidenceState = ModelAdviceEvidenceStates.Provisional,
            EvidenceNote = "PaRuX generates full-length music locally using ACE-Step 1.5 Turbo through ComfyUI.",
            MediaCandidates = checkpoints,
            Alternatives = alts
        };
    }

    private static List<FirstModelTierAlternative> BuildAlternatives(
        List<FirstModelCandidate> groupCandidates, bool isStoreEdition,
        Func<FirstModelCandidate, bool>? canOfferAlternative)
    {
        var result = new List<FirstModelTierAlternative>();
        if (groupCandidates.Count == 0) return result;

        var runnable = groupCandidates.Where(c => c.Rank > 0 && c.Suitability != nameof(ModelSuitability.TooLarge)
            && (canOfferAlternative?.Invoke(c) ?? true)).ToList();
        if (runnable.Count == 0) return result;

        // 1. Installed alternative (already on disk)
        FirstModelCandidate? installed = runnable.FirstOrDefault(c => c.IsInstalled);
        if (installed != null)
        {
            installed.RecommendedTier ??= "installed";
            result.Add(ToAlternative("installed", installed, isStoreEdition,
                "Already installed on this PC; ready to use without downloading."));
        }

        // 2. Fast alternative is a footprint estimate, not a path-history speed winner.
        var fastPool = runnable.Where(c => c.Model.Id != installed?.Model.Id).ToList();
        FirstModelCandidate? fast = fastPool
            .Where(c => c.Suitability == nameof(ModelSuitability.FitsOnGpu))
            .OrderBy(c => c.Model.EstimatedSizeBytes)
            .FirstOrDefault()
            ?? fastPool.OrderBy(c => c.Model.EstimatedSizeBytes).FirstOrDefault();

        if (fast != null && result.All(a => a.CandidateId != fast.Model.Id))
        {
            fast.RecommendedTier ??= "fast";
            string reason = $"Smallest fitting footprint ({Gb(fast.Model.EstimatedSizeBytes)}) for lower memory pressure; no comparable speed verified.";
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
        return generalPurpose ? baseRank + 20 : baseRank;
    }

    /// <summary>Keep the one newest active immutable publisher revision per repository.
    /// Missing/ambiguous newest observations must not fall through to a previously seen revision.</summary>
    private static IEnumerable<ModelDiscoveryCandidate> PublishedDiscoveryRows(ModelDiscoveryCatalog? catalog,
        ISet<string> ambiguousManagedDestinations)
    {
        if (catalog?.LastSuccessUtc is not { } lastSuccess) yield break;
        // A freshly observed ignored file still witnesses the publisher revision
        // and a conflicting flat destination. It cannot itself be recommended.
        foreach (var repository in catalog.Candidates.Where(c => c is { Lifecycle: "Candidate" }
                     && (c.Disposition == "active" || IsIgnoredPublisherObservation(c)))
                     .GroupBy(c => c.RepoId, StringComparer.OrdinalIgnoreCase))
        {
            DateTime latest = repository.Max(c => c.LastSeenUtc);
            string[] winners = repository.Where(c => c.LastSeenUtc == latest).Select(c => c.Revision)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (latest == default || latest > lastSuccess || winners.Length != 1
                || !ModelRevisionIdentity.IsValid(winners[0])) continue;

            ModelDiscoveryCandidate[] roster = repository.Where(c => c.LastSeenUtc == latest
                && string.Equals(c.Revision, winners[0], StringComparison.OrdinalIgnoreCase)).ToArray();
            // ModelDownloadPlanner.PlanFile projects the publisher basename and
            // ModelDownloadService installs it under the flat ModelsDirectory.
            // Inspect the whole raw immutable roster, including an alias that
            // cannot itself pass verification, before admitting any exact pin.
            foreach (var group in roster.Where(file => ModelDiscoveryIdentity.IsSafeRepoFilePath(file.RepoFilePath))
                         .GroupBy(file => Path.GetFileName(file.RepoFilePath), StringComparer.OrdinalIgnoreCase))
                if (group.Count() > 1)
                    foreach (ModelDiscoveryCandidate file in group)
                        ambiguousManagedDestinations.Add(file.Key);

            foreach (ModelDiscoveryCandidate file in roster)
                if (file.Disposition == "active" && file.Provider == "huggingface"
                    && ModelDiscoveryIdentity.IsSafeRepoFilePath(file.RepoFilePath)
                    && file.RepoFilePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                    && file.DeclaredSizeBytes is > 0
                    && ModelDiscoveryIdentity.NormalizeSha256(file.DeclaredSha256) != null
                    && !string.IsNullOrWhiteSpace(file.DeclaredLicense)
                    && !ModelLicenseReviewRules.RequiresReview(file.DeclaredLicense, metadataRetrieved: true)
                    && ModelLaneClassifier.Assign(file.RepoId, file.RepoFilePath, file.DeclaredTags).Lane == ModelContentProfileIds.Standard)
                    yield return file;
        }

        bool IsIgnoredPublisherObservation(ModelDiscoveryCandidate row) =>
            row is { Disposition: "ignored", Provider: ModelDiscoveryIdentity.Provider, LastSeenUtc.Kind: DateTimeKind.Utc }
            && row.LastSeenUtc != default && row.LastSeenUtc <= lastSuccess
            && ModelDiscoveryIdentity.IsSafeRepoId(row.RepoId)
            && ModelRevisionIdentity.Normalize(row.Revision) == row.Revision
            && ModelDiscoveryIdentity.IsSafeRepoFilePath(row.RepoFilePath)
            && row.RepoFilePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            && row.Key == ModelDiscoveryIdentity.Key(row.RepoId, row.Revision, row.RepoFilePath)
            && row.PinnedUrl == ModelDiscoveryIdentity.PinnedUrl(row.RepoId, row.Revision, row.RepoFilePath);
    }

    private static bool HasExactNonStandardInstalledPublisherHint(ManagedModelInfo local,
        IEnumerable<ModelDiscoveryCandidate> publisherRows, FirstModelAdvisorContext context,
        DateTime nowUtc, bool advertisesGeneralChat)
    {
        DateTime? lastSuccess = context.DiscoveryCatalog?.LastSuccessUtc;
        if (local.SplitSet is null)
            return HasExactNonStandardPublisherHint(local, publisherRows, lastSuccess, nowUtc, advertisesGeneralChat);
        if (context.RecordedInstalledSplitAdvice is not { } recordedSplits
            || !recordedSplits.TryGetValue(local, out var recorded))
            return false;
        return HasExactNonStandardSplitPublisherHint(local, recorded, publisherRows, lastSuccess, nowUtc, advertisesGeneralChat);
    }

    /// <summary>Negative-only use of same-inventory, recorded whole-set provenance.
    /// No local bytes are reopened, and a mismatch or partial observation does not classify the installed model.</summary>
    private static bool HasExactNonStandardSplitPublisherHint(ManagedModelInfo local,
        ManagedSplitSetAdmission.ReviewSnapshot recorded, IEnumerable<ModelDiscoveryCandidate> publisherRows,
        DateTime? lastSuccessUtc, DateTime nowUtc, bool advertisesGeneralChat)
    {
        if (local.SplitSet is not { Complete: true, MissingPartIndexes.Count: 0 } set
            || set.PartCount != recorded.Parts.Length || set.PartCount is < 2 or > 120
            || !set.PartFileNames.SequenceEqual(recorded.Parts.Select(part => part.FileName), StringComparer.Ordinal)
            || local.FileName != recorded.Parts[0].FileName || local.LastWriteTimeUtc != recorded.Parts[0].WriteUtc
            || local.RepoId != recorded.RepoId || local.SizeBytes <= 0
            || lastSuccessUtc is not { Kind: DateTimeKind.Utc } lastSuccess || lastSuccess > nowUtc)
            return false;

        // A newer immutable revision, an ambiguous rank at that observation, or a duplicate
        // flat destination all leave the old installed artifact unclassified by publisher evidence.
        ModelDiscoveryCandidate[] rows = publisherRows.Where(row =>
            row.Provider == ModelDiscoveryIdentity.Provider && row.ProviderAdapterVersion == ModelDiscoveryIdentity.AdapterVersion
            && row.Lifecycle == "Candidate" && row.Disposition is ("active" or "ignored")).ToArray();
        if (rows.Length == 0) return false;
        DateTime newest = rows.Max(row => row.LastSeenUtc);
        if (newest.Kind != DateTimeKind.Utc || newest == default || newest > lastSuccess || newest > nowUtc
            || nowUtc - newest > ProviderObservationTtl)
            return false;
        ModelDiscoveryCandidate[] current = rows.Where(row => row.LastSeenUtc == newest).ToArray();
        if (current.Any(row => row.LastSeenUtc.Kind != DateTimeKind.Utc
            || row.RepoId != recorded.RepoId || row.Revision != recorded.Revision)) return false;
        var byDestination = current.Where(row => ModelDiscoveryIdentity.IsSafeRepoFilePath(row.RepoFilePath))
            .ToLookup(row => row.RepoFilePath[(row.RepoFilePath.LastIndexOf('/') + 1)..], StringComparer.OrdinalIgnoreCase);

        string? commonLane = null, commonPipeline = null;
        long remaining = local.SizeBytes;
        foreach (var part in recorded.Parts)
        {
            if (part.Size <= 0 || part.Size > remaining) return false;
            remaining -= part.Size;
            ModelDiscoveryCandidate[] matches = byDestination[part.FileName].Take(2).ToArray();
            if (matches is not [var matched] || matched.Disposition != "active" || !matched.PublicUngatedVerified
                || matched.RepoFilePath != part.PublisherPath || matched.DeclaredSizeBytes != part.Size
                || ModelDiscoveryIdentity.NormalizeSha256(matched.DeclaredSha256) != part.Sha256
                || !string.Equals(matched.DeclaredLicense, recorded.License, StringComparison.OrdinalIgnoreCase)
                || matched.Key != ModelDiscoveryIdentity.Key(recorded.RepoId, recorded.Revision, part.PublisherPath)
                || matched.PinnedUrl != ModelDiscoveryIdentity.PinnedUrl(recorded.RepoId, recorded.Revision, part.PublisherPath)
                || matched.DeclaredPipelineTag is { } pipeline && !GeneralChatPublisherPipeline.IsCanonical(pipeline))
                return false;
            string lane = ModelLaneClassifier.Assign(null, null, matched.DeclaredTags).Lane;
            if (commonLane is null) (commonLane, commonPipeline) = (lane, matched.DeclaredPipelineTag);
            else if (commonLane != lane || commonPipeline != matched.DeclaredPipelineTag) return false;
        }
        return remaining == 0 && (commonLane == ModelContentProfileIds.Uncensored
            || advertisesGeneralChat && commonPipeline is not null && !GeneralChatPublisherPipeline.AllowsGeneralChat(commonPipeline));
    }

    private static bool HasExactNonStandardPublisherHint(ManagedModelInfo local,
        IEnumerable<ModelDiscoveryCandidate> publisherRows, DateTime? lastSuccessUtc, DateTime nowUtc,
        bool advertisesGeneralChat)
    {
        if (local.SplitSet is not null || local.Provenance is not { IntegrityStatus: "verified" } pin
            || local.RepoId != pin.RepoId || !ModelDiscoveryIdentity.IsSafeRepoId(pin.RepoId)
            || ModelRevisionIdentity.Normalize(pin.Revision) is not { } revision || pin.Revision != revision
            || pin.RepoFilePath is not { } path || !ModelDiscoveryIdentity.IsSafeRepoFilePath(path)
            || !path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || path[(path.LastIndexOf('/') + 1)..] != local.FileName
            || pin.SizeBytes <= 0 || pin.SizeBytes != local.SizeBytes
            || local.LastWriteTimeUtc.Kind != DateTimeKind.Utc || local.LastWriteTimeUtc == default
            || pin.FileLastWriteUtc.Kind != DateTimeKind.Utc || pin.FileLastWriteUtc != local.LastWriteTimeUtc
            || ModelDiscoveryIdentity.NormalizeSha256(pin.ExpectedSha256) is not { } digest
            || ModelDiscoveryIdentity.NormalizeSha256(pin.ComputedSha256) != digest
            || lastSuccessUtc is not { Kind: DateTimeKind.Utc } lastSuccess || lastSuccess > nowUtc)
            return false;

        string url = ModelDiscoveryIdentity.PinnedUrl(pin.RepoId, revision, path);
        if (pin.PinnedSourceUrl != url) return false;

        ModelDiscoveryCandidate[] rows = publisherRows.Where(row =>
            row.Provider == ModelDiscoveryIdentity.Provider && row.Lifecycle == "Candidate"
            && row.Disposition == "active").ToArray();
        if (rows.Length == 0) return false;
        DateTime newest = rows.Max(row => row.LastSeenUtc);
        if (newest.Kind != DateTimeKind.Utc || newest == default || newest > lastSuccess || newest > nowUtc
            || nowUtc - newest > ProviderObservationTtl
            || rows.Any(row => row.LastSeenUtc == newest && row.Revision != revision))
            return false;

        // Count aliases before comparing content evidence. One valid row may
        // not resolve a duplicate or a case-aliased sibling on the same path.
        ModelDiscoveryCandidate[] matches = rows.Where(row => row.LastSeenUtc == newest
                && string.Equals(row.RepoFilePath, path, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return matches is [var observed] && observed.RepoId == pin.RepoId && observed.RepoFilePath == path
            && observed.Key == ModelDiscoveryIdentity.Key(pin.RepoId, revision, path)
            && observed.PinnedUrl == url && observed.DeclaredSizeBytes == pin.SizeBytes
            && ModelDiscoveryIdentity.NormalizeSha256(observed.DeclaredSha256) == digest
            && (ModelLaneClassifier.Assign(null, null, observed.DeclaredTags).Lane == ModelContentProfileIds.Uncensored
                || advertisesGeneralChat && !GeneralChatPublisherPipeline.AllowsGeneralChat(observed.DeclaredPipelineTag));
    }

    private static List<RecommendedModelQuantVariant> ListingVariants(IEnumerable<ModelDiscoveryCandidate> files) =>
        QuantVariantBuilder.FromListing(ToListing(files));

    private static IEnumerable<GgufSplitSetGrouper.Entry> ToListing(IEnumerable<ModelDiscoveryCandidate> files) =>
        files.Select(f => new GgufSplitSetGrouper.Entry(f.RepoFilePath, f.DeclaredSizeBytes ?? 0, f.DeclaredSha256));

    private static RecommendedModel ChooseAndBindPublisherQuant(RecommendedModel model, long vram, long ram,
        bool sharedMemoryPrimary, long? usableSystemRamOverride, IReadOnlyList<ModelDiscoveryCandidate>? files,
        AiStorageBudgetStatus? storage, long? guidedDedicatedBudget, out bool usedBudget,
        out bool floorAdmitted, out bool publisherPolicyConflict)
    {
        usedBudget = false;
        publisherPolicyConflict = false;
        if (files is not { Count: > 0 } || model.QuantVariants is not { Count: > 0 } variants)
            return ChooseQuantForThisPc(model, vram, ram, sharedMemoryPrimary, usableSystemRamOverride, out floorAdmitted, out _);

        string? revision = ModelRevisionIdentity.Normalize(files[0].Revision);
        if (revision != null && files.Any(file => !string.Equals(file.Revision, revision, StringComparison.Ordinal)))
            revision = null;
        // Index the complete observed listing before filtering so an unverified duplicate
        // is not silently discarded to make a namesake appear uniquely identified.
        var choices = ModelDownloadPlanner.BuildQuantChoices(ToListing(files)).ToLookup(choice =>
            PublisherVariantKey(choice.Quantization, choice.SetName));
        var sources = files.ToLookup(file => file.RepoFilePath, StringComparer.Ordinal);
        var eligible = new List<RecommendedModelQuantVariant>();
        foreach (RecommendedModelQuantVariant variant in variants)
        {
            RecommendedModel exact = model.Clone();
            BindPublisherArtifact(exact, variant, choices, sources, revision, out _);
            if (exact.ProviderFiles.Count > 0) eligible.Add(variant);
        }
        if (eligible.Count > 0)
        {
            if (guidedDedicatedBudget is { } confirmed)
            {
                vram = confirmed; // Restrict both exact variant choice and the final advice; zero is meaningful.
                usedBudget = true;
            }
            // Recommend a complete artifact that satisfies the observed storage budget,
            // not the best in-memory quant followed by a repo-wide storage refusal.
            // Zero is a real limit; unknown storage does not add a fit requirement.
            var diskEligible = storage is null ? eligible : eligible.Where(variant =>
                EvaluateDisk(variant.TotalBytes, storage, isInstalled: false).Status
                    is not ("not_enough_space" or "quota_exceeded")).ToList();
            var chosen = diskEligible.Count > 0 ? ChooseExact(diskEligible, out publisherPolicyConflict) : null;
            // Keep the existing advisory and its concrete disk/quota explanation
            // when no exact artifact crosses both gates. This is not a storage override.
            if (chosen is null && diskEligible.Count != eligible.Count)
                chosen = ChooseExact(eligible, out publisherPolicyConflict);
            if (chosen is not null)
            {
                floorAdmitted = true;
                return chosen;
            }
        }

        RecommendedModel? ChooseExact(List<RecommendedModelQuantVariant> available, out bool conflict)
        {
            // The quant ladder estimates placement from a fixed reserve. The final advice
            // also accounts for runtime overhead, conservative RAM and shared memory.
            // Start with variants that satisfy that exact same classifier; do not turn a
            // higher ladder choice into a memory refusal when a complete alternative fits.
            var fitting = available.Select(variant => (Variant: variant, Fit: Classify(
                ResidentBytes(variant.TotalBytes, variant.OnDemandBytes, ram), vram, ram,
                RuntimeMemoryFactorFor(model), sharedMemoryPrimary, usableSystemRamOverride)))
                .Where(row => row.Fit is ModelSuitability.FitsOnGpu or ModelSuitability.SplitWithRam or ModelSuitability.CpuOnly)
                .ToArray();
            var fullDedicatedGpu = !sharedMemoryPrimary
                ? fitting.Where(row => row.Fit == ModelSuitability.FitsOnGpu).Select(row => row.Variant).ToList()
                : [];
            conflict = false;
            if (fullDedicatedGpu.Count > 0)
            {
                var full = RankExact(fullDedicatedGpu, out conflict);
                if (full is not null) return full;
            }
            return RankExact(fitting.Select(row => row.Variant).ToList(), out conflict);
        }

        RecommendedModel? RankExact(List<RecommendedModelQuantVariant> available, out bool conflict)
        {
            conflict = false;
            if (available.Count == 0) return null;
            RecommendedModel recommendable = model.Clone();
            recommendable.QuantVariants = available;
            RecommendedModel sized = ChooseQuantForThisPc(recommendable, vram, ram, sharedMemoryPrimary,
                usableSystemRamOverride, out bool admitted, out RecommendedModelQuantVariant? winner);
            if (!admitted || winner is null) return null;
            BindPublisherArtifact(sized, winner, choices, sources, revision, out conflict);
            sized.QuantVariants = variants; // Keep the full advisory listing, not only downloadable choices.
            return sized;
        }

        // If no authenticated variant crosses the same floor/fit gates, retain the
        // familiar advisory sizing and conflict explanation but never add a pin.
        RecommendedModel advisory = ChooseQuantForThisPc(model, vram, ram, sharedMemoryPrimary,
            usableSystemRamOverride, out floorAdmitted, out RecommendedModelQuantVariant? advisoryChoice);
        if (floorAdmitted && advisoryChoice != null)
        {
            RecommendedModel inspection = advisory.Clone();
            BindPublisherArtifact(inspection, advisoryChoice, choices, sources, revision, out publisherPolicyConflict);
            advisory.Architecture = inspection.Architecture;
        }
        return advisory;
    }

    private static (string Quantization, string SetName) PublisherVariantKey(string quantization, string setName) =>
        (quantization.ToUpperInvariant(), setName.ToUpperInvariant());

    private static void BindPublisherArtifact(RecommendedModel model, RecommendedModelQuantVariant chosen,
        ILookup<(string Quantization, string SetName), ModelQuantChoice> choices,
        ILookup<string, ModelDiscoveryCandidate> sourceRows, string? revision, out bool publisherPolicyConflict)
    {
        publisherPolicyConflict = false;
        // A sibling's runtime architecture cannot certify or disqualify the
        // selected artifact. Rebuild this advisory field from its own rows.
        model.Architecture = null;
        // A fit variant has the set name, but cannot distinguish directories.
        ModelQuantChoice[] matches = choices[PublisherVariantKey(chosen.Label, chosen.SetName)].Take(2).ToArray();
        if (matches.Length != 1) return;
        ModelQuantChoice match = matches[0];
        if (!match.Complete || match.PartCount <= 0 || match.PartCount != match.FilePaths.Count
            || match.PartCount != match.PartSizeBytes.Count || match.PartCount != match.PartSha256.Count
            || match.SizeBytes != chosen.TotalBytes) return;

        if (revision == null) return;

        var distinctPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var advertisedCapabilities = new HashSet<string>(model.CapabilityIds, StringComparer.Ordinal);
        var parts = new List<RecommendedModelPublisherFile>(match.PartCount);
        DateTime observedUtc = DateTime.MaxValue;
        string? selectedArchitecture = null;
        for (int i = 0; i < match.PartCount; i++)
        {
            string path = match.FilePaths[i];
            string? digest = ModelDiscoveryIdentity.NormalizeSha256(match.PartSha256[i]);
            long bytes = match.PartSizeBytes[i];
            if (!ModelDiscoveryIdentity.IsSafeRepoFilePath(path) || !distinctPaths.Add(path) || bytes <= 0 || digest == null)
                return;
            // Hardware fit chooses an artifact, not the repository's representative row.
            // Every selected part must support the same policy claim as the proposed model.
            ModelDiscoveryCandidate[] exactRows = sourceRows[path].Take(2).ToArray();
            if (exactRows is not [var file] || file.DeclaredSizeBytes != bytes
                || ModelDiscoveryIdentity.NormalizeSha256(file.DeclaredSha256) != digest
                || file is not { Provider: "huggingface", PublicUngatedVerified: true, LastSeenUtc.Kind: DateTimeKind.Utc }
                || file.LastSeenUtc == default)
                return;
            // An exact hash identifies the bytes, not their suitability for
            // Chat. Use a known negative task declaration only as a veto.
            if ((model.ContentProfileId == ModelContentProfileIds.Standard
                    && advertisedCapabilities.Contains(ModelCapabilityIds.GeneralChat)
                    && !GeneralChatPublisherPipeline.AllowsGeneralChat(file.DeclaredPipelineTag))
                || !string.Equals(file.DeclaredLicense?.Trim(), model.DeclaredLicense?.Trim(), StringComparison.OrdinalIgnoreCase)
                || !advertisedCapabilities.SetEquals(InferCapabilities(file.RepoFilePath, null, file.RepoId, file.DeclaredTags)))
            {
                publisherPolicyConflict = true;
                return;
            }
            string? architecture = string.IsNullOrWhiteSpace(file.DeclaredArchitecture)
                ? null : file.DeclaredArchitecture.Trim().ToLowerInvariant();
            if (i == 0) selectedArchitecture = architecture;
            else if (!string.Equals(selectedArchitecture, architecture, StringComparison.Ordinal))
            {
                // All absent remains an unknown advisory hint. A partially
                // stated or contradictory split must not get a guessed runtime.
                publisherPolicyConflict = true;
                return;
            }
            if (file.LastSeenUtc < observedUtc) observedUtc = file.LastSeenUtc;
            parts.Add(new RecommendedModelPublisherFile { Path = path, SizeBytes = bytes, Sha256 = digest });
        }

        model.Architecture = selectedArchitecture;
        model.PublicUngatedVerified = true;
        model.ProviderObservedUtc = observedUtc;
        model.ProviderRevision = revision;
        model.ProviderFiles = parts;
    }

    private const long QuantReserveBytes = 1536L * 1024 * 1024;
    private const long OnDemandRamMarginBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// For a catalog model that lists its real quantisations, choose the one that suits the detected hardware with the same pure policy the
    /// Model Hub uses, and return a copy of the entry sized for that file. Nothing about any particular PC is stored in the entry. With no
    /// variants, or when nothing fits at the quality floor, the entry is judged exactly as before (smallest variant when nothing fits).
    /// </summary>
    internal static RecommendedModel ChooseQuantForThisPc(
        RecommendedModel model, long vram, long ram, bool sharedMemoryPrimary, long? usableSystemRamOverride) =>
        ChooseQuantForThisPc(model, vram, ram, sharedMemoryPrimary, usableSystemRamOverride, out _, out _);

    private static RecommendedModel ChooseQuantForThisPc(
        RecommendedModel model, long vram, long ram, bool sharedMemoryPrimary, long? usableSystemRamOverride, out bool floorAdmitted, out RecommendedModelQuantVariant? chosen)
    {
        floorAdmitted = false;
        chosen = null;
        if (model.QuantVariants is not { Count: > 0 } variants) return model;

        long usableRam = usableSystemRamOverride ?? RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(ram);
        var candidates = new List<QuantCandidate>(variants.Count);
        for (int i = 0; i < variants.Count; i++)
        {
            RecommendedModelQuantVariant v = variants[i];
            // The disk-backed discount needs RAM to cache the table's hot pages (same rule as ResidentBytes).
            long onDemand = v.OnDemandBytes > 0 && ram >= v.OnDemandBytes + OnDemandRamMarginBytes ? v.OnDemandBytes : 0;
            candidates.Add(new QuantCandidate(i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                v.Label, v.TotalBytes, true, v.SetName, onDemand));
        }
        var budget = new QuantBudget(sharedMemoryPrimary ? 0 : Math.Max(0, vram), usableRam, QuantReserveBytes, RamAlreadyUsableBudget: true);
        QuantDecision decision = QuantLadderPolicy.Decide(candidates, budget, QuantTask.General, null,
            model.MixtureOfExperts || MixtureOfExpertsNaming.LooksLike(model.HuggingFaceRepoId) ? QuantModelKind.MixtureOfExperts : QuantModelKind.Dense);

        int index = -1;
        floorAdmitted = decision.Selected is not null && int.TryParse(decision.Selected.Id, out index)
            && index >= 0 && index < variants.Count;
        chosen = floorAdmitted ? variants[index] : variants.OrderBy(v => v.TotalBytes).First();
        string basis = floorAdmitted
            ? "chosen for this PC from the repository's files"
            : "no file fits this PC at the quality floor; the smallest is shown";
        RecommendedModel sized = model.Clone();
        sized.QuantHint = chosen.SetName.Length > 0 ? chosen.SetName + " (" + basis + ")" : chosen.Label + " (" + basis + ")";
        sized.EstimatedSizeBytes = chosen.TotalBytes;
        sized.OnDemandBytes = chosen.OnDemandBytes;
        sized.ChosenQuant = chosen.Label;
        if (string.Equals(model.SourceKind, "discovered", StringComparison.Ordinal)) sized.Title = model.Title + " (" + chosen.Label + ")";
        return sized;
    }

    /// <summary>The on-demand table may be discounted only when RAM can cache its hot pages.</summary>
    private static long ResidentBytes(RecommendedModel model, long installedRamBytes) =>
        ResidentBytes(model.EstimatedSizeBytes, model.OnDemandBytes, installedRamBytes);

    private static long ResidentBytes(long modelBytes, long onDemandBytes, long installedRamBytes) =>
        onDemandBytes > 0 && onDemandBytes < modelBytes && installedRamBytes >= OnDemandRamMarginBytes
            && installedRamBytes - OnDemandRamMarginBytes >= onDemandBytes
            ? modelBytes - onDemandBytes : modelBytes;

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

        // A catalog count or inventory can be outside realistic hardware ranges.
        // Keep both overhead and the separate GPU+RAM capacity representable.
        decimal needed = RuntimeMemoryBytes(modelBytes, factor);
        long usableRam = usableSystemRamOverride.HasValue
            ? Math.Max(0, usableSystemRamOverride.Value)
            : RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(Math.Max(0, ramBytes));

        if (acceleratorMemoryBytes > 0 && needed <= acceleratorMemoryBytes) return ModelSuitability.FitsOnGpu;
        if (sharedMemoryPrimary)
        {
            if (acceleratorMemoryBytes > 0 && needed <= usableRam) return ModelSuitability.SplitWithRam;
            return ModelSuitability.TooLarge;
        }
        if (acceleratorMemoryBytes > 0 && needed <= (decimal)acceleratorMemoryBytes + usableRam)
            return ModelSuitability.SplitWithRam;
        if (needed <= usableRam) return ModelSuitability.CpuOnly;
        return ModelSuitability.TooLarge;
    }

    private static decimal RuntimeMemoryBytes(long modelBytes, double factor) =>
        decimal.Truncate(modelBytes * (decimal)factor);

    private static string Explain(
        ModelSuitability suitability, RecommendedModel model, long vram, long ram, string gpuName,
        double runtimeMemoryFactor, bool sharedMemoryPrimary, long usableSystemRamBytes, long? liveAvailableRamBytes,
        bool useDedicatedBudget = false)
    {
        long resident = ResidentBytes(model, ram);
        string size = resident < model.EstimatedSizeBytes
            ? Gb(resident) + " of weights held in memory (" + Gb(model.EstimatedSizeBytes - resident) + " more is a table read on demand from disk)"
            : Gb(model.EstimatedSizeBytes);
        string gpu = string.IsNullOrWhiteSpace(gpuName) ? "your GPU" : gpuName;
        string needed = Gb(RuntimeMemoryBytes(resident, runtimeMemoryFactor));
        string dedicated = useDedicatedBudget
            ? $"the {GbMeasured(vram)} observed dedicated-memory budget on {gpu}"
            : $"{gpu}'s {Gb(vram)} of video memory";

        return suitability switch
        {
            ModelSuitability.FitsOnGpu =>
                $"About {size} of weights, {needed} once the KV cache and compute buffers are counted, "
                + (sharedMemoryPrimary
                    ? $"which fits within {gpu}'s {Gb(vram)} shared system-memory limit for the accelerator. This is not dedicated VRAM, and real speed depends on memory bandwidth."
                    : useDedicatedBudget ? $"which is estimated to fit within {dedicated}."
                        : $"which fits entirely in {gpu}'s {Gb(vram)} of video memory."),
            ModelSuitability.SplitWithRam =>
                $"About {size} of weights, {needed} once the KV cache and compute buffers are counted, "
                + (sharedMemoryPrimary
                    ? $"more than {gpu}'s {Gb(vram)} shared-memory aperture but within conservative usable system RAM; that accelerator aperture is part of RAM and is not added twice. "
                    : useDedicatedBudget ? $"more than {dedicated}, so the estimate requires system RAM as well. "
                        : $"more than {gpu}'s {Gb(vram)} of video memory, so part of it runs in system RAM. ")
                + "Actual throughput depends on the runtime and offload ratio; PaRuX has no matching local benchmark unless shown separately.",
            ModelSuitability.CpuOnly =>
                $"About {size} of weights, {needed} with runtime overhead, which fits the conservative system RAM budget "
                + $"({Gb(usableSystemRamBytes)} usable of {Gb(ram)} total) and runs on the processor without GPU acceleration."
                + (liveAvailableRamBytes is > 0 ? $" Windows reported {Gb(liveAvailableRamBytes.Value)} available at the latest snapshot." : string.Empty),
            ModelSuitability.TooLarge when useDedicatedBudget =>
                $"About {size} of weights, {needed} with runtime overhead; this exceeds the estimated fit with {dedicated} and conservative system RAM.",
            ModelSuitability.TooLarge =>
                liveAvailableRamBytes is >= 0 && usableSystemRamBytes < RuntimeHardwareProfileResolver.ConservativeUsableSystemRamBytes(ram)
                    ? $"About {size} of weights, {needed} with runtime overhead, exceeding the current conservative RAM headroom ({GbMeasured(usableSystemRamBytes)} usable; {GbMeasured(liveAvailableRamBytes.Value)} reported available at the latest snapshot, {Gb(ram)} total). The snapshot can change before load."
                    : $"About {size} of weights, {needed} with runtime overhead - more than this machine can "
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
            if (sharedMemoryPrimary)
            {
                string adapter = string.IsNullOrWhiteSpace(gpuName) ? "The GPU" : gpuName;
                return $"{adapter} uses shared system memory. No usable shared capacity could be established for this snapshot.";
            }
            return ram > 0
                ? $"No dedicated GPU detected, {Gb(ram)} of system RAM. Models will run on the processor."
                : "PaRuX could not read this machine's memory, so these suggestions are generic.";
        }
        string gpu = string.IsNullOrWhiteSpace(gpuName) ? "GPU" : gpuName;
        if (sharedMemoryPrimary)
            return $"{gpu} with up to {Gb(vram)} of shared system memory for acceleration; {Gb(ram)} of RAM total (one shared pool, not extra VRAM).";
        return $"{gpu} with {Gb(vram)} of video memory, {Gb(ram)} of system RAM.";
    }

    private static string GbMeasured(long bytes) => bytes == 0 ? "0 GB" : Gb(bytes);

    private static string Gb(long bytes) =>
        bytes <= 0 ? "an unknown amount" : (bytes / (double)Gib).ToString("0.#", CultureInfo.InvariantCulture) + " GB";

    private static string Gb(decimal bytes) =>
        bytes <= 0 ? "an unknown amount" : (bytes / Gib).ToString("0.#", CultureInfo.InvariantCulture) + " GB";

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
