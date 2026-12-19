using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>A completed run opens a review of saved measurements, never a recommendation.</summary>
internal sealed record SimpleEvaluationComparison(SimpleCandidateEvaluation.Receipt Receipt,
    GeneralChatCandidateReview File, DateTime StartedUtc, DateTime CompletedUtc, string QualityInvocationId)
{
    internal static SimpleEvaluationComparison? Capture(SimpleCandidateEvaluation.Receipt receipt,
        CandidateEvaluationJobStatus? status, DateTime nowUtc)
    {
        if (receipt.ReviewedCandidate is not { } file || file.File.CandidateKey != receipt.CandidateKey
            || !receipt.Matches(status) || status is not { Status: "Completed", Phase: "Done", ErrorCode: null,
                QualityStatus: "Completed", PerformanceStatus: "Completed",
                StartedUtc: { Kind: DateTimeKind.Utc } start, CompletedUtc: { Kind: DateTimeKind.Utc } end }
            || status.QualityInvocationId is not string invocation
            || !Guid.TryParseExact(invocation, "N", out Guid id) || id == Guid.Empty || invocation != id.ToString("N")
            || status.Capability != CandidateEvaluationScope.GeneralChatCapability
            || status.QualityProfileVersion != CandidateEvaluationScope.GeneralChatQualityProfileVersion
            || status.QualitySuiteId != CandidateEvaluationScope.GeneralChatSuiteId
            || status.QualitySuiteVersion != CandidateEvaluationScope.GeneralChatSuiteVersion
            // General Chat quality is paired with the shared fixed local performance workload.
            || status.PerformanceWorkloadId != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
            || status.PerformanceWorkloadVersion != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion
            || nowUtc.Kind != DateTimeKind.Utc || start <= DateTime.UnixEpoch || end < start || end > nowUtc)
            return null;
        return new(receipt, file, start, end, invocation);
    }

    internal sealed record StatusRead(CandidateEvaluationJobStatus? Status,
        SimpleEvaluationComparison? Comparison, bool ReadOnly = false);

    // A known completed status is a pointer to an exact job, not current evidence.
    // Only a transient read interruption (not a contradictory response) may keep it.
    internal static async Task<StatusRead> ReadStatusAsync(SimpleCandidateEvaluation.Receipt receipt,
        SimpleEvaluationComparison? previous, Func<CancellationToken, Task<CandidateEvaluationJobStatus>> read,
        Func<bool> ownsReceipt, Func<SimpleEvaluationComparison, bool> ownsExactFile, Func<DateTime> nowUtc,
        CancellationToken ct)
    {
        bool CanKeepPrevious() => !ct.IsCancellationRequested && ownsReceipt()
            && previous is not null && previous.Receipt == receipt && ownsExactFile(previous);
        bool admittedBeforeRead = CanKeepPrevious();
        try
        {
            var status = await CandidateUtilityReadFence.ReadAsync(read, ct, ownsReceipt);
            var current = Capture(receipt, status, nowUtc());
            if (current is not null && (!ownsExactFile(current) ||
                previous?.Receipt == receipt && previous != current))
                current = null;
            return new(status, current);
        }
        catch (Exception ex) when (ex is HttpRequestException { StatusCode: null,
                HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded }
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return admittedBeforeRead && CanKeepPrevious() ? new(null, previous, ReadOnly: true) : new(null, null);
        }
    }

    internal async Task<string?> CompareAsync(bool confirmed, SimpleTrendingReview review, Func<bool> ownsScope,
        Func<CancellationToken, Task<CandidateEvaluationJobStatus>> readStatus,
        Func<IReadOnlyList<CandidateUtilityComparisonRequest>, CancellationToken, Task<CandidateMeasuredShortlistRead>> compare,
        bool italian, CancellationToken ct, Func<DateTime>? utcNow = null)
    {
        if (!confirmed || review.Peer != Receipt.Peer || review.ReviewedAt(0) != File || review.ReviewedAt(1) is not null)
            return null;
        DateTime NowUtc() => utcNow?.Invoke() ?? DateTime.UtcNow;
        var status = await CandidateUtilityReadFence.ReadAsync(readStatus, ct, ownsScope);
        if (Capture(Receipt, status, NowUtc()) != this) return null;
        DateTime? comparedAt = null;
        DateTimeOffset? verifiedUtc = null;
        bool positiveReview = false;
        string? summary = await review.CompareAsync(true, ownsScope, async (requests, token) =>
        {
            var response = await compare(requests, token);
            verifiedUtc = response.VerifiedUtc;
            return response;
        }, italian, ct, _ => positiveReview = true, utcNow: () =>
        {
            var now = NowUtc();
            comparedAt = now;
            return now;
        });
        if (summary is null) return null;
        // The shortlist reads saved evidence independently. Its response does not
        // attest that the exact job attached to this review is still current.
        var observedAfterComparison = await CandidateUtilityReadFence.ReadAsync(readStatus, ct, ownsScope);
        DateTime readyAt = NowUtc();
        if (Capture(Receipt, observedAfterComparison, readyAt) != this) return null;
        // An exact job reread cannot renew the independent comparison evidence.
        if (positiveReview && (comparedAt is not { } at || readyAt < at ||
            !DiscoverMeasuredShortlistScope.IsManualReviewFresh(verifiedUtc, new DateTimeOffset(readyAt))))
            return null;
        return summary;
    }
}
