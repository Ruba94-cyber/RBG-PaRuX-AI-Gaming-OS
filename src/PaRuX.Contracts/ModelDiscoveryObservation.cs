namespace PaRuX.Contracts;

/// <summary>A publisher observation is specific to the candidate row, not to the most recent catalogue refresh.</summary>
public static class ModelDiscoveryObservation
{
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
