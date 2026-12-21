namespace PaRuX.Contracts;

/// <summary>The dedicated explicit manual endpoint has no legacy or automatic mode.</summary>
public sealed record ReviewedProofPromotionRequest(string Protocol, bool Confirmed, long ExpectedGeneration,
    string CandidateKey, string ManagedFileName, CandidateEvaluationReviewedPublisherPin Challenger,
    CandidatePairRecommendationProofWitness Comparison)
{
    public const string ProtocolV1 = "parux.candidate-reviewed-proof-promotion.v1";
    public const string CapabilityRoute = "/api/v1/models/candidate-recommendation/reviewed-proof-capability";
    public const string PromoteRoute = "/api/v1/models/candidate-recommendation/promote-reviewed-proof";
}

/// <summary>Point-in-time observation of a stored proof, never a confirmation or a transition request.</summary>
public sealed record ReviewedProofStoredObservationRequest(long ExpectedGeneration, string CandidateKey,
    string ManagedFileName, CandidateEvaluationReviewedPublisherPin Challenger,
    CandidatePairRecommendationProofWitness Comparison, DateTimeOffset DispatchedUtc)
{
    public const string Route = "/api/v1/models/candidate-recommendation/observe-reviewed-proof";

    public bool IsFreshAt(DateTimeOffset now) =>
        DispatchedUtc.Offset == TimeSpan.Zero && now.Offset == TimeSpan.Zero
        && DispatchedUtc > DateTimeOffset.UnixEpoch && DispatchedUtc <= now
        && now - DispatchedUtc <= TimeSpan.FromMinutes(15);
}

public sealed record ReviewedProofStoredObservation(bool ExactProofCurrentlyStored, DateTimeOffset ObservedUtc);
