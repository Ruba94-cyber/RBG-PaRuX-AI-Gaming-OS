using System;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;

namespace PaRuX.Services;

/// <summary>Explicit Standard manual choice, separate from benchmark or recommendation authority.</summary>
internal static class CandidateManualChatReview
{
    internal static GeneralChatCandidateReview? Eligible(ModelDiscoveryCandidate candidate,
        GeneralChatCandidateReview? stored, DateTime nowUtc)
    {
        if (stored is not { ReviewRequired: false, ReviewAcknowledged: false, ReviewAcknowledgedUtc: null,
                LicenseStatus: ModelLicenseMetadataStatus.Declared, LicenseObservedUtc: { Kind: DateTimeKind.Utc } licenseUtc }
            || nowUtc.Kind != DateTimeKind.Utc || licenseUtc <= DateTime.UnixEpoch || licenseUtc > nowUtc
            || stored.File.CandidateKey != candidate.Key || stored.File.RepoId != candidate.RepoId
            || stored.File.Revision != candidate.Revision || stored.File.RepoFilePath != candidate.RepoFilePath
            || stored.File.Sha256 != candidate.DeclaredSha256 || stored.File.PinnedUrl != candidate.PinnedUrl
            || stored.CandidateObservedUtc != candidate.LastSeenUtc
            || stored.CandidateObservedUtc.Kind != DateTimeKind.Utc || stored.CandidateObservedUtc > nowUtc
            || !GgufFileNaming.IsSinglePrimaryTextWeight(stored.File.LocalFile.FileName)
            || !GgufFileNaming.IsSinglePrimaryTextWeight(candidate.RepoFilePath)
            || CorporateModelImportPolicy.IsFallbackOnlyModelPath(stored.File.LocalFile.FileName)
            || !candidate.PublicUngatedVerified
            || !GeneralChatPublisherPipeline.AllowsGeneralChat(candidate.DeclaredPipelineTag)
            || ModelLaneClassifier.Assign(candidate.RepoId, stored.File.LocalFile.FileName, candidate.DeclaredTags).Lane
                != ModelContentProfileIds.Standard
            || ModelLicenseReviewRules.RequiresReview(candidate.DeclaredLicense, metadataRetrieved: true)
            || !string.Equals(candidate.DeclaredLicense, stored.DeclaredLicense, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.DeclaredLicense, stored.StoredLicense, StringComparison.OrdinalIgnoreCase))
            return null;
        return stored;
    }

    /// <summary>The public publisher digest from the same reviewed receipt, not a new file hash.</summary>
    internal static string? RecordedPublisherChecksum(GeneralChatCandidateReview displayed, GeneralChatCandidateReview? current) =>
        displayed == current && new CandidateUtilityReviewedPublisherPin(displayed.File.Sha256, displayed.File.LocalFile.SizeBytes).IsValid()
            ? displayed.File.Sha256 : null;

    internal static bool Confirms(GeneralChatCandidateReview review, ChatRoutingPreferenceDto? result) =>
        result is { Mode: RouteMode.Manual, Unreadable: false }
        && result.ManualModelFileName == review.File.LocalFile.FileName
        && result.Selector == "parux-manual:" + review.File.LocalFile.FileName;
}
