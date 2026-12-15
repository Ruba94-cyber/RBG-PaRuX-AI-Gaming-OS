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
