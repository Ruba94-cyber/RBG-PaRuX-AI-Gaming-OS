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

    // Movement comes only from the two on-screen controls. Build clamps against the
    // current snapshot, including when a refresh removes the current page.
    internal void Move(int direction)
    {
        if (direction == -1 && _pageIndex > 0) _pageIndex--;
        if (direction == 1 && _pageIndex < int.MaxValue) _pageIndex++;
    }

    internal Page Build(IEnumerable<ModelDiscoveryCandidate> candidates, string filter, ModelCohortFilter cohort)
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
            .Where(candidate => filter.Length == 0
                || candidate.RepoId.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || candidate.RepoFilePath.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        _pageIndex = Math.Min(_pageIndex, matches.Length == 0 ? 0 : (matches.Length - 1) / PageSize);
        return new Page(allActive, matches.Skip(_pageIndex * PageSize).Take(PageSize).ToArray(),
            matches, _pageIndex);
    }
}
