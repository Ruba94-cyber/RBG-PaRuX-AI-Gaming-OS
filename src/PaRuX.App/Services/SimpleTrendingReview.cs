using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>A bounded review of existing measurements; not evaluation, activation or routing authority.</summary>
internal sealed class SimpleTrendingReview
{
    private readonly GeneralChatCandidateReview[] _rows;
    private int _consumed;
    internal bool IsTrending { get; }
    internal DateTime ObservedUtc { get; }
    internal WorkflowQueueIdentity Peer { get; }
    internal IEnumerable<string> Labels => _rows.Select(row => row.File.RepoId + " · " + row.File.LocalFile.FileName);
    internal GeneralChatCandidateReview? ReviewedAt(int index) => index >= 0 && index < _rows.Length ? _rows[index] : null;

    private SimpleTrendingReview(DateTime observed, WorkflowQueueIdentity peer, GeneralChatCandidateReview[] rows,
        bool isTrending = true)
    {
        ObservedUtc = observed;
        Peer = peer;
        _rows = rows;
        IsTrending = isTrending;
    }

    internal SimpleTrendingReview? Select(IReadOnlyList<int> indices)
    {
        if (indices.Count is < 1 or > 2 || indices.Distinct().Count() != indices.Count
            || indices.Any(index => index < 0 || index >= _rows.Length))
            return null;
        return new(ObservedUtc, Peer, indices.Select(index => _rows[index]).ToArray(), IsTrending);
    }

    internal static DateTime? CurrentObservation(ModelDiscoveryCatalog? catalog, DateTime nowUtc)
    {
        return ModelDiscoveryObservation.CurrentBroadObservation(catalog, nowUtc);
    }

    internal static SimpleTrendingReview? Capture(ModelDiscoveryCatalog? catalog, DateTime nowUtc,
        WorkflowQueueIdentity peer, Func<string, GeneralChatCandidateReview?> read) =>
        CaptureOptions(catalog, nowUtc, peer, read, 2);

    // Batch setup may offer more exact files to the owner, but every reviewed
    // batch and comparison still accepts at most two explicitly selected files.
    internal static SimpleTrendingReview? CaptureBatchOptions(ModelDiscoveryCatalog? catalog, DateTime nowUtc,
        WorkflowQueueIdentity peer, Func<string, GeneralChatCandidateReview?> read) =>
        CaptureOptions(catalog, nowUtc, peer, read, 6, preferDistinctRepositories: true);

    private static SimpleTrendingReview? CaptureOptions(ModelDiscoveryCatalog? catalog, DateTime nowUtc,
        WorkflowQueueIdentity peer, Func<string, GeneralChatCandidateReview?> read, int limit, bool preferDistinctRepositories = false)
    {
        if (CurrentObservation(catalog, nowUtc) is not { } observation) return null;
        var rows = new List<GeneralChatCandidateReview>(limit);
        var uniqueRows = catalog!.Candidates.GroupBy(c => c.Key, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single());
        // Preserve the publisher's observed Trending order, not the separate
        // downloads signal. Older Core/cache rows can still be reviewed using
        // stable legacy ordering, without inventing their feed positions.
        var repositories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var alternateVariants = new List<ModelDiscoveryCandidate>();
        foreach (var candidate in uniqueRows.OrderBy(c => c.TrendingFeedPosition is >= 1
                and <= ModelDiscoveryCandidate.MaximumTrendingFeedPosition ? c.TrendingFeedPosition.Value : int.MaxValue)
            .ThenByDescending(c => c.PublisherDownloads).ThenBy(c => c.Key, StringComparer.Ordinal))
        {
            // In the explicit picker, keep one option per represented repository before
            // filling spare rows with additional exact files in their original order.
            if (preferDistinctRepositories && repositories.Contains(candidate.RepoId))
            {
                alternateVariants.Add(candidate);
                continue;
            }
            if (!TryAdd(candidate)) continue;
            repositories.Add(candidate.RepoId);
            if (rows.Count == limit) break;
        }
        foreach (var candidate in alternateVariants)
        {
            if (rows.Count == limit) break;
            TryAdd(candidate);
        }

        bool TryAdd(ModelDiscoveryCandidate candidate)
        {
            if (ReadCurrent(catalog!, candidate, observation, nowUtc, read) is not { } row
                || rows.Any(old => string.Equals(old.File.LocalFile.FileName, row.File.LocalFile.FileName,
                    StringComparison.OrdinalIgnoreCase) || old.File.Sha256 == row.File.Sha256))
                return false;
            rows.Add(row);
            return true;
        }

        return rows.Count == 0 ? null : new(observation, peer, rows.ToArray());
    }

