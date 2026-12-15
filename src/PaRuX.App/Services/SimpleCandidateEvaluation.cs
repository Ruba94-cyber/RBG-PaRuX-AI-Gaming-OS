using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed class SimpleCandidateEvaluation(GeneralChatCandidateReview candidate, WorkflowQueueIdentity peer)
{
    private int _used;
    internal WorkflowQueueIdentity Peer { get; } = peer;
    internal GeneralChatCandidateReview Candidate { get; } = candidate;
    internal sealed record Receipt(string JobId, string CandidateKey, WorkflowQueueIdentity Peer)
    {
        internal GeneralChatCandidateReview? ReviewedCandidate { get; init; }
        internal bool Matches(CandidateEvaluationJobStatus? status) =>
            status?.JobId == JobId && status.CandidateKey == CandidateKey
            && status.QualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId;
    }

    internal sealed record Capability(string? Protocol);
    internal sealed record StartReply(string? JobId, string? Error = null);
    internal sealed record Outcome(Receipt? Accepted, string? KnownRefusal);

    internal async Task<Outcome?> StartAsync(bool confirmed, Func<bool> stillCurrent,
        Func<WorkflowQueueIdentity?> observe,
        Func<WorkflowQueueIdentity, CancellationToken, Task<Capability?>> checkCapability,
        Func<WorkflowQueueIdentity, string, StartCandidateEvaluationJobRequest, CancellationToken, Task<StartReply>> send,
        CancellationToken ct)
    {
        if (!confirmed || ct.IsCancellationRequested || !stillCurrent() || observe() != Peer
            || Interlocked.Exchange(ref _used, 1) != 0)
            return null;
        var file = Candidate.File;
        var request = new StartCandidateEvaluationJobRequest
        {
            ManagedFileName = file.LocalFile.FileName,
            QualityProfileId = CandidateEvaluationScope.GeneralChatQualityProfileId,
            EvaluationOnly = true,
            ReviewedPublisherRevision = file.Revision,
            ReviewedPublisherSha256 = file.Sha256,
            ReviewedPublisherSizeBytes = file.LocalFile.SizeBytes
        };
        if (!request.TryResolveReviewedPublisherPin(out _) || !CandidateUtilityReviewedPublisherPin.IsCanonical(file.CandidateKey, 1))
            return null;

        var support = await checkCapability(Peer, ct);
        if (ct.IsCancellationRequested || !stillCurrent() || observe() != Peer)
            return new(null, "review_changed_before_dispatch");
        if (support?.Protocol != StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol)
            return new(null, "evaluation_only_not_supported");

        var reply = await send(Peer, file.CandidateKey, request, ct);
        // After dispatch a changed peer or unusable response is not evidence that
        // no job ran. The caller must not retry the request automatically.
        if (observe() != Peer || ct.IsCancellationRequested)
            return new(null, null);
        if (reply.Error is "candidate_evaluation_on_battery" or "candidate_evaluation_power_unknown"
            or "AI paused by Gaming — Return to AI." or "evaluation_busy" or "candidate_license_evidence_missing"
            or "candidate_license_metadata_changed" or "candidate_license_review_required"
            or "candidate_evaluation_reviewed_pin_changed" or "candidate_provenance_unavailable")
            return new(null, reply.Error);
        return reply.Error is null && Guid.TryParseExact(reply.JobId, "N", out _)
            ? new(new Receipt(reply.JobId!, file.CandidateKey, Peer) { ReviewedCandidate = Candidate }, null)
            : new(null, null);
    }
}
