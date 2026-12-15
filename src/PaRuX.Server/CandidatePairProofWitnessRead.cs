using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Explicit read of the production recommendation proof. Never invokes the recommendation
/// service, writes state, or gives the client authority to promote.</summary>
internal static class CandidatePairProofWitnessRead
{
    internal static CandidateUtilityComparisonResponse Attach(CandidateUtilityComparisonResponse pair,
        bool requested, CandidatePairRecommendationProofWitness? witness, bool busy)
    {
        if (!requested) return pair;
        if (pair.Disposition != "CandidateMeetsReferenceMargin" || !pair.RequiresHumanReview
            || pair.IsRecommendation || pair.PromotionPerformed || pair.RoutingChanged)
            return pair with { RecommendationProofStatus = "not_applicable", RecommendationProofWitness = null };

        // Missing proof is not a negative result for the independently observed pair.
        // A busy or unverified proof read adds no recommendation, or route authority.
        return pair with
        {
            RecommendationProofStatus = busy ? "busy" : witness is null ? "unavailable" : "available",
            RecommendationProofWitness = busy ? null : witness
        };
    }

    internal static async Task<CandidatePairRecommendationProofWitness?> ReadAsync(
        CandidateUtilityComparisonRequest request, CandidateUtilityReviewedPublisherPin reviewedPin,
        CandidateProofIdentity expectedChallenger, CandidateProofIdentity expectedReference, string policySha,
        CandidateProofEnvironment quality, CandidateProofEnvironment performance, IRecommendationProofSource source,
        IActiveTextModelIdentitySource active, string referencePath, Func<bool> mayRead, CancellationToken ct)
    {
        if (!request.IncludeRecommendationProofWitness || !mayRead() || string.IsNullOrEmpty(referencePath)
            || !ModelDiscoveryIdentity.IsSafeKey(request.CandidateKey)
            || !ModelDownloadProvenanceManifestStore.IsSafeFileName(request.ManagedFileName))
            return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            budget.Token.ThrowIfCancellationRequested();
            var result = await source.CreateProofAsync(request.CandidateKey, request.ManagedFileName, budget.Token)
                .ConfigureAwait(false);
            if (!mayRead() || result.Comparison.Disposition != CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin
                || result.Proof is not { } proof || !CandidateEvaluationProfileCatalog.IsCurrentGeneralChatProof(proof)
                || proof is not { ProofVersion: 1, Capability: CandidateEvaluationScope.GeneralChatCapability,
                    RouteRole: CandidateEvaluationScope.GeneralChatRouteRole, AutoProfile: CandidateEvaluationScope.GeneralChatAutoProfile }
                || proof.PolicySha256 != policySha || proof.QualityEnvironment != quality || proof.PerformanceEnvironment != performance
                || proof.Incumbent.Identity != expectedReference || proof.Challenger.Identity != expectedChallenger
                || expectedChallenger.CandidateKey == expectedReference.CandidateKey
                || expectedChallenger.LocalSha256 == expectedReference.LocalSha256
                || proof.Challenger.Identity.CandidateKey != request.CandidateKey
                || proof.Challenger.Identity.ManagedFileName != request.ManagedFileName
                || CandidateUtilityReviewedPublisherPin.FromRequest(request) != reviewedPin
                || !reviewedPin.Matches(proof.Challenger.Identity.LocalSha256, proof.Challenger.Identity.SizeBytes)
                || proof.ProofSha256 != CandidateUtilityProofDigest.Proof(proof))
                return null;

            var (healthy, path) = await active.ReadAsync(budget.Token).ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            var referencePin = new CandidateUtilityReviewedPublisherPin(expectedReference.LocalSha256, expectedReference.SizeBytes);
            if (!mayRead() || !healthy || !string.Equals(path, referencePath, StringComparison.OrdinalIgnoreCase)
                || !ModelDiscoveryIdentity.IsSafeKey(expectedReference.CandidateKey)
                || !ModelDownloadProvenanceManifestStore.IsSafeFileName(expectedReference.ManagedFileName)
                || !expectedReference.ManagedFileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                || !ModelRevisionIdentity.IsValid(expectedReference.Revision) || !referencePin.IsValid()
                || !source.IsPolicyCurrent(proof) || !source.IsSnapshotCurrent(proof)
                || !mayRead() || !active.IsSameLiveModel(referencePath, referencePin.Sha256, healthy))
                return null;

            return new(proof.ProofSha256, expectedReference.CandidateKey, expectedReference.ManagedFileName,
                expectedReference.Revision, referencePin);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        { return null; }
    }
}