    // Non-Trending review uses the age of the exact publisher row, never the age of a
    // different repository or the breadth/health of the unrelated Trending feed.
    private static DateTime? CurrentInstalledCatalog(ModelDiscoveryCatalog? catalog, DateTime nowUtc) =>
        catalog?.LastSuccessUtc is { Kind: DateTimeKind.Utc } observed
        && nowUtc.Kind == DateTimeKind.Utc && observed > DateTime.UnixEpoch
        && observed <= nowUtc && nowUtc - observed <= TimeSpan.FromHours(24) ? observed : null;

    internal static SimpleTrendingReview? CaptureOtherInstalledOptions(ModelDiscoveryCatalog? catalog, DateTime nowUtc,
        WorkflowQueueIdentity peer, Func<string, GeneralChatCandidateReview?> read)
    {
        if (CurrentInstalledCatalog(catalog, nowUtc) is not { } observation) return null;
        var rows = catalog!.Candidates.GroupBy(candidate => candidate.Key, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .OrderBy(candidate => candidate.RepoId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.RepoFilePath, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Key, StringComparer.Ordinal)
            .Select(candidate => ReadCurrentOtherInstalled(catalog, candidate, nowUtc, read))
            .OfType<GeneralChatCandidateReview>().Take(6).ToArray();
        return rows.Length == 0 ? null : new(observation, peer, rows, isTrending: false);
    }

    private static GeneralChatCandidateReview? ReadCurrentOtherInstalled(ModelDiscoveryCatalog catalog,
        ModelDiscoveryCandidate candidate, DateTime nowUtc, Func<string, GeneralChatCandidateReview?> read)
    {
        if (candidate is not { Lifecycle: "Candidate", Disposition: "active", IgnoredUtc: null,
                DiscoveryCohorts: { } cohorts } || !ModelDiscoveryObservation.IsValidBroadCohortObservation(cohorts)
            || cohorts.Contains("trending", StringComparer.Ordinal)
            || ModelDiscoveryObservation.CandidateMetadataUtc(catalog, candidate, nowUtc) is not { } seen
            || seen <= DateTime.UnixEpoch || nowUtc - seen > TimeSpan.FromHours(24)
            || CandidateManualChatReview.Eligible(candidate, read(candidate.Key), nowUtc) is not { } row
            || !new CandidateUtilityReviewedPublisherPin(row.File.Sha256, row.File.LocalFile.SizeBytes).IsValid()
            || candidate.DeclaredSizeBytes != row.File.LocalFile.SizeBytes)
            return null;

        // A second publisher identity using the same bytes must not alias a picker option.
        return catalog.Candidates.Any(other => !ReferenceEquals(other, candidate) && other.IgnoredUtc is null
            && string.Equals(other.DeclaredSha256, row.File.Sha256, StringComparison.OrdinalIgnoreCase))
            ? null : row;
    }

    internal static SimpleTrendingReview? CaptureEvaluatedFile(ModelDiscoveryCatalog? catalog, DateTime nowUtc,
        WorkflowQueueIdentity peer, GeneralChatCandidateReview expected, Func<string, GeneralChatCandidateReview?> read)
    {
        if (CurrentObservation(catalog, nowUtc) is not { } observation || observation != expected.CandidateObservedUtc)
            return null;
        var review = new SimpleTrendingReview(observation, peer, [expected]);
        return review.Matches(catalog, nowUtc, read) ? review : null;
    }

    private static GeneralChatCandidateReview? ReadCurrent(ModelDiscoveryCatalog catalog, ModelDiscoveryCandidate candidate,
        DateTime observation, DateTime nowUtc, Func<string, GeneralChatCandidateReview?> read) =>
        candidate.IgnoredUtc is null && candidate.DiscoveryCohorts?.Contains("trending", StringComparer.Ordinal) == true
            && ModelDiscoveryObservation.CandidateMetadataUtc(catalog, candidate, nowUtc) == observation
            ? CandidateManualChatReview.Eligible(candidate, read(candidate.Key), nowUtc) : null;

    internal bool Matches(ModelDiscoveryCatalog? catalog, DateTime nowUtc,
        Func<string, GeneralChatCandidateReview?> read)
    {
        if ((IsTrending ? CurrentObservation(catalog, nowUtc) : CurrentInstalledCatalog(catalog, nowUtc)) != ObservedUtc)
            return false;
        foreach (var row in _rows)
        {
            var candidates = catalog!.Candidates.Where(c => c.Key == row.File.CandidateKey).Take(2).ToArray();
            if (candidates.Length != 1 || (IsTrending
                ? ReadCurrent(catalog!, candidates[0], ObservedUtc, nowUtc, read)
                : ReadCurrentOtherInstalled(catalog!, candidates[0], nowUtc, read)) != row)
                return false;
        }
        return true;
    }

    internal async Task<string?> CompareAsync(bool confirmed, Func<bool> ownsReview,
        Func<IReadOnlyList<CandidateUtilityComparisonRequest>, CancellationToken, Task<CandidateMeasuredShortlistRead>> read,
        bool italian, CancellationToken ct, Action<string>? reviewCandidate = null, bool requireAdmittedResult = false,
        Func<DateTime>? utcNow = null)
    {
        if (_rows.Length is < 1 or > 2 || !confirmed || !ownsReview() || ct.IsCancellationRequested
            || Interlocked.Exchange(ref _consumed, 1) != 0)
            return null;
        var requests = _rows.Select(row => new CandidateUtilityComparisonRequest(row.File.CandidateKey,
            row.File.LocalFile.FileName)
        {
            ReviewedPublisherSha256 = row.File.Sha256,
            ReviewedPublisherSizeBytes = row.File.LocalFile.SizeBytes
        }).ToArray();
        var response = await CandidateUtilityReadFence.ReadAsync(cancel => read(requests, cancel), ct, ownsReview);
        if (response is null) return null;
        DateTime clock = utcNow?.Invoke() ?? DateTime.UtcNow;
        if (clock.Kind != DateTimeKind.Utc) return null;
        DateTimeOffset observed = new(clock);
        if (response.ReasonCode is "comparison_core_changed" or "trending_cohort_changed" or "not_current_trending_cohort"
            or "comparison_scope_changed" or "trending_publisher_pin_mismatch" or "publisher_pin_unavailable"
            or "installed_candidate_unavailable" or "comparison_identity_changed")
            // This reason explains why there is no verification; it is not a
            // completed batch result. Leave only the existing explicit retry.
            return requireAdmittedResult ? null : Unconfirmed(italian);
        if (response.ReasonCode is "comparison_environment_not_exact" or "measurement_time_inconsistent")
        {
            // Only the exact empty refusal can explain why this comparison
            // couldn't name a winner; contradictory rows must not be shown.
            return response is { Disposition: "NoWinner", Items.Count: 0, ReviewCandidateKey: null,
                VerifiedUtc: null, WorkloadId: null, WorkloadVersion: null,
                EvidenceRecovery: null, EvidenceRecoveryChallengerKey: null, EvidenceRecoveryItems: null }
                ? ModelDiscoverPolicy.MeasuredShortlistText(response, requests, observed, italian)
                : requireAdmittedResult ? null : Unconfirmed(italian);
        }
        string summary = ModelDiscoverPolicy.MeasuredShortlistText(
            response, requests, observed, italian, out string? admittedCandidate, out bool admitted);
        // Fallback copy is not a delivered result for a batch. Keep the existing
        // explicitly confirmed, limited read recovery available for malformed replies.
        if (requireAdmittedResult && !admitted) return null;
        if (admittedCandidate is not null && ownsReview() && !ct.IsCancellationRequested)
            reviewCandidate?.Invoke(admittedCandidate);
        return summary;
    }

    private static string Unconfirmed(bool italian) => italian
        ? "Confronto non disponibile: dati cambiati o non più verificabili."
        : "Comparison unavailable: evidence changed or could no longer be verified.";
}
