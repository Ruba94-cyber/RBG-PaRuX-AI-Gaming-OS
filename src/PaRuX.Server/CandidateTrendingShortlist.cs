using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>A read-only witness that an explicitly selected cohort belongs to the current
/// Standard-lane Trending observation. This is discovery provenance, not measured evidence.</summary>
internal sealed record CandidateTrendingWitness(string Key, string Repository, string Revision, string Path,
    string Sha256, long SizeBytes, string Licence, string? PublisherPipeline,
    string? PublisherArchitecture, string PublisherTags, int? FeedPosition);
internal sealed record CandidateTrendingShortlist(DateTime ObservedUtc, IReadOnlyList<CandidateTrendingWitness> Rows)
{
    internal static DateTime? ReadBroadObservation(ModelDiscoveryCatalog catalog)
    {
        if (catalog.LastBroadSuccessUtc is { } broad) return broad;
        // Legacy state can prove a broad observation only when its most recent
        // successful batch contains a Trending row. An exact lookup adds none.
        return catalog.LastErrorCode is null && catalog.LastSuccessUtc is { } legacy
            && catalog.Candidates.Any(row => row.LastSeenUtc == legacy
                && row.DiscoveryCohorts?.Contains("trending", StringComparer.Ordinal) == true)
            ? legacy : null;
    }

    internal static CandidateTrendingShortlist? Capture(ModelDiscoveryCatalog catalog,
        IReadOnlyList<CandidateUtilityComparisonRequest> selection, DateTime nowUtc)
    {
        if (catalog.LastErrorCode is not null || catalog.BroadRefreshFailed ||
            !ModelDiscoveryObservation.IsUsableTrendingBreadth(catalog) ||
            nowUtc.Kind != DateTimeKind.Utc ||
            ReadBroadObservation(catalog) is not { Kind: DateTimeKind.Utc } batch ||
            !IsFresh(batch, nowUtc) ||
            !CandidateEvidenceService.ValidShortlistSelection(selection))
            return null;

        var rows = new List<CandidateTrendingWitness>(selection.Count);
        foreach (CandidateUtilityComparisonRequest request in selection)
        {
            ModelDiscoveryCandidate[] matches = catalog.Candidates
                .Where(c => string.Equals(c.Key, request.CandidateKey, StringComparison.Ordinal)).Take(2).ToArray();
            if (matches.Length != 1) return null;
            ModelDiscoveryCandidate c = matches[0];
            if (c is not { Provider: "huggingface", ProviderAdapterVersion: 1, Disposition: "active", Lifecycle: "Candidate",
                    DeclaredSizeBytes: > 0, PublicUngatedVerified: true } ||
                ModelDiscoveryObservation.CandidateMetadataUtc(catalog, c, nowUtc) != batch ||
                c.IgnoredUtc is not null || c.DiscoveryCohorts?.Contains("trending", StringComparer.Ordinal) != true ||
                !ModelDiscoveryIdentity.IsSafeRepoId(c.RepoId) || !ModelDiscoveryIdentity.IsSafeRepoFilePath(c.RepoFilePath) ||
                !string.Equals(c.RepoFilePath.Split('/')[^1], request.ManagedFileName, StringComparison.Ordinal) ||
                !GgufFileNaming.IsSinglePrimaryTextWeight(request.ManagedFileName)
                || !GgufFileNaming.IsSinglePrimaryTextWeight(c.RepoFilePath) ||
                !ModelRevisionIdentity.IsValid(c.Revision) ||
                ModelDiscoveryIdentity.NormalizeSha256(c.DeclaredSha256) is not { } sha ||
                (request.ReviewedPublisherSha256 is { } reviewed && (sha != reviewed
                    || c.DeclaredSizeBytes != request.ReviewedPublisherSizeBytes)) ||
                !GeneralChatPublisherPipeline.AllowsGeneralChat(c.DeclaredPipelineTag) ||
                ModelLaneClassifier.Assign(c.RepoId, request.ManagedFileName, c.DeclaredTags).Lane != ModelLaneClassifier.Standard ||
                ModelLicenseReviewRules.RequiresReview(c.DeclaredLicense, metadataRetrieved: true))
                return null;
            // Same immutable weights do not make a changed publisher observation current.
            // Copy the relevant facts so an in-place catalogue refresh cannot rewrite this witness.
            string tags = System.Text.Json.JsonSerializer.Serialize(c.DeclaredTags?
                .Distinct(StringComparer.Ordinal).OrderBy(tag => tag, StringComparer.Ordinal));
            rows.Add(new(c.Key, c.RepoId, c.Revision, c.RepoFilePath, sha,
                c.DeclaredSizeBytes.GetValueOrDefault(), c.DeclaredLicense!, c.DeclaredPipelineTag,
                c.DeclaredArchitecture, tags, c.TrendingFeedPosition));
        }
        return new(batch, rows.AsReadOnly());
    }

    private static bool IsFresh(DateTime observedUtc, DateTime nowUtc) =>
        observedUtc.Kind == DateTimeKind.Utc && nowUtc.Kind == DateTimeKind.Utc
        && observedUtc <= nowUtc && nowUtc - observedUtc <= TimeSpan.FromHours(24);

    internal bool IsCurrent(DateTime nowUtc) => IsFresh(ObservedUtc, nowUtc);

    internal bool Attests(CandidateEvidenceIdentity identity) =>
        identity.Provider == "huggingface" && Rows.Any(row =>
            row.Key == identity.CandidateKey && row.Repository == identity.RepoId
            && row.Revision == identity.Revision && row.Path == identity.RepoFilePath
            && row.Sha256 == identity.LocalSha256 && row.SizeBytes == identity.SizeBytes);

    internal bool SameAs(CandidateTrendingShortlist? other) =>
        other is not null && ObservedUtc == other.ObservedUtc && Rows.SequenceEqual(other.Rows);
}
