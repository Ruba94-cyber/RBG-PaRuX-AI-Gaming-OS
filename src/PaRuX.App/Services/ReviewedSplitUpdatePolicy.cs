using System;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services;

internal static class ReviewedSplitUpdatePolicy
{
    internal static ManagedSplitMissingReview? CaptureMissing(ManagedModelInfo model)
    {
        if (model.MissingSplitUpdateReview is not { Label.Length: > 0 and <= 200,
                PartCount: >= 2 and <= 120, MissingParts: > 0 } missing
            || missing.MissingParts >= missing.PartCount
            || string.IsNullOrWhiteSpace(missing.Label) || missing.Label != missing.Label.Trim()
            || missing.Label is "." or ".."
            || missing.Label.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
            || model.SplitSet is not null || model.Provenance is not null || model.SizeBytes != 0
            || !string.IsNullOrEmpty(model.FilePath) || !string.IsNullOrEmpty(model.FileName)
            || !string.IsNullOrEmpty(model.RepoId)) return null;
        return missing;
    }

    internal static ManagedSplitUpdateReviewRequest? Capture(ManagedModelInfo model)
    {
        if (model.MissingSplitUpdateReview is not null || model.SplitSet is not { Complete: true, PartCount: >= 2 and <= 120 } split
            || split.UpdateReviewFingerprint is not { } whole
            || !new CandidateUtilityReviewedPublisherPin(whole, model.SizeBytes).IsValid()
            || split.PartFileNames is null || split.PartFileNames.Count != split.PartCount || split.PartFileNames[0] != model.FileName
            || split.MissingPartIndexes is not { Count: 0 }
            || !GgufFileNaming.TryParseSplitPart(model.FileName, out var first) || first.Index != 1
            || first.Total != split.PartCount || first.SetKey != split.SetName
            || !split.PartFileNames.Select((name, i) => GgufFileNaming.TryParseSplitPart(name, out var part)
                && part.SetKey == first.SetKey && part.Total == first.Total && part.Index == i + 1).All(match => match)
            || model.Provenance is not { IntegrityStatus: "verified", LicenseMetadataStatus: ModelLicenseMetadataStatus.Declared } pin
            || model.RepoId is not { Length: > 0 and <= 193 } repo || repo != pin.RepoId
            || ModelRevisionIdentity.Normalize(pin.Revision) is not { } revision || revision != pin.Revision
            || pin.PublisherDeclaredLicense is not { } license || !ModelLicenseReviewRules.IsConservativePermissiveSpdx(license)
            || pin.ExpectedSha256 is not { } digest || !new CandidateUtilityReviewedPublisherPin(digest, pin.SizeBytes).IsValid()
            || pin.ExpectedSha256 != pin.ComputedSha256 || pin.FileLastWriteUtc != model.LastWriteTimeUtc
            || model.SizeBytes < pin.SizeBytes || model.SizeBytes > 512L << 30)
            return null;
        return new(model.FileName, repo, revision, digest, license, model.SizeBytes, split.PartCount, whole);
    }

    internal static bool Matches(ManagedSplitUpdateReviewRequest request, ManagedSplitLocalReview reply,
        DateTimeOffset requested, DateTimeOffset received)
    {
        if (reply.Reviewed != request || requested.Offset != TimeSpan.Zero || received.Offset != TimeSpan.Zero
            || requested > received) return false;
        return reply.Status == "local_verified"
            ? request.InstalledTotalBytes is > 0 and <= ManagedSplitLocalReview.MaximumReviewBytes
                && reply.VerifiedUtc is { } time && time.Offset == TimeSpan.Zero && time > DateTimeOffset.UnixEpoch
                && time >= requested && time <= received
            : reply.Status is ("gaming" or "busy" or "review_budget" or "selection_unavailable")
                && reply.VerifiedUtc is null;
    }

    internal static bool Matches(ManagedSplitUpdateReviewRequest request, ManagedSplitUpdateReview reply)
    {
        if (reply.Reviewed != request) return false;
        if (reply.Status is not ("changed" or "unchanged"))
            return reply.Status is ("gaming" or "busy" or "internet_unavailable" or "selection_unavailable"
                or "publisher_layout_unavailable" or "publisher_unavailable")
                && reply.PublisherRevision is null && reply.PublisherLicense is null && reply.PublisherTotalBytes is null
                && reply.ChangedParts is null;
        return reply.PublisherTotalBytes is > 0 && reply.ChangedParts is { } count && count <= request.PartCount
            && ModelRevisionIdentity.Normalize(reply.PublisherRevision) is { } revision && revision == reply.PublisherRevision
            && reply.PublisherLicense is { } license && ModelLicenseReviewRules.IsConservativePermissiveSpdx(license)
            && (reply.Status == "changed" ? count > 0 && revision != request.InstalledRevision
                : count == 0 && reply.PublisherTotalBytes == request.InstalledTotalBytes
                    && (revision != request.InstalledRevision || license == request.InstalledLicense));
    }
}
