using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Review the exact CPU ONNX bytes accepted by the current cutout runtime.
/// An image-segmentation tag alone does not establish a compatible graph or preprocessing.</summary>
internal static class CutoutDiscoveryOffer
{
    internal const string Family = "birefnet-lite-onnx-guided";
    internal const string Capability = "image.cutout";
    internal const string Pipeline = "image-segmentation";

    internal static bool IsSupportedSource(string? repo, string? revision, string? path, long size, string? sha, string? license) =>
        string.Equals(repo, CutoutModel.Repository, StringComparison.OrdinalIgnoreCase)
        && ModelRevisionIdentity.Normalize(revision) is not null
        && path == CutoutModel.RepositoryPath && size == CutoutModel.Bytes
        && string.Equals(sha, CutoutModel.Sha256, StringComparison.OrdinalIgnoreCase)
        && string.Equals(license, CutoutModel.License, StringComparison.OrdinalIgnoreCase);

    internal static MediaDiscoveredCandidate? FromListing(MediaRepoSummary repo, IReadOnlyList<MediaRepoFile> files, DateTime now)
    {
        if (MediaDiscoveryPolicy.RepoRefusal(repo) is not null || repo.PipelineTag != Pipeline) return null;
        MediaRepoFile[] paths = files.Where(file => file.Path == CutoutModel.RepositoryPath).Take(2).ToArray();
        if (paths.Length != 1) return null;
        MediaRepoFile file = paths[0];
        if (!IsSupportedSource(repo.Id, repo.Sha, file.Path, file.SizeBytes, file.Sha256, repo.License)) return null;
        (string lane, _) = MediaLaneClassifier.Classify(repo.Tags, null, repo.Id);
        if (lane != "standard") return null;
        string revision = ModelRevisionIdentity.Normalize(repo.Sha)!;
        return new MediaDiscoveredCandidate
        {
            Key = MediaDiscoveredCandidate.MakeKey(CutoutModel.Repository, revision, file.Path),
            RepoId = CutoutModel.Repository, Revision = revision, Path = file.Path, FileName = CutoutModel.FileName,
            SizeBytes = file.SizeBytes, Sha256 = CutoutModel.Sha256, License = CutoutModel.License,
            Capability = Capability, Lane = "standard", RegistryFamilyId = Family, Precision = "fp32",
            Downloads = repo.Downloads, Likes = repo.Likes, LastModifiedUtc = repo.LastModifiedUtc,
            FirstSeenUtc = now, LastSeenUtc = now
        };
    }

    internal static bool IsEligible(MediaDiscoveredCandidate candidate) =>
        candidate.RegistryFamilyId == Family && candidate.Capability == Capability && candidate.Lane == "standard"
        && candidate.Precision == "fp32" && candidate.FileName == CutoutModel.FileName
        && IsSupportedSource(candidate.RepoId, candidate.Revision, candidate.Path, candidate.SizeBytes, candidate.Sha256, candidate.License);
}
