using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed partial class CandidateEvidenceService
{
    /// <summary>A point-in-time read of one managed Standard file, not launch evidence or permission
    /// to use the file. No digest, path, receipt or persisted authorization is returned.</summary>
    internal async Task<string> CheckReviewedStandardFileAsync(CandidateUtilityComparisonRequest selection,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidShortlistSelection([selection]) || !IsSingleSpeedModelFile(selection.ManagedFileName)
            || selection.ReviewedPublisherSizeBytes is not (> 0 and <= ShortlistMaximumAggregateBytes))
            return "unavailable";

        string name = selection.ManagedFileName;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            CandidateEvidenceIdentity? reviewed = ObserveStandard();
            if (reviewed is null || !OrdinaryFile(reviewed.SizeBytes)) return "unavailable";
            using FileStream? held = TryOpenManagedFileReadLease(name, reviewed.SizeBytes);
            if (held is null || !OrdinaryFile(reviewed.SizeBytes)) return "unavailable";
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(held, limit.Token)
                .ConfigureAwait(false)).ToLowerInvariant();
            limit.Token.ThrowIfCancellationRequested();
            // The held object supplied the bytes. Refuse an observed path or
            // publisher change; this is not the runtime loader’s file handle.
            if (held.Length != reviewed.SizeBytes || !OrdinaryFile(reviewed.SizeBytes)
                || ObserveStandard() is not { } current || !SameIdentity(reviewed, current))
                return "unavailable";
            limit.Token.ThrowIfCancellationRequested();
            return actual == reviewed.LocalSha256 ? "matched" : "mismatch";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            return "timed_out";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return "unavailable";
        }

        CandidateEvidenceIdentity? ObserveStandard()
        {
            lock (CandidateEvidenceMetadataGate.SyncRoot)
            {
                limit.Token.ThrowIfCancellationRequested();
                CandidateEvidenceIdentity? identity = TryCaptureProvenanceSnapshot(selection.CandidateKey, name,
                    out _, requireGeneralChatPipeline: true);
                if (identity is null || identity.LocalSha256 != selection.ReviewedPublisherSha256
                    || identity.SizeBytes != selection.ReviewedPublisherSizeBytes || !HasVerifiedPublisherPin(identity))
                    return null;
                ModelDiscoveryCandidate? candidate = _catalog.Load().Candidates.SingleOrDefault(row =>
                    row.Key == identity.CandidateKey && row.Lifecycle == "Candidate" && row.Disposition == "active");
                return candidate is { PublicUngatedVerified: true } && candidate.RepoId == identity.RepoId
                    && candidate.Revision == identity.Revision && candidate.RepoFilePath == identity.RepoFilePath
                    && !ModelLicenseReviewRules.RequiresReview(candidate.DeclaredLicense, metadataRetrieved: true)
                    && ModelLaneClassifier.Assign(candidate.RepoId, name, candidate.DeclaredTags).Lane
                        == ModelContentProfileIds.Standard ? identity : null;
            }
        }

        bool OrdinaryFile(long size)
        {
            limit.Token.ThrowIfCancellationRequested();
            return IsOrdinaryReviewedManagedFilePath(name, size);
        }
    }

    // Shared point-in-time policy for owner-requested evidence reads. This is
    // neither a filesystem identity lease nor evidence of what a runtime loaded.
    private bool IsOrdinaryReviewedManagedFilePath(string name, long size)
    {
        if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(name) || size <= 0) return false;
        string directory = Path.GetFullPath(_modelsDirectory);
        if (CorporatePackagePathObservation.InspectDirectoryChain(directory) != DirectoryObservation.Ordinary)
            return false;
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
            AttributesToSkip = 0,
            IgnoreInaccessible = false
        };
        string[] matches = Directory.EnumerateFiles(directory, name, options).Take(2).ToArray();
        if (matches.Length != 1 || Path.GetFileName(matches[0]) != name) return false;
        var info = new FileInfo(matches[0]);
        return info.Exists && IsOrdinaryReviewedManagedFileAttributes(info.Attributes) && info.Length == size;
    }

    internal static bool IsOrdinaryReviewedManagedFileAttributes(FileAttributes value) =>
        (value & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) == 0;
}
