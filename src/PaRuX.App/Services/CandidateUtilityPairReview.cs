using System;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Desktop custody of the exact local evaluation that opened a paired review,
/// not permission or evidence that the model can be promoted.</summary>
internal sealed record CandidateUtilityPairReview(DiscoverSpeedTarget Target, WorkflowQueueIdentity Peer,
    string JobId, DateTime StartedUtc, DateTime CompletedUtc)
{
    internal static CandidateUtilityPairReview? Capture(DiscoverSpeedTarget target, WorkflowQueueIdentity peer,
        CandidateEvaluationJobStatus? job) =>
        job is { CompletedUtc: { Kind: DateTimeKind.Utc } completed, StartedUtc.Kind: DateTimeKind.Utc,
            Eligibility: "EligibleForFurtherReview" }
            && job.CandidateKey == target.CandidateKey && Guid.TryParseExact(job.JobId, "N", out _)
            && job.StartedUtc != default && completed >= job.StartedUtc
            && string.Equals(job.Status?.Trim(), "completed", StringComparison.OrdinalIgnoreCase)
            ? new(target, peer, job.JobId, job.StartedUtc, completed) : null;
}
