using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal enum RecommendationMetadataRefreshOutcome { Fresh, Partial, CheckedRecently, SavedOnly }

internal static class RecommendationMetadataRefresh
{
    internal sealed record Result(FirstModelAdvice Advice, RecommendationMetadataRefreshOutcome Outcome);

    // From one explicit metadata-only request: observe policy, await the refresh,
    // then read advice for this PC. Never run this chain from passive views.
    internal static async Task<Result> RunAsync(Func<bool> ownsVisit, Func<bool> canContactPublisher,
        Func<CancellationToken, Task<bool>> observeInternet, Func<CancellationToken, Task<ModelDiscoveryRefreshResult>> refresh,
        Func<CancellationToken, Task<FirstModelAdvice>> readAdvice, CancellationToken ct)
    {
        void RequireCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (!ownsVisit()) throw new OperationCanceledException("The recommendation request was retired.", ct);
        }

        RequireCurrent();
        ModelDiscoveryRefreshResult? receipt = null;
        if (canContactPublisher())
        {
            try
            {
                bool online = await observeInternet(ct);
                RequireCurrent();
                if (online && canContactPublisher())
                    receipt = await refresh(ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                // A failed or unconfirmed network refresh must not hide cached advice.
                RequireCurrent();
            }
        }

        RequireCurrent();
        FirstModelAdvice advice = await readAdvice(ct);
        RequireCurrent();
        var outcome = RecommendationMetadataRefreshOutcome.SavedOnly;
        DateTime now = DateTime.UtcNow;
        if (canContactPublisher() && advice is { DiscoveryFirst: true, OfflineMode: false, CatalogFreshness: "live",
            DiscoveryLastBroadSuccessUtc: { Kind: DateTimeKind.Utc } broad,
            DiscoveryLastSuccessUtc: { Kind: DateTimeKind.Utc } latest }
            && broad > DateTime.UnixEpoch && broad <= latest && latest <= now)
        {
            if (receipt?.Outcome == "cooldown")
                outcome = RecommendationMetadataRefreshOutcome.CheckedRecently;
            else if (receipt is { Outcome: "refreshed", ObservedUtc: { Kind: DateTimeKind.Utc } observed }
                && observed == broad)
            {
                bool incomplete = receipt.ReasonCode is "catalogue_feeds_unavailable" or "catalogue_feeds_and_capacity_limited"
                    or "catalogue_capacity_limited" or "catalogue_repository_checks_incomplete"
                    || receipt.UnavailableCohorts is { Count: > 0 } || receipt.IncompleteRepositoryCohorts is { Count: > 0 };
                outcome = incomplete ? RecommendationMetadataRefreshOutcome.Partial
                    : receipt.ReasonCode is null && receipt.ErrorCode is null
                        ? RecommendationMetadataRefreshOutcome.Fresh : RecommendationMetadataRefreshOutcome.SavedOnly;
            }
        }
        return new(advice, outcome);
    }
}
