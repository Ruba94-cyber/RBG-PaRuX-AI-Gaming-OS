using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Maps the catalogue plus this PC's facts to the Model Hub view data. Pure given its inputs; the live wiring is below.</summary>
internal static class MediaCatalogueView
{
    internal static bool? BundledVideoGraphAcceptsStartImage(string capability, string? registryFamilyId, bool supported)
    {
        if (!supported || capability != "video.generate"
            || VideoFamilyContracts.ForFamilyId(registryFamilyId) is not { } contract
            || MediaCompanionRegistry.Shipped.FindFamily(contract.FamilyId) is not { IsSupported: true } registryFamily
            || !registryFamily.Pipelines.Contains("video", StringComparer.Ordinal))
            return null;

        return contract.StartImageMode switch
        {
            VideoStartImageMode.AttachToLatent or VideoStartImageMode.SeparateTemplate => true,
            VideoStartImageMode.None => false,
            _ => null
        };
    }

    internal static MediaCatalogueResponse Build(
        MediaCatalogue catalogue, MediaHardware hw, string hardwareSummary, string lane,
        ISet<string> installedFiles, Func<string, double?> lastJobSeconds, Func<string, bool>? eligible = null,
        bool discoveredUsable = true, DateTime? batchObservedUtc = null,
        Func<bool>? ggufLoaderVerified = null, MediaHardware? managedComfyCapacity = null)
    {
        var response = new MediaCatalogueResponse { CatalogueVersion = catalogue.Version, HardwareSummary = hardwareSummary };
        bool CurrentOffer(MediaCatalogueVariant variant) =>
            discoveredUsable && MediaDiscoveryCatalogue.IsCurrentOffer(variant, batchObservedUtc);
        // This is a review snapshot only. Live execution still checks its own current gate.
        var loader = new Lazy<bool>(ggufLoaderVerified ?? ComfyGgufNodeService.VerifiedForGates);
        foreach (MediaCatalogueCapability cap in catalogue.Capabilities)
        {
            MediaSelection sel = MediaSelectionEngine.Select(catalogue, cap.Id, lane, hw, installedFiles,
                lastJobSeconds, eligible, discoveredUsable, CurrentOffer, () => loader.Value);
            var dto = new MediaCatalogueCapabilityDto
            {
                CapabilityId = cap.Id, Label = cap.Label,
                AutomaticExplanation = sel.Explanation, AutomaticNote = sel.ExplanationNote, AutomaticFile = sel.Automatic?.Variant.FileName
            };
            bool UsesManagedOfferCapacity(MediaCatalogueVariant variant) =>
                managedComfyCapacity is not null && variant.IsDiscovered && variant.Lane == "standard"
                && (cap.Id is "image.generate" or "image.edit" or "video.generate" or "audio.music");
            var scopedOffers = new Dictionary<MediaCatalogueVariant, MediaFitResult>(ReferenceEqualityComparer.Instance);
            foreach (MediaEvaluatedVariant v in sel.Ranked)
                if (UsesManagedOfferCapacity(v.Variant))
                {
                    bool exactOffer = v.Variant is { ListingVerified: true, SizeBasis: "exact_listing", SizeBytes: > 0 }
                        && v.Variant.DownloadUrl is not null && VerifiedDownload.IsValidSha256(v.Variant.Sha256);
                    scopedOffers[v.Variant] = exactOffer && managedComfyCapacity!.VramBytes is > 0
                        ? MediaSelectionEngine.EstimateFit(catalogue, v.Family, v.Variant, managedComfyCapacity)
                        : new MediaFitResult(MediaFitClass.Unknown, 0, v.Fit.WeightBytes,
                            "A managed ComfyUI package capacity estimate is unavailable for this listing.");
                }
            var eligibleOffers = sel.Ranked.Where(v => CurrentOffer(v.Variant)).Select(v =>
                scopedOffers.TryGetValue(v.Variant, out var fit) ? v with { Fit = fit } : v).ToArray();
            var bestProposed = new Dictionary<string, MediaEvaluatedVariant?>
            {
                ["standard"] = MediaDiscoveryRanking.BestProposed(eligibleOffers, "standard"),
                ["uncensored"] = MediaDiscoveryRanking.BestProposed(eligibleOffers, "uncensored")
            };
            foreach (MediaEvaluatedVariant v in sel.Ranked)
            {
                bool managedEstimate = scopedOffers.TryGetValue(v.Variant, out var managedFit);
                MediaFitResult shownFit = managedFit ?? v.Fit;
                bool unsupportedGguf = v.GgufLoaderUnavailable;
                bool offerCurrent = CurrentOffer(v.Variant);
                string? downloadUrl = v.Family.IsSupported && !unsupportedGguf && v.Variant.ListingVerified && !v.Variant.Bundled
                    && (!v.Variant.IsDiscovered || offerCurrent) ? v.Variant.DownloadUrl : null;
                bool downloadable = downloadUrl is not null;
                bool isBestProposed = offerCurrent && ReferenceEquals(v.Variant, bestProposed.GetValueOrDefault(v.Variant.Lane)?.Variant);
                bool recommended = managedEstimate ? isBestProposed : ReferenceEquals(v, sel.Recommended);
                // Renderer/driver compatibility and free memory have not been observed. Never reuse
                // the legacy app-wide fit wording for this package-bound estimate.
                string fitReason = managedEstimate ? ManagedComfyFitReason(shownFit.Class) : shownFit.Reason;
                var evidence = new List<string>
                {
                    $"fit: {fitReason}",
                    $"size basis: {v.Variant.SizeBasis}",
                    "tier: declared by the catalogue, not measured",
                    $"listing verified: {(v.Variant.ListingVerified ? "yes" : "no")}",
                    $"lane: {v.Variant.Lane}" + (v.Variant.LaneEvidence is { } le ? $" ({le})" : string.Empty)
                };
                if (MediaDiscoveryPolicy.RequiresStandardSuggestionReview(v.Variant))
                    evidence.Add("publisher licence needs separate review and is not eligible for a default suggestion");
                if (v.LastJobSeconds is { } s) evidence.Add($"last measured job on this PC: {s:0.#} s");
                MediaDiscoveryMeta? disc = v.Variant.Discovery;
                if (disc is not null)
                {
                    evidence[1] = "size basis: exact_listing (Hugging Face file listing)";
                    evidence[2] = "tier: none claimed (" + MediaDiscoveryCatalogue.SourceLabel + ")";
                    evidence.Add($"popularity as published: {MediaDiscoveryCatalogue.N(disc.Downloads)} downloads, {MediaDiscoveryCatalogue.N(disc.Likes)} likes"
                        + (disc.LastModifiedUtc is { } lm ? $", updated {lm.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}" : string.Empty));
                    evidence.Add("revision pinned: " + (v.Variant.Revision ?? "none") + "; sha256: " + (v.Variant.Sha256 ?? "not listed"));
                }
                dto.Entries.Add(new MediaCatalogueEntryDto
                {
                    VariantId = v.Variant.Id, FamilyId = v.Family.Id, Title = v.Variant.Title, CapabilityId = cap.Id,
                    Lane = v.Variant.Lane, Precision = v.Variant.Precision, Repository = v.Variant.Repository ?? string.Empty,
                    FileName = v.Variant.FileName, DownloadUrl = downloadUrl ?? string.Empty,
                    SizeBytes = v.Variant.SizeBytes ?? v.Fit.WeightBytes, SizeBasis = v.Variant.SizeBasis, License = v.Variant.License,
                    DeclaredTier = disc is null ? v.Variant.Tier : 0, FitClass = shownFit.Code, FitReason = fitReason,
                    EstimatedVramBytes = shownFit.RequiredVramBytes, ManagedComfyCapacityFit = managedEstimate ? shownFit.Code : null,
                    Support = unsupportedGguf ? "unsupported" : v.Family.Support,
                    SupportReason = unsupportedGguf ? MediaCheckpointResolution.GgufUnavailableMessage : v.Family.Reason ?? string.Empty,
                    SupportNote = unsupportedGguf ? UiNote.Of("gguf_unsupported")
                        : v.Family.Reason is { } familyReason ? UiNote.Of("family_unsupported", v.Family.Id, familyReason) : null,
                    BundledVideoGraphAcceptsStartImage = BundledVideoGraphAcceptsStartImage(cap.Id, v.Family.RegistryFamily,
                        cap.Id == "video.generate" && v.Family.IsSupported && !unsupportedGguf && (disc is null
                            || MediaDiscoveryPolicy.LiveExecutionBlock(v.Variant.Path ?? v.Variant.FileName, v.Variant.Precision) is null)),
                    WorkflowRequirements = MediaBundledWorkflowRequirements.Capture(v.Family, v.Variant, offerCurrent, downloadUrl),
                    Installed = v.Installed, Downloadable = downloadable,
                    IsRecommended = recommended && (!v.Variant.IsDiscovered || offerCurrent || v.Installed),
                    UsedAutomatically = ReferenceEquals(v, sel.Automatic),
                    Reason = managedEstimate ? fitReason : MediaSelectionEngine.ReasonFor(v, recommended, unsupportedGguf),
                    ReasonNote = managedEstimate ? UiNote.Of("managed_" + shownFit.Code)
                        : MediaSelectionEngine.ReasonNoteFor(v, recommended, unsupportedGguf),
                    Evidence = evidence,
                    Discovered = disc is not null, IsBestProposed = isBestProposed,
                    Downloads = disc?.Downloads ?? 0, Likes = disc?.Likes ?? 0, LastModifiedUtc = disc?.LastModifiedUtc,
                    Revision = v.Variant.Revision ?? string.Empty, Sha256 = v.Variant.Sha256 ?? string.Empty,
                    SourceLabel = disc?.SourceLabel ?? string.Empty, LaneEvidence = v.Variant.LaneEvidence ?? string.Empty
                });
            }
            response.Capabilities.Add(dto);
        }
        return response;
    }
    private static string ManagedComfyFitReason(MediaFitClass fit) => (fit switch
    {
        MediaFitClass.Fits => "Estimated to fit the dedicated adapter capacity associated with the observed managed ComfyUI package.",
        MediaFitClass.Offload => "Estimated to require offloading with the dedicated adapter capacity associated with the observed managed ComfyUI package.",
        MediaFitClass.TooLarge => "The estimate exceeds the capacity budget associated with the observed managed ComfyUI package.",
        _ => "No managed ComfyUI capacity estimate: the package, its single dedicated adapter, or the exact listing could not be confirmed."
    }) + " This does not verify free memory, runtime compatibility, rendering speed, or quality.";

}

