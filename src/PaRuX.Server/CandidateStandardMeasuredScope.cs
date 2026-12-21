using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>The established measured Standard shortlist scope; no new candidate eligibility.</summary>
internal static class CandidateStandardMeasuredScope
{
    internal static bool Includes(ModelDiscoveryCatalogStore catalog, CandidateEvidenceIdentity identity)
    {
        // A previously acknowledged custom licence or a manually installed model can
        // still be reviewed individually; neither is a default shortlist candidate.
        ModelDiscoveryCandidate? candidate = catalog.Load().Candidates.SingleOrDefault(item =>
            item.Key == identity.CandidateKey && item.Lifecycle == "Candidate" && item.Disposition == "active");
        return candidate is not null
            && GeneralChatPublisherPipeline.AllowsGeneralChat(candidate.DeclaredPipelineTag)
            && ModelLaneClassifier.Assign(candidate.RepoId, identity.ManagedFileName, candidate.DeclaredTags).Lane
                == ModelLaneClassifier.Standard
            && !ModelLicenseReviewRules.RequiresReview(candidate.DeclaredLicense, metadataRetrieved: true);
    }
}
