using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Recognizes a fresh listing of the exact reviewed AIO bytes used by Create Music.
/// A new architecture, workflow, or repack is not compatible merely because it has a music tag.</summary>
internal static class MusicDiscoveryOffer
{
    internal const string PublisherRepository = "Comfy-Org/ACE-Step-1.5";
    internal const string Family = "ace-step-1.5-aio-guided";
    internal const string Capability = "audio.music";

    internal static bool IsSupportedSource(string? repo, string? revision, string? path, long size, string? sha, string? license) =>
        string.Equals(repo, PublisherRepository, StringComparison.OrdinalIgnoreCase)
        && ModelRevisionIdentity.Normalize(revision) is not null
        && path == MusicWorkflow.RepositoryPath
        && size == MusicWorkflow.CheckpointBytes
        && string.Equals(sha, MusicWorkflow.CheckpointSha256, StringComparison.OrdinalIgnoreCase)
        && string.Equals(license, MusicWorkflow.License, StringComparison.OrdinalIgnoreCase);

    internal static MediaDiscoveredCandidate? FromListing(MediaRepoSummary repo, IReadOnlyList<MediaRepoFile> files, DateTime now)
    {
        if (MediaDiscoveryPolicy.RepoRefusal(repo) is not null || repo.PipelineTag != "text-to-audio") return null;
        MediaRepoFile[] paths = files.Where(file => file.Path == MusicWorkflow.RepositoryPath).Take(2).ToArray();
        if (paths.Length != 1) return null;
        MediaRepoFile file = paths[0];
        if (!IsSupportedSource(repo.Id, repo.Sha, file.Path, file.SizeBytes, file.Sha256, repo.License)) return null;
        (string lane, _) = MediaLaneClassifier.Classify(repo.Tags, null, repo.Id);
        if (lane != "standard") return null;
        string revision = ModelRevisionIdentity.Normalize(repo.Sha)!;
        return new MediaDiscoveredCandidate
        {
            Key = MediaDiscoveredCandidate.MakeKey(PublisherRepository, revision, file.Path),
            RepoId = PublisherRepository, Revision = revision, Path = file.Path, FileName = MusicWorkflow.CheckpointFileName,
            SizeBytes = file.SizeBytes, Sha256 = MusicWorkflow.CheckpointSha256, License = MusicWorkflow.License,
            Capability = Capability, Lane = "standard", RegistryFamilyId = Family, Precision = "bf16",
            Downloads = repo.Downloads, Likes = repo.Likes, LastModifiedUtc = repo.LastModifiedUtc,
            FirstSeenUtc = now, LastSeenUtc = now
        };
    }

    internal static bool IsEligible(MediaDiscoveredCandidate c) =>
        c.RegistryFamilyId == Family && c.Capability == Capability && c.Lane == "standard"
        && c.Precision == "bf16" && c.FileName == MusicWorkflow.CheckpointFileName
        && IsSupportedSource(c.RepoId, c.Revision, c.Path, c.SizeBytes, c.Sha256, c.License);

    internal static MediaFitResult Estimate(MediaDiscoveredCandidate candidate, MediaHardware hardware) =>
        MediaFitEstimator.Estimate(new MediaFitInput(Capability, candidate.Precision, 0,
            candidate.SizeBytes, 0, 0, 0, 0, MusicWorkflow.NormalizeDuration(double.NaN)), hardware);
}