/// <summary>Live inputs for the catalogue view, the Automatic media pick and the maintenance proposals.</summary>
internal static class MediaCatalogueLive
{
    /// <summary>Test seam: replaces hardware detection.</summary>
    [ThreadStatic] private static MediaHardware? _hardware;
    internal static MediaHardware? HardwareOverride { get => _hardware; set => _hardware = value; }
    internal static (MediaHardware Hardware, string Summary, string Digest) DetectHardware()
    {
        GpuInventoryStatus? gpu = null;
        try { gpu = new GpuInventoryService().GetStatus(); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        long ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        MediaHardware hw = HardwareOverride ?? MediaHardware.From(gpu, ram);
        string summary = hw.VramBytes is { } v
            ? $"GPU memory {v / (1024.0 * 1024 * 1024):0.#} GB, system RAM {(hw.RamBytes ?? 0) / (1024.0 * 1024 * 1024):0.#} GB"
            : "GPU memory not detected";
        string digest = string.Empty;
        try { digest = LocalBenchmarkIdentity.HardwareDigest(gpu, ram, LocalBenchmarkIdentity.CpuLabel()); } catch (Exception) { }
        return (hw, summary, digest);
    }

    internal static (MediaHardware Hardware, string Summary, MediaHardware? ManagedComfyCapacity) DetectCatalogueHardware(
        Func<ComfyRuntimeStore.ActiveMediaOfferPackage>? observePackage = null,
        Func<(MediaHardware Hardware, string Summary, string Digest)>? detectHardware = null)
    {
        static ComfyRuntimeStore.ActiveMediaOfferPackage Observe()
        {
            if (!OperatingSystem.IsWindows()) return new(string.Empty, false, null);
            try { return new ComfyRuntimeStore().ObserveActiveMediaOfferPackage(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { return new(string.Empty, true, null); }
        }
        observePackage ??= Observe;
        var before = observePackage();
        var (hardware, summary, _) = (detectHardware ?? DetectHardware)();
        var after = observePackage();
        if (!before.HasManagedMarker && !after.HasManagedMarker) return (hardware, summary, null);
        return (hardware, summary,
            hardware.ForInstalledComfyPortable(before == after ? before.Identity : null));
    }

    // A filename is not a model identity. Runtime calibration history measures a particular launch
    // and is not a cross-model receipt. Live selection must not accept either as comparable timing.
    internal static double? NoVerifiedJobTiming(string _) => null;

    internal static HashSet<string> InstalledFiles()
    {
        try { return new HashSet<string>(LocalAiPaths.ListDiffusionModelCheckpoints(), StringComparer.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
    }

    private static Func<string, bool>? EligibilityFor(string capability)
    {
        if (!MediaCapabilityRouting.IsMedia(capability)) return null;
        try
        {
            MediaRoutingFacts facts = (MediaCapabilityRouting.FactsOverride ?? MediaCapabilityRouting.LiveFacts)(MediaCapabilityRouting.TypeFor(capability));
            return file => MediaCapabilityRouting.IsEligible(file, facts);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return _ => false; }
    }

    internal static MediaCatalogueResponse BuildResponse(string lane, Func<bool>? internetEnabled = null)
    {
        var (hw, summary, managedCapacity) = DetectCatalogueHardware();
        HashSet<string> installed = InstalledFiles();
        var snapshot = MediaDiscoveryLive.ReadEffectiveSnapshot();
        MediaCatalogue catalogue = snapshot.Catalogue;
        var disc = snapshot.Status;
        DateTime now = DateTime.UtcNow;
        bool networkAllowed = MediaDiscoveryLive.NetworkAllowsDiscovery(internetEnabled);
        bool discoveredUsable = networkAllowed && MediaDiscoveryLive.IsCurrentDiscovery(disc, now);
        var shown = MediaDiscoveryLive.DescribeSnapshot(disc, now, networkAllowed);
        MediaCatalogueResponse response = MediaCatalogueView.Build(
            catalogue, hw, summary, lane, installed, _ => null, null, discoveredUsable, disc.LastSuccess, managedComfyCapacity: managedCapacity);
        response.DiscoveryLastSuccessUtc = shown.LastSuccess;
        response.DiscoveryStatus = shown.Status;
        // Overlay eligibility for each capability locally.
        foreach (MediaCatalogueCapabilityDto capDto in response.Capabilities)
        {
            MediaCatalogueCapability? capModel = catalogue.Capabilities.FirstOrDefault(c => c.Id == capDto.CapabilityId);
            if (capModel is null) continue;
            var eligLookup = EligibilityFor(capModel.Id);
            MediaCatalogue single = new(catalogue.Version, new[] { capModel }, catalogue.Families.Where(f => f.Capability == capModel.Id).ToList());
            MediaCatalogueResponse built = MediaCatalogueView.Build(single, hw, summary, lane, installed,
                NoVerifiedJobTiming, eligLookup, discoveredUsable, disc.LastSuccess, managedComfyCapacity: managedCapacity);
            MediaCatalogueCapabilityDto? updatedCap = built.Capabilities.FirstOrDefault();
            if (updatedCap is not null)
            {
                capDto.Entries.Clear();
                capDto.Entries.AddRange(updatedCap.Entries);
                capDto.AutomaticFile = updatedCap.AutomaticFile;
                capDto.AutomaticExplanation = updatedCap.AutomaticExplanation;
                capDto.AutomaticNote = updatedCap.AutomaticNote;
            }
        }
        return response;
    }

}

/// <summary>Automatic capability mode for media: picks the best installed, runnable, fitting catalogue model.</summary>
internal static class MediaAutomaticPicker
{
    /// <summary>Per-request routing: the prompt and the content lane steer the choice among installed, runnable, fitting models. Never throws.</summary>
    internal static MediaRouteResult? Route(string capability, MediaRoutingFacts facts, string? prompt, string lane)
    {
        try
        {
            var (hw, _, _) = MediaCatalogueLive.DetectHardware();
            var installed = new HashSet<string>(facts.InstalledFiles, StringComparer.OrdinalIgnoreCase);
            return MediaModelRouter.Route(MediaDiscoveryLive.Effective(), capability, prompt, lane, hw, installed,
                MediaCatalogueLive.NoVerifiedJobTiming,
                file => MediaCapabilityRouting.IsEligible(file, facts));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>Returns the checkpoint file Automatic would use, or null to keep the workflow default. Never throws.</summary>
    internal static MediaSelection? Pick(string capability, MediaRoutingFacts facts, string lane = "standard")
    {
        try
        {
            var (hw, _, _) = MediaCatalogueLive.DetectHardware();
            var installed = new HashSet<string>(facts.InstalledFiles, StringComparer.OrdinalIgnoreCase);
            return MediaSelectionEngine.Select(MediaDiscoveryLive.Effective(), capability, lane, hw, installed,
                MediaCatalogueLive.NoVerifiedJobTiming,
                file => MediaCapabilityRouting.IsEligible(file, facts));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }
}

internal static class MediaCatalogueEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/media/catalogue", (string? lane, InternetSettingsService internet) =>
        {
            string l = string.Equals(lane, "uncensored", StringComparison.OrdinalIgnoreCase) ? "uncensored" : "standard";
            try { return Results.Ok(MediaCatalogueLive.BuildResponse(l, internet.GetEnabled)); }
            catch (InvalidDataException) { return Results.Problem(detail: "The media catalogue could not be loaded.", statusCode: 500); }
        });
    }
}
