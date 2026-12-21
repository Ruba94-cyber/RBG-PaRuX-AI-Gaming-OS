namespace PaRuX.Contracts;

/// <summary>A publisher observation is specific to the candidate row, not to the most recent catalogue refresh.</summary>
public static class ModelDiscoveryObservation
{
    public static bool IsKnownBroadCohort(string? label) =>
        label is "popular" or "new" or "recently_updated" or "trending";

    public static bool IsValidBroadCohortObservation(IReadOnlyCollection<string> labels) =>
        labels.Count <= 4 && labels.All(IsKnownBroadCohort)
        && labels.Distinct(StringComparer.Ordinal).Count() == labels.Count;

    public static bool HasRevisionBoundTrending(ModelDiscoveryCandidate candidate) =>
        candidate is { TrendingFeedPosition: >= 1 and <= ModelDiscoveryCandidate.MaximumTrendingFeedPosition,
            TrendingFeedRevision: { } revision }
        && ModelRevisionIdentity.IsValid(revision) && revision == candidate.Revision
        && candidate.DiscoveryCohorts?.Contains("trending", StringComparer.Ordinal) == true;

    public static bool HasUnavailableCohortHistory(ModelDiscoveryCandidate candidate) =>
        candidate is { Provider: "huggingface", ProviderAdapterVersion: 1, Lifecycle: "Candidate",
            Disposition: "stale", PublicUngatedVerified: true, UnavailableCohortHistory: { Count: >= 1 and <= 4 } labels }
        && candidate.IgnoredUtc is null && !candidate.NoticePending && candidate.NoticeDeferredUntilUtc is null
        && candidate.DiscoveryCohorts is { } original
        && labels.Distinct(StringComparer.Ordinal).Count() == labels.Count
        && labels.All(label => IsKnownBroadCohort(label) && original.Contains(label, StringComparer.Ordinal));

    /// <summary>Read the independent historic witness without substituting a broad, exact or scheduled check.</summary>
    public static DateTime? HistoricalConfirmedBoundedTrending(ModelDiscoveryCatalog? catalog, DateTime nowUtc)
    {
        if (nowUtc.Kind != DateTimeKind.Utc ||
            catalog is not { SchemaVersion: 1, LastConfirmedBoundedTrendingUtc: { Kind: DateTimeKind.Utc } confirmed,
                LastBroadSuccessUtc: { Kind: DateTimeKind.Utc } broad,
                LastSuccessUtc: { Kind: DateTimeKind.Utc } success } ||
            confirmed <= DateTime.UnixEpoch || confirmed > broad || broad > success || success > nowUtc)
            return null;

        // A manifest cannot claim the exact same broad observation both covered Trending and
        // recorded a gap/limit. An earlier confirmed stamp can coexist with a later incomplete one.
        if (confirmed == broad && (catalog.UnavailableBroadCohorts is null
            || catalog.IncompleteBroadRepositoryCohorts is null || !IsUsableTrendingBreadth(catalog)
            || catalog.CapacityLimitedBroadRefreshUtc == broad))
            return null;
        return confirmed;
    }

    public static DateTime? CurrentBroadObservation(ModelDiscoveryCatalog? catalog, DateTime nowUtc)
    {
        // Rank and membership accept only the explicit broad-observation stamp. An exact lookup
        // or a failed broad refresh cannot validate current Trending membership.
        return catalog is { BroadRefreshFailed: false, LastErrorCode: null,
                LastBroadSuccessUtc: { Kind: DateTimeKind.Utc } observation }
            && IsUsableTrendingBreadth(catalog)
            && nowUtc.Kind == DateTimeKind.Utc && observation > DateTime.UnixEpoch
            && observation <= nowUtc && nowUtc - observation <= TimeSpan.FromHours(24)
            ? observation : null;
    }

    // A legacy cache can still show positively observed Trending rows; no broad
    // completeness is inferred. A recorded outage or failed Trending detail probe cannot attest this cohort.
    public static bool IsUsableTrendingBreadth(ModelDiscoveryCatalog catalog) =>
        (catalog.UnavailableBroadCohorts is not { } unavailable
            || IsValidBroadCohortObservation(unavailable) && !unavailable.Contains("trending", StringComparer.Ordinal))
        && (catalog.IncompleteBroadRepositoryCohorts is not { } incomplete
            || IsValidBroadCohortObservation(incomplete) && !incomplete.Contains("trending", StringComparer.Ordinal));

    public static DateTime? CandidateMetadataUtc(ModelDiscoveryCatalog? catalog, ModelDiscoveryCandidate candidate, DateTime nowUtc)
    {
        DateTime observed = candidate.LastSeenUtc;
        if (nowUtc.Kind != DateTimeKind.Utc || observed.Kind != DateTimeKind.Utc || observed == default ||
            catalog?.LastSuccessUtc is not { Kind: DateTimeKind.Utc } lastSuccess || lastSuccess > nowUtc ||
            observed > lastSuccess)
            return null;
        return observed;
    }
}
