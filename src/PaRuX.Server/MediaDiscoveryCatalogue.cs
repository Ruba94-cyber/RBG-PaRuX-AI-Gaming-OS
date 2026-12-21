using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Turns stored discovery candidates into catalogue families so the selection engine, the router and the Hub treat them
/// like curated variants. Discovered variants always carry tier 1, which is a sort floor and not a quality claim: the DTO reports
/// no tier for them and labels them "discovered, not curated".</summary>
internal static class MediaDiscoveryCatalogue
{
    internal const string SourceLabel = "discovered, not curated";
    internal static string N(long n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    internal static bool IsCurrentOffer(MediaCatalogueVariant variant, DateTime? batchObservedUtc)
    {
        if (variant.Discovery is not { LastObservedUtc: { Kind: DateTimeKind.Utc } seen } || seen == default)
            return false;
        return batchObservedUtc is { Kind: DateTimeKind.Utc } batch && seen == batch
            && variant.SizeBytes is > 0
            && ModelDiscoveryIdentity.IsSafeRepoId(variant.Repository)
            && ModelDiscoveryIdentity.IsSafeRepoFilePath(variant.Path)
            && ModelRevisionIdentity.IsValid(variant.Revision)
            && ModelDiscoveryIdentity.NormalizeSha256(variant.Sha256) is not null;
    }

    internal static MediaCatalogue Merge(MediaCatalogue shipped, MediaDiscoveryCatalog discovered, MediaCompanionRegistry registry)
    {
        var families = new List<MediaCatalogueFamily>();
        foreach (var group in discovered.Candidates
                     .OrderByDescending(c => c.Downloads).ThenBy(c => c.Key, StringComparer.Ordinal)
                     .GroupBy(c => (c.RepoId, c.RegistryFamilyId, c.Capability)))
        {
            RegistryFamily? reg = registry.Families.FirstOrDefault(f => f.Id == group.Key.RegistryFamilyId);
            if (reg is null || !reg.IsSupported || !MediaDiscoveryPolicy.IsSingleFileDiscoverable(reg.Id)
                || shipped.CapabilityOf(group.Key.Capability) is null) continue;
            var variants = group.Select(c => ToVariant(c, reg)).ToList();
            string id = "hf-" + Hash(group.Key.RepoId + "|" + group.Key.RegistryFamilyId + "|" + group.Key.Capability);
            families.Add(new MediaCatalogueFamily(
                id, group.Key.RepoId + " (" + reg.DisplayName + ", discovered)", group.Key.Capability, "supported", null, reg.Id,
                Math.Max(0.001, group.Max(c => c.ParametersBillion)), CompanionGb(reg, "text_encoder"), CompanionGb(reg, "vae"),
                variants, group.SelectMany(c => c.Strengths).Distinct().ToList()));
        }
        return families.Count == 0 ? shipped : shipped.WithDiscovered(families);
    }

    /// <summary>A guided review may use an independent current listing of the
    /// very same curated pin. This does not modify the ordinary merged catalogue.</summary>
    internal static MediaCatalogue WithExactCuratedSetupOffers(MediaCatalogue catalogue, MediaDiscoveryCatalog published,
        MediaCompanionRegistry registry)
    {
        if (!published.HasCurrentAccessProof || published.LastErrorCode is not null
            || published.LastSuccessUtc is not { Kind: DateTimeKind.Utc } batch || batch <= DateTime.UnixEpoch)
            return catalogue;
        MediaDiscoveredCandidate[] current = published.Candidates.Where(candidate =>
            candidate.LastSeenUtc.Kind == DateTimeKind.Utc && candidate.LastSeenUtc == batch).ToArray();
        if (current.Length == 0) return catalogue;
        var curated = catalogue.Families.SelectMany(family => family.Variants)
            .Where(variant => !variant.IsDiscovered).ToArray();
        bool changed = false;
        var families = new List<MediaCatalogueFamily>(catalogue.Families.Count);
        foreach (MediaCatalogueFamily family in catalogue.Families)
        {
            if (!family.IsSupported || !family.AutoSelect || family.RegistryFamily is not { } registryId
                || !MediaDiscoveryPolicy.IsSingleFileDiscoverable(registryId)
                || MediaCatalogue.PipelineOf(family.Capability) is not { } pipeline
                || registry.FindFamily(registryId) is not { IsSupported: true } workflow
                || !workflow.Pipelines.Contains(pipeline, StringComparer.Ordinal))
            {
                families.Add(family);
                continue;
            }
            var variants = family.Variants.Select(AttachExactObservation).ToArray();
            families.Add(family with { Variants = variants });

            MediaCatalogueVariant AttachExactObservation(MediaCatalogueVariant variant)
            {
                if (variant.IsDiscovered || variant.Lane != "standard" || !variant.ListingVerified || variant.Bundled
                    || variant.SizeBasis != "exact_listing" || variant.AdditionalFiles.Count != 0
                    || variant.SizeBytes is not (>= MediaDiscoveryPolicy.MinFileBytes and <= MediaDiscoveryPolicy.MaxFileBytes)
                    || !ModelLicenseReviewRules.IsConservativePermissiveSpdx(variant.License)
                    || !ModelDiscoveryIdentity.IsSafeRepoId(variant.Repository)
                    || !ModelRevisionIdentity.IsValid(variant.Revision)
                    || variant.Path is not { } path || !ModelDiscoveryIdentity.IsSafeRepoFilePath(path)
                    || !path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
                    || variant.FileName != path[(path.LastIndexOf('/') + 1)..]
                    || !ModelDownloadProvenanceManifestStore.IsSafeFileName(variant.FileName)
                    || ModelDiscoveryIdentity.NormalizeSha256(variant.Sha256) is not { } digest || digest != variant.Sha256
                    || MediaDiscoveryPolicy.LiveExecutionBlock(path, variant.Precision) is not null)
                    return variant;

                bool Conflicts(string file, string? repo, string? sourcePath) =>
                    string.Equals(file, variant.FileName, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(repo, variant.Repository, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(sourcePath, path, StringComparison.OrdinalIgnoreCase));

                if (curated.Count(other => Conflicts(other.FileName, other.Repository, other.Path)) != 1
                    || current.Where(row => Conflicts(row.FileName, row.RepoId, row.Path)).Take(2).ToArray()
                        is not [var observed]
                    || observed.Lane != "standard" || observed.LaneEvidence is not null
                    || observed.RegistryFamilyId != workflow.Id || observed.Capability != family.Capability
                    || observed.FileName != variant.FileName || observed.RepoId != variant.Repository
                    || observed.Path != path || observed.Revision != variant.Revision
                    || observed.SizeBytes != variant.SizeBytes || observed.Sha256 != digest
                    || !string.Equals(observed.License, variant.License, StringComparison.OrdinalIgnoreCase)
                    || observed.Precision != variant.Precision
                    || observed.Key != MediaDiscoveredCandidate.MakeKey(observed.RepoId, observed.Revision, observed.Path))
                    return variant;

                changed = true;
                return variant with { License = observed.License,
                    Discovery = new(observed.Downloads, observed.Likes, observed.LastModifiedUtc, SourceLabel, observed.LastSeenUtc) };
            }
        }
        return changed ? new MediaCatalogue(catalogue.Version, catalogue.Capabilities, families) : catalogue;
    }

    private static MediaCatalogueVariant ToVariant(MediaDiscoveredCandidate c, RegistryFamily reg)
    {
        string stem = Path.GetFileNameWithoutExtension(c.FileName);
        string slug = Regex.Replace(stem.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        return new MediaCatalogueVariant(
            "hf-" + Hash(c.Key) + (slug.Length > 0 ? "-" + slug : string.Empty),
            c.RepoId[(c.RepoId.IndexOf('/') + 1)..] + ": " + stem + " (" + c.Precision + ", discovered)",
            c.Lane, c.LaneEvidence, c.Precision, c.RepoId, c.Path, c.FileName, c.SizeBytes, "exact_listing", c.License, 1,
            ListingVerified: true, Bundled: false, BaseCompat: reg.Id, AdditionalFiles: Array.Empty<string>(),
            Revision: c.Revision, Sha256: c.Sha256, Discovery: new MediaDiscoveryMeta(c.Downloads, c.Likes, c.LastModifiedUtc, SourceLabel, c.LastSeenUtc));
    }

    /// <summary>Companion sizes only count when the registry pins them; a checkpoint that embeds its own encoder is fine either way.</summary>
    private static double CompanionGb(RegistryFamily reg, string role) =>
        reg.Companions.Where(c => c.Role == role && c.Source.SizeBytes is > 0).Select(c => c.Source.SizeBytes!.Value / (1024.0 * 1024 * 1024)).FirstOrDefault();

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..10].ToLowerInvariant();
}

/// <summary>Best-proposed ordering among discovered, runnable, not-installed variants: fit first, then popularity (downloads, likes),
/// then recency. It is an ordering of publisher-declared numbers, not a measurement of quality.</summary>
internal static class MediaDiscoveryRanking
{
    internal static int Compare(MediaEvaluatedVariant a, MediaEvaluatedVariant b)
    {
        int c = a.Fit.Rank.CompareTo(b.Fit.Rank);
        if (c != 0) return c;
        long da = a.Variant.Discovery?.Downloads ?? 0, db = b.Variant.Discovery?.Downloads ?? 0;
        c = db.CompareTo(da);
        if (c != 0) return c;
        long la = a.Variant.Discovery?.Likes ?? 0, lb = b.Variant.Discovery?.Likes ?? 0;
        c = lb.CompareTo(la);
        if (c != 0) return c;
        c = (b.Variant.Discovery?.LastModifiedUtc ?? DateTime.MinValue).CompareTo(a.Variant.Discovery?.LastModifiedUtc ?? DateTime.MinValue);
        if (c != 0) return c;
        c = a.Fit.WeightBytes.CompareTo(b.Fit.WeightBytes);
        return c != 0 ? c : string.CompareOrdinal(a.Variant.Id, b.Variant.Id);
    }

    /// <summary>The best proposal for one capability and lane: discovered, runnable and fitting.
    /// Guided setup may explicitly review a current installed-but-inactive file; other callers
    /// continue to recommend only files not already installed.</summary>
    internal static MediaEvaluatedVariant? BestProposed(IEnumerable<MediaEvaluatedVariant> evaluated, string lane,
        bool allowInstalledForReview = false) =>
        evaluated.Where(v => v.Variant.IsDiscovered && v.Variant.Lane == lane && v.AutomaticCandidate
                && (allowInstalledForReview || !v.Installed)
                && !MediaDiscoveryPolicy.RequiresStandardSuggestionReview(v.Variant)
                && v.Fit.Class is MediaFitClass.Fits or MediaFitClass.Offload)
            .OrderBy(v => v, Comparer<MediaEvaluatedVariant>.Create(Compare)).FirstOrDefault();
}

/// <summary>"Better image model available for this PC" proposals from discovered models. Proposals only: nothing is downloaded.</summary>
internal static class MediaDiscoveryProposals
{
    internal static List<MaintenanceProposal> Propose(
        MediaCatalogue catalogue, MediaHardware hw, ISet<string> installedFiles, Func<string, Func<string, double?>> speedFor,
        string lane, ISet<string> skipCapabilities, ISet<string> alreadyProposed, DateTime? batchObservedUtc = null)
    {
        var result = new List<MaintenanceProposal>();
        foreach (MediaCatalogueCapability cap in catalogue.Capabilities)
        {
            if (skipCapabilities.Contains(cap.Id)) continue;
            MediaSelection sel = MediaSelectionEngine.Select(catalogue, cap.Id, lane, hw, installedFiles, speedFor(cap.Id));
            MediaEvaluatedVariant? best = MediaDiscoveryRanking.BestProposed(sel.Ranked.Where(v =>
                MediaDiscoveryCatalogue.IsCurrentOffer(v.Variant, batchObservedUtc)
                && v.Variant.ListingVerified && !v.Variant.Bundled && v.Variant.SizeBasis == "exact_listing"
                && ModelDownloadProvenanceManifestStore.IsSafeFileName(v.Variant.FileName)
                && MediaDiscoveryPolicy.LiveExecutionBlock(v.Variant.Path!, v.Variant.Precision) is null), lane);
            if (best is null || alreadyProposed.Contains(best.Variant.Id) || best.Variant.DownloadUrl is null) continue;

            MediaEvaluatedVariant? current = sel.Ranked.Where(v =>
                    v.Installed && v.Eligible && v.AutomaticCandidate && v.Variant.Lane == lane
                    && v.Fit.Class is MediaFitClass.Fits or MediaFitClass.Offload
                    && (!v.Variant.IsDiscovered || MediaDiscoveryCatalogue.IsCurrentOffer(v.Variant, batchObservedUtc)))
                .OrderBy(v => v, Comparer<MediaEvaluatedVariant>.Create(MediaSelectionEngine.Compare)).FirstOrDefault();
            // Popularity is not comparable with an installed model's tier, so a discovered model is only proposed when nothing
            // usable is installed in this lane or it fits this PC strictly better than what is installed.
            if (current is not null && best.Fit.Rank >= current.Fit.Rank) continue;

            MediaDiscoveryMeta d = best.Variant.Discovery!;
            string why = current is null
                ? $"No comparable installed {lane} {cap.Label.ToLowerInvariant()} model in this catalogue; it is estimated to {Describe(best.Fit.Class)}"
                : $"It is estimated to {Describe(best.Fit.Class)}, better than installed {current.Variant.Title} ({Describe(current.Fit.Class)})";
            string heading = current is null ? $"{cap.Label} candidate for this PC" : $"Better {cap.Label.ToLowerInvariant()} model available for this PC";
            string reason = $"{heading}: {best.Variant.Title}. {why}; "
                + $"ranked by hardware fit, then popularity ({MediaDiscoveryCatalogue.N(d.Downloads)} downloads, {MediaDiscoveryCatalogue.N(d.Likes)} likes), then recency.";
            result.Add(new MaintenanceProposal
            {
                Kind = MediaMaintenanceProposals.Kind, Key = best.Variant.Id, Repo = best.Variant.Repository, Revision = best.Variant.Revision,
                SizeBytes = best.Variant.SizeBytes, FitClass = best.Fit.Code, License = best.Variant.License, Capability = cap.Id,
                Lane = lane, LaneEvidence = best.Variant.LaneEvidence, Reason = reason,
                Detail = "Hugging Face discovery, " + MediaDiscoveryCatalogue.SourceLabel + ". " + reason + " Review licence in the Model Hub; nothing is downloaded until you approve it."
            });
        }
        return result;
    }

    private static string Describe(MediaFitClass c) => c switch
    {
        MediaFitClass.Fits => "fit this GPU", MediaFitClass.Offload => "run with offloading", MediaFitClass.Unknown => "have unknown fit", _ => "be too large"
    };
}

/// <summary>The effective catalogue (curated + discovered) for live code paths, rebuilt only when the discovery file changes.</summary>
internal static class MediaDiscoveryLive
{
    internal static bool IsDiscoveryUsable(
        (DateTime? LastSuccess, DateTime? LastAttempt, string? Error, string Status) status,
        DateTime? nowUtc = null, Func<bool>? internetEnabled = null)
    {
        return NetworkAllowsDiscovery(internetEnabled) && IsCurrentDiscovery(status, nowUtc ?? DateTime.UtcNow);
    }

    internal static bool NetworkAllowsDiscovery(Func<bool>? internetEnabled) =>
        !ModelNetworkPolicy.IsOffline() && (internetEnabled ?? (() => new InternetSettingsService().GetEnabled()))();

    internal static bool IsCurrentDiscovery(
        (DateTime? LastSuccess, DateTime? LastAttempt, string? Error, string Status) status, DateTime nowUtc) =>
        IsCurrentDiscovery(status.LastSuccess, status.Error, nowUtc);

    internal static bool IsCurrentDiscovery(DateTime? lastSuccess, string? error, DateTime nowUtc) =>
        error is null && ObservedAtOrBefore(lastSuccess, nowUtc) is { } last
        && nowUtc - last <= TimeSpan.FromHours(24);

    private static DateTime? ObservedAtOrBefore(DateTime? observed, DateTime nowUtc) =>
        nowUtc.Kind == DateTimeKind.Utc && observed is { Kind: DateTimeKind.Utc } date
        && date != default && date <= nowUtc ? date : null;

    /// <summary>Read-only wording and date for the owner; never authorizes offers.</summary>
    internal static (string Status, DateTime? LastSuccess) DescribeSnapshot(
        (DateTime? LastSuccess, DateTime? LastAttempt, string? Error, string Status) status,
        DateTime nowUtc, bool networkAllowed)
    {
        DateTime? valid = ObservedAtOrBefore(status.LastSuccess, nowUtc);
        if (!networkAllowed) return (valid is null ? "offline_unavailable" : "offline_cached", valid);
        if (valid is null) return (status.Status == "never_refreshed" ? "never_refreshed" : "unavailable", null);
        return ((status.Status is "ok" or "partial") && !IsCurrentDiscovery(status, nowUtc)
            ? "stale_cached" : status.Status, valid);
    }

    [ThreadStatic] private static string? _directory;
    /// <summary>Test seam: replaces the state directory the discovery file is read from.</summary>
    internal static string? DirectoryOverride { get => _directory; set => _directory = value; }
    [ThreadStatic] private static MediaCatalogue? _catalogue;
    /// <summary>Test seam: replaces the effective catalogue outright.</summary>
    internal static MediaCatalogue? CatalogueOverride { get => _catalogue; set => _catalogue = value; }

    internal sealed record Snapshot(
        MediaCatalogue Catalogue,
        (DateTime? LastSuccess, DateTime? LastAttempt, string? Error, string Status) Status,
        MediaDiscoveredCandidate? ReviewedMusic = null,
        MediaDiscoveredCandidate? ReviewedCutout = null)
    {
        internal MediaCatalogue? ExactCuratedSetupOffers { get; init; }
        internal MediaCatalogue CatalogueForGuidedSetup(DateTime nowUtc) =>
            ExactCuratedSetupOffers is { } reviewed && IsCurrentDiscovery(Status, nowUtc) ? reviewed : Catalogue;
    }

    private static readonly object Sync = new();
    private static (string Dir, string Stamp, Snapshot Value)? _cache;

    internal static MediaDiscoveryStore Store() => DirectoryOverride is { } d ? new MediaDiscoveryStore(d) : new MediaDiscoveryStore();

    /// <summary>Invalidates the stamp even after a replacement with an identical size and timestamp.</summary>
    internal static void Invalidate(string path)
    {
        lock (Sync)
            if (_cache?.Dir == path) _cache = null;
    }

    /// <summary>Reads the merged catalogue and its dates together. Steady-state polling reads only a file stamp.</summary>
    internal static Snapshot ReadSnapshot()
    {
        MediaDiscoveryStore store = Store();
        lock (Sync)
        {
            string stamp;
            try { stamp = store.Stamp(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return Unavailable("catalogue_unreadable"); }
            if (_cache is { } cached && cached.Dir == store.FilePath && cached.Stamp == stamp)
                return cached.Value;
            Snapshot value;
            try
            {
                MediaDiscoveryCatalog file = store.Load();
                string? error = file.LastErrorCode ?? (file.AccessProofVersion > MediaDiscoveryCatalog.CurrentAccessProofVersion
                    ? "newer_access_proof" : file.LastSuccessUtc is not null && !file.HasCurrentAccessProof
                        ? "access_proof_refresh_required" : null);
                bool partial = file.LastIncompleteCardBatchUtc is { Kind: DateTimeKind.Utc } incomplete
                    && incomplete != default && file.LastSuccessUtc is { Kind: DateTimeKind.Utc } published
                    && incomplete == published;
                string status = file.LastSuccessUtc is null && file.LastAttemptUtc is null ? "never_refreshed"
                    : error is null ? (partial ? "partial" : "ok") : error == "access_proof_refresh_required" ? "refresh_required"
                    : error == "newer_access_proof" ? "newer_catalogue"
                    : error is "offline" or "timeout" ? "offline_cached" : "failed_cached";
                // Explicit live keyword search can persist newer rows without changing the last full
                // refresh date. Retain them for review, but do not grant them that batch's offer status.
                // Older writers could also persist partial rows during a failure; keep that fence.
                if (file.LastSuccessUtc is { Kind: DateTimeKind.Utc } last && last != default)
                {
                    file.Candidates.RemoveAll(c => c.LastSeenUtc.Kind != DateTimeKind.Utc || c.LastSeenUtc == default
                        || (file.LastErrorCode is not null && c.LastSeenUtc > last));
                    if (file.ReviewedCutout is { } cutout && !ObservedBy(cutout.LastSeenUtc, last))
                        file.ReviewedCutout = null;
                }
                else
                {
                    file.Candidates.Clear();
                    file.ReviewedCutout = null;
                }
                MediaCompanionRegistry registry = MediaCompanionRegistry.Shipped;
                MediaCatalogue catalogue = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, file, registry);
                MediaCatalogue guided = MediaDiscoveryCatalogue.WithExactCuratedSetupOffers(catalogue, file, registry);
                value = new(catalogue, (file.LastSuccessUtc, file.LastAttemptUtc, error, status),
                    SelectPublishedMusic(file.Candidates, file.LastSuccessUtc), file.ReviewedCutout)
                {
                    ExactCuratedSetupOffers = ReferenceEquals(guided, catalogue) ? null : guided
                };
                // An atomic writer may have replaced the file during the read; never cache the mixed observation.
                if (stamp != store.Stamp()) return Unavailable("catalogue_changed");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                value = Unavailable("catalogue_unreadable");
            }
            _cache = (store.FilePath, stamp, value);
            return value;
        }

        static Snapshot Unavailable(string error) => new(MediaCatalogue.Shipped, (null, null, error, "failed_cached"));
    }

    private static bool ObservedBy(DateTime seen, DateTime last) =>
        seen.Kind == DateTimeKind.Utc && seen != default && seen <= last;

    private static MediaDiscoveredCandidate? SelectPublishedMusic(
        IEnumerable<MediaDiscoveredCandidate> candidates, DateTime? published)
    {
        if (published is not { Kind: DateTimeKind.Utc } batch || batch == default) return null;
        MediaDiscoveredCandidate? newest = null;
        bool ambiguous = false;
        foreach (MediaDiscoveredCandidate candidate in candidates)
        {
            if (!ObservedBy(candidate.LastSeenUtc, batch) || !MusicDiscoveryOffer.IsEligible(candidate)) continue;
            if (newest is null || candidate.LastSeenUtc > newest.LastSeenUtc)
            {
                newest = candidate;
                ambiguous = false;
            }
            else if (candidate.LastSeenUtc == newest.LastSeenUtc)
            {
                // Equal observation time does not establish which publisher
                // revision was reviewed. Never choose by key or fall back to
                // an earlier receipt if the latest eligible evidence conflicts.
                ambiguous = true;
            }
        }
        return ambiguous ? null : newest;
    }

    internal static Snapshot ReadEffectiveSnapshot()
    {
        Snapshot snapshot = ReadSnapshot();
        return CatalogueOverride is { } catalogue ? snapshot with { Catalogue = catalogue } : snapshot;
    }

    internal static MediaCatalogue Effective() => CatalogueOverride ?? ReadSnapshot().Catalogue;

    internal static (DateTime? LastSuccess, DateTime? LastAttempt, string? Error, string Status) Status() =>
        ReadSnapshot().Status;

}

internal static class MediaDiscoveryEndpoints
{
    internal static MediaDiscoverySearchCandidateDto SearchDto(MediaDiscoveredCandidate c)
    {
        string? sha = ModelDiscoveryIdentity.NormalizeSha256(c.Sha256);
        var dto = new MediaDiscoverySearchCandidateDto
        {
        Key = c.Key, RepoId = c.RepoId, Revision = c.Revision, Path = c.Path,
        Title = c.FileName, DownloadUrl = ModelDiscoveryIdentity.PinnedUrl(c.RepoId, c.Revision, c.Path),
        SizeBytes = c.SizeBytes,
        Capability = c.Capability, Lane = c.Lane, LaneEvidence = c.LaneEvidence,
        RegistryFamilyId = c.RegistryFamilyId, Precision = c.Precision, ParametersBillion = c.ParametersBillion,
        License = c.License, Sha256 = sha, Downloads = c.Downloads, Likes = c.Likes, LastModifiedUtc = c.LastModifiedUtc,
        ExecutionBlockedReason = MediaDiscoveryPolicy.LiveExecutionBlock(c.Path, c.Precision),
        };
        dto.Downloadable = c.SizeBytes > 0 && sha is not null && dto.ExecutionBlockedReason is null;
        dto.BundledVideoGraphAcceptsStartImage = MediaCatalogueView.BundledVideoGraphAcceptsStartImage(c.Capability, c.RegistryFamilyId,
            dto.ExecutionBlockedReason is null && MediaDiscoveryPolicy.IsSingleFileDiscoverable(c.RegistryFamilyId));
        return dto;
    }

    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/media/discovery", (string? lane, InternetSettingsService internet) =>
        {
            var (hw, summary, managedCapacity) = MediaCatalogueLive.DetectCatalogueHardware();
            var snapshot = MediaDiscoveryLive.ReadEffectiveSnapshot();
            var status = snapshot.Status;
            MediaCatalogue effective = snapshot.Catalogue;
            DateTime now = DateTime.UtcNow;
            bool networkAllowed = MediaDiscoveryLive.NetworkAllowsDiscovery(internet.GetEnabled);
            var shown = MediaDiscoveryLive.DescribeSnapshot(status, now, networkAllowed);
            var response = new MediaDiscoveryResponse
            {
                LastAttemptUtc = status.LastAttempt, LastSuccessUtc = shown.LastSuccess, LastErrorCode = status.Error,
                Status = shown.Status, HardwareSummary = summary
            };
            string? laneFilter = lane is null ? null : string.Equals(lane, "uncensored", StringComparison.OrdinalIgnoreCase) ? "uncensored" : "standard";
            bool discoveredUsable = networkAllowed && MediaDiscoveryLive.IsCurrentDiscovery(status, now);
            MediaCatalogueResponse full = MediaCatalogueView.Build(effective, hw, summary, laneFilter ?? "standard", MediaCatalogueLive.InstalledFiles(),
                _ => null, null, discoveredUsable, status.LastSuccess, managedComfyCapacity: managedCapacity);
            foreach (MediaCatalogueCapabilityDto cap in full.Capabilities)
                foreach (MediaCatalogueEntryDto e in cap.Entries.Where(e => e.Discovered && (laneFilter is null || e.Lane == laneFilter)))
                    response.Candidates.Add(e);
            return Results.Ok(response);
        });

        app.MapPost("/api/v1/media/discovery/refresh", async (MediaDiscoveryService discovery, InternetSettingsService internet, CancellationToken ct) =>
        {
            try
            {
                MediaDiscoveryRefreshResultDto result = await discovery.RefreshAsync(force: true, ct, internet.SwitchOffToken);
                return result.Outcome is "ok" or "partial" or "cooldown" or "offline_cached" or "failed_cached" or "skipped_gaming" or "busy" or "cancelled_internet_off"
                    ? Results.Ok(result) : Results.Json(result, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (InvalidDataException)
            {
                return Results.Conflict(new { error = "The media discovery catalogue needs repair before it can be refreshed." });
            }
        }).RequireDesktopOwner();

        app.MapGet("/api/v1/media/discovery/search", async (string? query, string? lane, MediaDiscoveryService discovery, CancellationToken ct) =>
        {
            string q = (query ?? string.Empty).Trim();
            if (q.Length is < 2 or > 100)
                return Results.BadRequest(new { error = "Query must contain between 2 and 100 characters." });
            MediaDiscoveryService.LiveSearchResult result = await discovery.SearchLiveDetailedAsync(q, ct);
            string selectedLane = string.Equals(lane, "uncensored", StringComparison.OrdinalIgnoreCase) ? "uncensored" : "standard";
            IReadOnlyList<MediaDiscoveredCandidate> candidates = result.Candidates.Where(c => string.Equals(c.Lane, selectedLane, StringComparison.OrdinalIgnoreCase)).ToList();
            return Results.Ok(new MediaDiscoverySearchResponse
            {
                Status = result.Status,
                Message = result.Status == "ok" && candidates.Count == 0
                    ? "No runnable media checkpoints matched the selected lane (" + (result.Candidates.Count - candidates.Count) + " in the other lane)."
                    : result.Message,
                Candidates = candidates.Select(SearchDto).ToList()
            });
        }).RequireDesktopOwner();
    }
}
