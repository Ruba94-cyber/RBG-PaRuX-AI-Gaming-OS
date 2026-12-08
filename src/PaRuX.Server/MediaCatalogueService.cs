using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Maps the catalogue plus this PC's facts to the Model Hub view data. Pure given its inputs; the live wiring is below.</summary>
internal static class MediaCatalogueView
{
    internal static MediaCatalogueResponse Build(
        MediaCatalogue catalogue, MediaHardware hw, string hardwareSummary, string lane,
        ISet<string> installedFiles, Func<string, double?> lastJobSeconds, Func<string, bool>? eligible = null,
        bool discoveredUsable = true, DateTime? batchObservedUtc = null)
    {
        var response = new MediaCatalogueResponse { CatalogueVersion = catalogue.Version, HardwareSummary = hardwareSummary };
        bool CurrentOffer(MediaCatalogueVariant variant) =>
            discoveredUsable && MediaDiscoveryCatalogue.IsCurrentOffer(variant, batchObservedUtc);
        foreach (MediaCatalogueCapability cap in catalogue.Capabilities)
        {
            MediaSelection sel = MediaSelectionEngine.Select(catalogue, cap.Id, lane, hw, installedFiles,
                lastJobSeconds, eligible, discoveredUsable, CurrentOffer);
            var dto = new MediaCatalogueCapabilityDto
            {
                CapabilityId = cap.Id, Label = cap.Label,
                AutomaticExplanation = sel.Explanation, AutomaticFile = sel.Automatic?.Variant.FileName
            };
            var eligibleOffers = sel.Ranked.Where(v => CurrentOffer(v.Variant)).ToArray();
            var bestProposed = new Dictionary<string, MediaEvaluatedVariant?>
            {
                ["standard"] = MediaDiscoveryRanking.BestProposed(eligibleOffers, "standard"),
                ["uncensored"] = MediaDiscoveryRanking.BestProposed(eligibleOffers, "uncensored")
            };
            foreach (MediaEvaluatedVariant v in sel.Ranked)
            {
                bool recommended = ReferenceEquals(v, sel.Recommended);
                bool unsupportedGguf = MediaCheckpointResolution.IsGguf(v.Variant.FileName) && !ComfyGgufNodeService.VerifiedForGates();
                bool offerCurrent = CurrentOffer(v.Variant);
                bool downloadable = v.Family.IsSupported && !unsupportedGguf && v.Variant.ListingVerified && !v.Variant.Bundled
                    && v.Variant.DownloadUrl is not null && (!v.Variant.IsDiscovered || offerCurrent);
                var evidence = new List<string>
                {
                    $"fit: {v.Fit.Reason}",
                    $"size basis: {v.Variant.SizeBasis}",
                    "tier: declared by the catalogue, not measured",
                    $"listing verified: {(v.Variant.ListingVerified ? "yes" : "no")}",
                    $"lane: {v.Variant.Lane}" + (v.Variant.LaneEvidence is { } le ? $" ({le})" : string.Empty)
                };
                if (v.LastJobSeconds is { } s) evidence.Add($"last measured job on this PC: {s:0.#} s");
                MediaDiscoveryMeta? disc = v.Variant.Discovery;
                bool isBestProposed = offerCurrent && ReferenceEquals(v, bestProposed.GetValueOrDefault(v.Variant.Lane));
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
                    FileName = v.Variant.FileName, DownloadUrl = downloadable ? v.Variant.DownloadUrl! : string.Empty,
                    SizeBytes = v.Variant.SizeBytes ?? v.Fit.WeightBytes, SizeBasis = v.Variant.SizeBasis, License = v.Variant.License,
                    DeclaredTier = disc is null ? v.Variant.Tier : 0, FitClass = v.Fit.Code, FitReason = v.Fit.Reason, EstimatedVramBytes = v.Fit.RequiredVramBytes,
                    Support = unsupportedGguf ? "unsupported" : v.Family.Support,
                    SupportReason = unsupportedGguf ? MediaCheckpointResolution.GgufUnavailableMessage : v.Family.Reason ?? string.Empty,
                    Installed = v.Installed, Downloadable = downloadable,
                    IsRecommended = recommended && (!v.Variant.IsDiscovered || offerCurrent || v.Installed),
                    UsedAutomatically = ReferenceEquals(v, sel.Automatic),
                    Reason = MediaSelectionEngine.ReasonFor(v, recommended), Evidence = evidence,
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
}

/// <summary>Live inputs for the catalogue view, the Automatic media pick and the maintenance proposals.</summary>
internal static class MediaCatalogueLive
{
    /// <summary>Test seam: replaces hardware detection.</summary>
    [ThreadStatic] private static MediaHardware? _hardware;
    internal static MediaHardware? HardwareOverride { get => _hardware; set => _hardware = value; }
    /// <summary>Test seam: replaces the benchmark store directory.</summary>
    [ThreadStatic] private static string? _benchDir;
    internal static string? BenchmarkDirectoryOverride { get => _benchDir; set => _benchDir = value; }

    internal const string MediaWorkloadPrefix = "media.";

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

    /// <summary>Last measured end-to-end job time per checkpoint file for a capability on THIS hardware, from the local
    /// benchmark history (workload "media.&lt;capability&gt;", LoadMs holds the job wall time). Absent when never measured.</summary>
    internal static Func<string, double?> SpeedLookup(string capability, string hardwareDigest)
    {
        Dictionary<string, double> latest = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var store = BenchmarkDirectoryOverride is { } d ? new LocalBenchmarkHistoryStore(d) : new LocalBenchmarkHistoryStore();
            foreach (LocalBenchmarkEntry e in store.List()
                .Where(e => e.Workload == MediaWorkloadPrefix + capability && e.HardwareDigest == hardwareDigest && e.LoadMs is > 0)
                .OrderBy(e => e.TimestampUtc))
                latest[e.ModelId] = e.LoadMs!.Value / 1000.0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return file => latest.TryGetValue(file, out double s) ? s : null;
    }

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
        var (hw, summary, digest) = DetectHardware();
        HashSet<string> installed = InstalledFiles();
        var speeds = new Dictionary<string, Func<string, double?>>();
        Func<string, double?> Speed(string cap) => speeds.TryGetValue(cap, out var f) ? f : speeds[cap] = SpeedLookup(cap, digest);
        // Build per capability so each uses its own speed table.
        var snapshot = MediaDiscoveryLive.ReadEffectiveSnapshot();
        MediaCatalogue catalogue = snapshot.Catalogue;
        var disc = snapshot.Status;
        bool discoveredUsable = MediaDiscoveryLive.IsDiscoveryUsable(disc, internetEnabled: internetEnabled);
        MediaCatalogueResponse response = MediaCatalogueView.Build(
            catalogue, hw, summary, lane, installed, _ => null, null, discoveredUsable, disc.LastSuccess);
        response.DiscoveryLastSuccessUtc = disc.LastSuccess;
        response.DiscoveryStatus = disc.Status;
        // Overlay per-capability speed & eligibility without re-evaluating every capability N^2 times.
        foreach (MediaCatalogueCapabilityDto capDto in response.Capabilities)
        {
            MediaCatalogueCapability? capModel = catalogue.Capabilities.FirstOrDefault(c => c.Id == capDto.CapabilityId);
            if (capModel is null) continue;
            var speedLookup = Speed(capModel.Id);
            var eligLookup = EligibilityFor(capModel.Id);
            MediaCatalogue single = new(catalogue.Version, new[] { capModel }, catalogue.Families.Where(f => f.Capability == capModel.Id).ToList());
            MediaCatalogueResponse built = MediaCatalogueView.Build(single, hw, summary, lane, installed,
                speedLookup, eligLookup, discoveredUsable, disc.LastSuccess);
            MediaCatalogueCapabilityDto? updatedCap = built.Capabilities.FirstOrDefault();
            if (updatedCap is not null)
            {
                capDto.Entries.Clear();
                capDto.Entries.AddRange(updatedCap.Entries);
                capDto.AutomaticFile = updatedCap.AutomaticFile;
                capDto.AutomaticExplanation = updatedCap.AutomaticExplanation;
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
            var (hw, _, digest) = MediaCatalogueLive.DetectHardware();
            var installed = new HashSet<string>(facts.InstalledFiles, StringComparer.OrdinalIgnoreCase);
            return MediaModelRouter.Route(MediaDiscoveryLive.Effective(), capability, prompt, lane, hw, installed,
                MediaCatalogueLive.SpeedLookup(capability, digest),
                file => MediaCapabilityRouting.IsEligible(file, facts));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>Returns the checkpoint file Automatic would use, or null to keep the workflow default. Never throws.</summary>
    internal static MediaSelection? Pick(string capability, MediaRoutingFacts facts, string lane = "standard")
    {
        try
        {
            var (hw, _, digest) = MediaCatalogueLive.DetectHardware();
            var installed = new HashSet<string>(facts.InstalledFiles, StringComparer.OrdinalIgnoreCase);
            return MediaSelectionEngine.Select(MediaDiscoveryLive.Effective(), capability, lane, hw, installed,
                MediaCatalogueLive.SpeedLookup(capability, digest),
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
