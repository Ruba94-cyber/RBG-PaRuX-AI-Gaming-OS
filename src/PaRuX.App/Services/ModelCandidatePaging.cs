using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed class ModelCandidatePaging
{
    internal const int PageSize = 50;
    private string _filter = string.Empty;
    private ModelCohortFilter _cohort;
    private int _pageIndex;

    internal sealed record Page(ModelDiscoveryCandidate[] AllActive, ModelDiscoveryCandidate[] Items,
        IReadOnlyList<ModelDiscoveryCandidate> Matching, int PageIndex)
    {
        internal int MatchingCount => Matching.Count;
        internal int First => Items.Length == 0 ? 0 : PageIndex * PageSize + 1;
        internal int Last => Items.Length == 0 ? 0 : First + Items.Length - 1;
        internal bool CanGoBack => PageIndex > 0;
        internal bool CanGoNext => Last < MatchingCount;
    }

    // A separate projection deliberately exposes no Candidate key, URL, digest, or action.
    internal sealed record HistoricalObservation(string Repository, string FilePath, string Revision,
        DateTime ObservedUtc, IReadOnlyList<string> Cohorts);
    internal const int HistoricalLimit = 12;

    // Filter the existing catalogue only. Each space-separated term may match
    // either the repository name or the file path (for example family + quant).
    private static Func<ModelDiscoveryCandidate, bool> TextFilter(string filter)
    {
        string[] terms = filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return candidate => terms.All(term => candidate.RepoId.Contains(term, StringComparison.OrdinalIgnoreCase)
            || candidate.RepoFilePath.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    internal static IReadOnlyList<HistoricalObservation> ReadHistorical(ModelDiscoveryCatalog catalog,
        string filter, ModelCohortFilter cohort, DateTime now)
    {
        var matchesText = TextFilter(filter);
        static string Source(ModelDiscoveryCandidate item) => item.RepoId + "\n" + item.RepoFilePath;
        var activeSources = catalog.Candidates.Where(item => item is { Disposition: "active" })
            .Select(Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return catalog.Candidates
            .Where(item => ModelDiscoveryObservation.HasUnavailableCohortHistory(item)
                && !activeSources.Contains(Source(item))
                && ModelCohortFilterPresenter.Matches(cohort, item.UnavailableCohortHistory)
                && matchesText(item))
            .Select(item => (Item: item, Observed: ModelDiscoveryObservation.CandidateMetadataUtc(catalog, item, now)))
            .Where(row => row.Observed > DateTime.UnixEpoch)
            .OrderByDescending(row => row.Observed)
            .ThenBy(row => row.Item.RepoId, StringComparer.Ordinal)
            .ThenBy(row => row.Item.RepoFilePath, StringComparer.Ordinal)
            .ThenBy(row => row.Item.Revision, StringComparer.Ordinal)
            .DistinctBy(row => Source(row.Item), StringComparer.OrdinalIgnoreCase)
            .Take(HistoricalLimit)
            .Select(row => new HistoricalObservation(row.Item.RepoId, row.Item.RepoFilePath, row.Item.Revision,
                row.Observed!.Value, Array.AsReadOnly(row.Item.UnavailableCohortHistory!.ToArray())))
            .ToArray();
    }

    // Movement comes only from the two on-screen controls. Build clamps against the
    // current snapshot, including when a refresh removes the current page.
    internal void Move(int direction)
    {
        if (direction == -1 && _pageIndex > 0) _pageIndex--;
        if (direction == 1 && _pageIndex < int.MaxValue) _pageIndex++;
    }

    internal Page Build(IEnumerable<ModelDiscoveryCandidate> candidates, string filter, ModelCohortFilter cohort,
        ModelDiscoveryCatalog? currentCatalog = null, DateTime nowUtc = default)
    {
        filter = filter.Trim();
        if (cohort != _cohort || !string.Equals(filter, _filter, StringComparison.OrdinalIgnoreCase))
            _pageIndex = 0;
        _filter = filter;
        _cohort = cohort;

        ModelDiscoveryCandidate[] allActive = candidates
            .Where(candidate => candidate.Lifecycle == "Candidate" && candidate.Disposition == "active")
            .OrderBy(candidate => candidate.RepoId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.RepoFilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.RepoId, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.RepoFilePath, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Provider, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Revision, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Key, StringComparer.Ordinal)
            .ToArray();

        ModelDiscoveryCandidate[] matches = allActive
            .Where(candidate => ModelCohortFilterPresenter.Matches(cohort, candidate.DiscoveryCohorts))
            .Where(TextFilter(filter))
            .ToArray();
        if (cohort == ModelCohortFilter.Trending
            && ModelDiscoveryObservation.CurrentBroadObservation(currentCatalog, nowUtc) is { } observation)
        {
            // OrderBy is stable: legacy, stale and equal-rank rows retain the
            // existing deterministic order and never gain a fabricated rank.
            matches = matches.OrderBy(candidate =>
                candidate is { Provider: "huggingface", ProviderAdapterVersion: 1,
                    TrendingFeedPosition: >= 1 and <= ModelDiscoveryCandidate.MaximumTrendingFeedPosition }
                && ModelDiscoveryObservation.CandidateMetadataUtc(currentCatalog, candidate, nowUtc) == observation
                    ? candidate.TrendingFeedPosition!.Value : int.MaxValue).ToArray();
        }
        _pageIndex = Math.Min(_pageIndex, matches.Length == 0 ? 0 : (matches.Length - 1) / PageSize);
        return new Page(allActive, matches.Skip(_pageIndex * PageSize).Take(PageSize).ToArray(),
            matches, _pageIndex);
    }
}
