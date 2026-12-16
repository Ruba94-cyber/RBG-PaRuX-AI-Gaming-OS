using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Recognizes a fresh listing of the exact reviewed AIO bytes used by Create Music.
/// A new architecture, workflow, or repack is not compatible merely because it has a music tag.</summary>
internal static class MusicDiscoveryOffer
{
    internal const string PublisherRepository = "Comfy-Org/ACE-Step-1.5";
    internal const string Family = "ace-step-1.5-aio-guided";
    internal const string Capability = "audio.music";
    internal const int SourcePathReviewVersion = 1;

    private static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];

    internal static bool IsSupportedPath(string? path)
    {
        if (!ModelDiscoveryIdentity.IsSafeRepoFilePath(path) || Leaf(path!) != MusicWorkflow.CheckpointFileName)
            return false;
        var parts = path!.Split('/');
        if (parts.Length is < 2 or > 6) return false;
        foreach (string folder in parts[..^1])
        {
            // Only ordinary publisher asset folders. No sharded/component or
            // special folders, even when a fixture reports matching hashes.
            if (folder.Length > 64 || !char.IsAsciiLetterOrDigit(folder[0])
                || !char.IsAsciiLetterOrDigit(folder[^1])
                || folder.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_'))
                return false;
            if (folder.ToLowerInvariant().Split('-', '_').Any(part =>
                part.StartsWith("split", StringComparison.Ordinal) || part.StartsWith("shard", StringComparison.Ordinal)
                || part.StartsWith("aux", StringComparison.Ordinal) || part is
                "part" or "parts" or "adapter" or "adapters" or "lora" or "loras" or "vae" or "vaes"
                or "clip" or "mmproj" or "projector" or "encoder" or "encoders" or "helper" or "helpers"
                or "debug" or "metadata")) return false;
        }
        return true;
    }

    internal static bool IsSupportedSource(string? repo, string? revision, string? path, long size, string? sha, string? license) =>
        string.Equals(repo, PublisherRepository, StringComparison.OrdinalIgnoreCase)
        && ModelRevisionIdentity.Normalize(revision) is not null
        && IsSupportedPath(path)
        && size == MusicWorkflow.CheckpointBytes
        && string.Equals(sha, MusicWorkflow.CheckpointSha256, StringComparison.OrdinalIgnoreCase)
        && string.Equals(license, MusicWorkflow.License, StringComparison.OrdinalIgnoreCase);

    internal static MediaDiscoveredCandidate? FromListing(MediaRepoSummary repo, IReadOnlyList<MediaRepoFile> files, DateTime now)
    {
        if (MediaDiscoveryPolicy.RepoRefusal(repo) is not null || repo.PipelineTag != "text-to-audio") return null;
        // Do not choose between competing occurrences of the runtime's
        // canonical leaf, including aliases in a disallowed folder.
        MediaRepoFile[] paths = files.Where(file => !string.IsNullOrEmpty(file.Path)
            && Leaf(file.Path).Equals(MusicWorkflow.CheckpointFileName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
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
            FirstSeenUtc = now, LastSeenUtc = now, MusicSourcePathReviewVersion = SourcePathReviewVersion
        };
    }

    internal static bool IsEligible(MediaDiscoveredCandidate c) =>
        c.MusicSourcePathReviewVersion == SourcePathReviewVersion && c.RegistryFamilyId == Family && c.Capability == Capability && c.Lane == "standard"
        && c.Precision == "bf16" && c.FileName == MusicWorkflow.CheckpointFileName
        && IsSupportedSource(c.RepoId, c.Revision, c.Path, c.SizeBytes, c.Sha256, c.License);

    internal static string? ReviewedStepPath(MediaSetupStep step) =>
        step.IsDiscovered && step.Id == MediaSetupPlanner.MusicStepId
        && step.State == MediaSetupStepState.Pending && step.FileName == MusicWorkflow.CheckpointFileName
        && step.FamilyId == Family && step.RegistryFamilyId is null && step.PublisherFilePath is { } path
        && IsSupportedSource(step.RepoId, step.Revision, path, step.SizeBytes, step.Sha256, step.License)
        && step.DownloadUrl == ModelDiscoveryIdentity.PinnedUrl(step.RepoId!, step.Revision!, path) ? path : null;

    internal static MediaFitResult Estimate(MediaDiscoveredCandidate candidate, MediaHardware hardware) =>
        MediaFitEstimator.Estimate(new MediaFitInput(Capability, candidate.Precision, 0,
            candidate.SizeBytes, 0, 0, 0, 0, MusicWorkflow.NormalizeDuration(double.NaN)), hardware);
}
