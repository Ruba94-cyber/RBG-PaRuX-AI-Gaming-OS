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

/// <summary>Advanced Chat promotion can spend only the current measured pair, not
/// merely a publisher pin whose incumbent or performance evidence may have changed.</summary>
internal sealed record AdvancedReviewedPairPromotion(CandidateUtilityPairReview Pair,
    CandidateRecommendationStatusResponse State, CandidatePairRecommendationProofWitness Witness,
    CandidateDecodeSpeedComparison Speed)
{
    internal static AdvancedReviewedPairPromotion? Capture(CandidateUtilityPairReview pair,
        CandidateUtilityComparisonRequest request, CandidateUtilityComparisonResponse response,
        CandidateRecommendationStatusResponse state, string? protocol, DateTimeOffset now)
    {
        if (protocol != ReviewedProofPromotionRequest.ProtocolV1 || !SimpleManualAdoptionReview.Ready(state)
            || state.ExactReadbackProtocol != CandidateRecommendationStatusResponse.ExactReadbackProtocolV1
            || request.CandidateKey != pair.Target.CandidateKey || request.ManagedFileName != pair.Target.LocalFile.FileName
            || !request.IncludeRecommendationProofWitness
            || request.ReviewedPublisherSha256 != pair.Target.Sha256
            || request.ReviewedPublisherSizeBytes != pair.Target.LocalFile.SizeBytes
            || !ModelDiscoverPolicy.IsPositivePairEvidence(response, request, CandidateEvaluationScope.GeneralChatCapability)
            || response.ManualPinReason is not null
            || response is not { RecommendationProofStatus: "available", RecommendationProofWitness: { } witness,
                DecodeSpeed: { } speed }
            || !SimpleManualAdoptionReview.ValidWitness(pair.Target, witness)
            || speed.CandidateRecordedUtc.Offset != TimeSpan.Zero || speed.ReferenceRecordedUtc.Offset != TimeSpan.Zero
            || !SimpleManualAdoptionReview.ReviewIsFresh(speed.VerifiedUtc, now)
            || ModelDiscoverPolicy.VerifiedPairSpeedText(speed, now, false) is null)
            return null;

        var result = new AdvancedReviewedPairPromotion(pair, state, witness, speed);
        return result.CreateRequest(pair, state, now) is not null ? result : null;
    }

    internal ReviewedProofPromotionRequest? CreateRequest(CandidateUtilityPairReview? currentPair,
        CandidateRecommendationStatusResponse? currentState, DateTimeOffset now)
    {
        if (currentPair != Pair || currentState != State || !SimpleManualAdoptionReview.ReviewIsFresh(Speed.VerifiedUtc, now))
            return null;
        var target = Pair.Target;
        var challenger = new CandidateEvaluationReviewedPublisherPin(target.Revision, target.Sha256, target.LocalFile.SizeBytes);
        return challenger.IsValid() ? new(ReviewedProofPromotionRequest.ProtocolV1, true,
            State.Generation, target.CandidateKey, target.LocalFile.FileName, challenger, Witness) : null;
    }
}
