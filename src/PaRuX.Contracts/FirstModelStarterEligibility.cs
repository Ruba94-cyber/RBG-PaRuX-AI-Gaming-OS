using System;
using System.Linq;

namespace PaRuX.Contracts;

/// <summary>Eligibility for the default first-run recommendation only. Other models remain
/// discoverable for explicit selection; an eligible estimate is not proof of load or answer quality.</summary>
public static class FirstModelStarterEligibility
{
    public static bool CanRecommend(FirstModelCandidate? candidate) =>
        candidate is { Rank: > 0, Suitability: "FitsOnGpu" or "SplitWithRam" or "CpuOnly" }
        && candidate.RuntimeRequirementState is not ("NeedsRuntimeUpdate" or "NeedsUserAction" or "Unverified")
        && candidate.Model is { ContentProfileId: ModelContentProfileIds.Standard } model
        && model.CapabilityIds?.Contains(ModelCapabilityIds.GeneralChat, StringComparer.Ordinal) == true;
}
