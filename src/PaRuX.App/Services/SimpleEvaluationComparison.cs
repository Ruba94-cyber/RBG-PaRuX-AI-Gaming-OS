using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>A completed run opens a review of saved measurements, never a recommendation.</summary>
internal sealed record SimpleEvaluationComparison(SimpleCandidateEvaluation.Receipt Receipt,
    GeneralChatCandidateReview File, DateTime StartedUtc, DateTime CompletedUtc)
{
    internal static SimpleEvaluationComparison? Capture(SimpleCandidateEvaluation.Receipt receipt,
        CandidateEvaluationJobStatus? status, DateTime nowUtc)
    {
        if (receipt.ReviewedCandidate is not { } file || file.File.CandidateKey != receipt.CandidateKey
            || !receipt.Matches(status) || status is not { Status: "Completed", Phase: "Done", ErrorCode: null,
                QualityStatus: "Completed", PerformanceStatus: "Completed",
                StartedUtc: { Kind: DateTimeKind.Utc } start, CompletedUtc: { Kind: DateTimeKind.Utc } end }
            || status.Capability != CandidateEvaluationScope.GeneralChatCapability
            || status.QualityProfileVersion != CandidateEvaluationScope.GeneralChatQualityProfileVersion
            || status.QualitySuiteId != CandidateEvaluationScope.GeneralChatSuiteId
            || status.QualitySuiteVersion != CandidateEvaluationScope.GeneralChatSuiteVersion
            // General Chat quality is paired with the shared fixed local performance workload.
            || status.PerformanceWorkloadId != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
            || status.PerformanceWorkloadVersion != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion
            || nowUtc.Kind != DateTimeKind.Utc || start <= DateTime.UnixEpoch || end < start || end > nowUtc)
            return null;
        return new(receipt, file, start, end);
    }

    internal async Task<string?> CompareAsync(bool confirmed, SimpleTrendingReview review, Func<bool> ownsScope,
        Func<CancellationToken, Task<CandidateEvaluationJobStatus>> readStatus,
        Func<IReadOnlyList<CandidateUtilityComparisonRequest>, CancellationToken, Task<CandidateMeasuredShortlistRead>> compare,
        bool italian, CancellationToken ct)
    {
        if (!confirmed || review.Peer != Receipt.Peer || review.ReviewedAt(0) != File || review.ReviewedAt(1) is not null)
            return null;
        var status = await CandidateUtilityReadFence.ReadAsync(readStatus, ct, ownsScope);
        if (Capture(Receipt, status, DateTime.UtcNow) != this) return null;
        return await review.CompareAsync(true, ownsScope, compare, italian, ct);
    }
}
