using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Last read-only publication fence for an actual-launch positive pair or a negative
/// pair with displayed measurements. No runtime is started or reprobed. A previously observed
/// live launch must remain the same process publication.</summary>
internal static class CandidatePairPositivePublication
{
    internal sealed record Scope(TextLaunchBinding? Launch, long RoutingRevision, Func<bool> GamingEpochRetired);

    internal static CandidateUtilityComparisonResponse AtPublication(
        CandidateUtilityComparisonResponse response, Scope? reviewedScope, CandidateProofIdentity? expectedReference,
        CandidateProofIdentity? verifiedReference, string? referencePath, string plannedConfiguration,
        Func<TextLaunchBinding?> readLaunch, Func<long> readRoutingRevision, Func<bool> gamingActive,
        Func<bool> ownsReview, Func<bool> policyCurrent, Func<bool> challengerCurrent,
        Func<CandidateProofIdentity, bool> referenceCurrent, Func<bool> evidenceCurrent,
        IActiveTextModelIdentitySource active, CancellationToken ct)
    {
        bool publishesMeasuredRefusal = response is { Disposition: "NoWinner", DecodeSpeed: not null };
        if (reviewedScope is null || (response.Disposition != "CandidateMeetsReferenceMargin" && !publishesMeasuredRefusal))
            return response;

        ct.ThrowIfCancellationRequested();
        // Keep the established policy -> metadata lock order. An advisory read
        // does not wait behind someone changing the reviewed evidence scope.
        return CandidateUtilityPolicyStore.TryWithGate<CandidateUtilityComparisonResponse>(() =>
        {
            if (!Monitor.TryEnter(CandidateEvidenceMetadataGate.SyncRoot)) return Refuse("comparison_scope_changed");
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!ownsReview()) return Refuse("comparison_scope_changed");
                if (GamingLost()) return Refuse("gaming_active");
                if (reviewedScope.RoutingRevision != readRoutingRevision())
                    return Refuse("comparison_environment_changed_during_comparison");
                if (expectedReference is null || expectedReference != verifiedReference
                    || string.IsNullOrEmpty(referencePath)
                    || reviewedScope.Launch is not { Descriptor: { } descriptor }
                    || descriptor.Fingerprint != plannedConfiguration
                    || !CandidateLaunchScope.SamePath(descriptor.ModelPath, referencePath)
                    || !ReferenceEquals(reviewedScope.Launch, readLaunch()))
                    return Refuse("active_runtime_changed_during_comparison");

                if (!policyCurrent()) return Refuse("comparison_policy_changed_during_comparison");
                if (!challengerCurrent()) return Refuse("comparison_reviewed_pin_changed");
                if (!referenceCurrent(expectedReference)
                    || !active.IsSameLiveModel(referencePath, expectedReference.LocalSha256, healthy: true)
                    || !ReferenceEquals(reviewedScope.Launch, readLaunch()))
                    return Refuse("active_runtime_changed_during_comparison");

                if (reviewedScope.RoutingRevision != readRoutingRevision())
                    return Refuse("comparison_environment_changed_during_comparison");
                if (GamingLost()) return Refuse("gaming_active");
                if (!evidenceCurrent()) return Refuse("comparison_evidence_changed_during_comparison");
                // The scoped ledger read may take time: retain all existing
                // terminal guards after that last evidence observation.
                if (GamingLost()) return Refuse("gaming_active");
                if (reviewedScope.RoutingRevision != readRoutingRevision())
                    return Refuse("comparison_environment_changed_during_comparison");
                if (!ReferenceEquals(reviewedScope.Launch, readLaunch()))
                    return Refuse("active_runtime_changed_during_comparison");
                ct.ThrowIfCancellationRequested();
                if (!ownsReview()) return Refuse("comparison_scope_changed");
                // An alias can appear while reading the ledger. Do not publish even
                // a read-only witness or a measured refusal for a retired pair.
                if (!challengerCurrent()) return Refuse("comparison_reviewed_pin_changed");
                if (!referenceCurrent(expectedReference)
                    || !ReferenceEquals(reviewedScope.Launch, readLaunch()))
                    return Refuse("active_runtime_changed_during_comparison");
                if (GamingLost()) return Refuse("gaming_active");
                if (reviewedScope.RoutingRevision != readRoutingRevision())
                    return Refuse("comparison_environment_changed_during_comparison");
                ct.ThrowIfCancellationRequested();
                return response;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or NotSupportedException)
            {
                ct.ThrowIfCancellationRequested();
                return Refuse("comparison_scope_changed");
            }
            finally { Monitor.Exit(CandidateEvidenceMetadataGate.SyncRoot); }
        }) ?? Refuse("comparison_scope_changed");

        bool GamingLost() => reviewedScope.GamingEpochRetired() || gamingActive();

        CandidateUtilityComparisonResponse Refuse(string reason) => new(
            "NoWinner", reason, response.Capability, RequiresHumanReview: true, IsRecommendation: false,
            PromotionPerformed: false, RoutingChanged: false, Interpretation: "no_candidate_recommendation");
    }
}
