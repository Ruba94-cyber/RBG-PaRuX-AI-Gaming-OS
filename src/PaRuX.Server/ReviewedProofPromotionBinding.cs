using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Immutable custody of the proof displayed for a separate owner review. This is not a
/// permission or a proof provider; a caller must still establish consent and perform the live CAS.</summary>
internal sealed class ReviewedProofPromotionBinding
{
    private readonly string _proofSha256;
    private readonly ReviewedSide _challenger;
    private readonly ReviewedSide _incumbent;
    internal long ExpectedGeneration { get; }

    private ReviewedProofPromotionBinding(long expectedGeneration, string proofSha256,
        ReviewedSide challenger, ReviewedSide incumbent)
    {
        ExpectedGeneration = expectedGeneration;
        _proofSha256 = proofSha256;
        _challenger = challenger;
        _incumbent = incumbent;
    }

    private sealed record ReviewedSide(string CandidateKey, string ManagedFileName,
        string Revision, CandidateUtilityReviewedPublisherPin Pin)
    {
        internal bool IsValid() => ModelDiscoveryIdentity.IsSafeKey(CandidateKey)
            && ModelDownloadProvenanceManifestStore.IsSafeFileName(ManagedFileName)
            && ManagedFileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            && ModelRevisionIdentity.Normalize(Revision) == Revision && !string.IsNullOrEmpty(Revision)
            && Pin.IsValid();

        internal bool Matches(CandidateProofIdentity identity) => identity.CandidateKey == CandidateKey
            && identity.ManagedFileName == ManagedFileName && identity.Revision == Revision
            && Pin.Matches(identity.LocalSha256, identity.SizeBytes);
    }

    /// <summary>A canonical proof witness is required for this binding; this alone does not attest its origin.
    /// A positive pair without a witness, a NoWinner, or the old publisher-pin-only review cannot.</summary>
    internal static ReviewedProofPromotionBinding? Capture(long expectedGeneration, string candidateKey,
        string managedFileName, CandidateEvaluationReviewedPublisherPin? reviewedChallenger,
        CandidatePairRecommendationProofWitness? witness)
    {
        if (expectedGeneration < 0 || expectedGeneration > long.MaxValue - 2
            || reviewedChallenger?.IsValid() != true || witness?.ReferencePublisherPin is not { } referencePin
            || !CandidateUtilityReviewedPublisherPin.IsCanonical(witness.ProofSha256, 1))
            return null;
        var challenger = new ReviewedSide(candidateKey, managedFileName, reviewedChallenger.Revision,
            new(reviewedChallenger.Sha256, reviewedChallenger.SizeBytes));
        var incumbent = new ReviewedSide(witness.ReferenceCandidateKey, witness.ReferenceManagedFileName,
            witness.ReferenceRevision, referencePin);
        if (!challenger.IsValid() || !incumbent.IsValid()
            || challenger.CandidateKey == incumbent.CandidateKey || challenger.Pin.Sha256 == incumbent.Pin.Sha256
            || string.Equals(challenger.ManagedFileName, incumbent.ManagedFileName, StringComparison.OrdinalIgnoreCase))
            return null;
        return new(expectedGeneration, witness.ProofSha256, challenger, incumbent);
    }

    /// <summary>Use for the newly recomputed proof and the same proof under begin, pre-load and final commit
    /// guards. ExpectedGeneration is the original stable generation, not the intermediate Pending generation.</summary>
    internal bool Matches(CandidateUtilityComparisonProof? proof, long expectedGeneration) =>
        expectedGeneration == ExpectedGeneration
        && proof is { ProofVersion: 1, Capability: CandidateEvaluationScope.GeneralChatCapability,
            RouteRole: CandidateEvaluationScope.GeneralChatRouteRole,
            AutoProfile: CandidateEvaluationScope.GeneralChatAutoProfile }
        && proof.ProofSha256 == _proofSha256
        && _challenger.Matches(proof.Challenger.Identity) && _incumbent.Matches(proof.Incumbent.Identity)
        && CandidateEvaluationProfileCatalog.IsCurrentGeneralChatProof(proof)
        && CandidateUtilityProofDigest.Proof(proof) == _proofSha256;
}
