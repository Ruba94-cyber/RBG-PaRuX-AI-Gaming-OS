using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

/// <summary>Explicit one-time consent evidence for starting a pinned Candidate transfer.</summary>
public sealed class StartCandidateDownloadRequest
{
    public ModelDownloadLicenseEvidence? LicenseEvidence { get; set; }
    /// <summary>Optional exact publisher bytes shown by a maintenance suggestion before explicit consent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CandidateUtilityReviewedPublisherPin? ReviewedPublisherPin { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? OtherFields { get; set; }

    public bool MatchesReviewedPublisherBytes(ModelDiscoveryCandidate candidate) =>
        ReviewedPublisherPin is not { } pin || (pin.IsValid() && candidate.DeclaredSizeBytes is long size
            && pin.Matches(candidate.DeclaredSha256, size));
}
