using Journal = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreJournal;
using Review = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreReviewedPlan;

namespace PaRuX.Server.Orchestration.Gaming;

public sealed partial class GameSaveBackupService
{
    internal sealed record ScopedRestoreRecoveryObservation(Journal.Phase CheckpointPhase,
        Journal.DestinationState ObservedContents);

    // Content evidence only: neither matching contents nor a checkpoint establishes file ownership.
    // No target writes, revision advance, automatic rollback or guarantee of an atomic snapshot.
    internal async Task<ScopedRestoreRecoveryObservation> ObserveScopedEmulatorRecoveryAsync(ManualGameLibrary library,
        ScopedRestorePreparation preparation, ScopedRestoreCheckpoint checkpoint, string ownerReviewedFingerprint,
        bool ownerConfirmed, Func<bool> gameRunning, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(gameRunning);
        if (!ownerConfirmed || preparation.OperationId == Guid.Empty || preparation.OperationId != checkpoint.OperationId ||
            !DigestMatches(preparation.ReviewedFingerprint, ownerReviewedFingerprint) ||
            !IsDigest(preparation.ManifestSha256) || !IsDigest(checkpoint.CheckpointSha256))
            throw InvalidPreparation();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _gamingToken());
        CancellationToken token = linked.Token;
        void RequireIdle()
        {
            token.ThrowIfCancellationRequested();
            if (_gaming() || gameRunning())
                throw new OperationCanceledException("Gaming interrupted the restore recovery observation.");
            token.ThrowIfCancellationRequested();
        }

        await _restoreGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string parent = Path.Combine(_root, ScopedRestoreStagingFolder);
            string ready = Path.Combine(parent, preparation.OperationId.ToString("N"));
            Journal.Checkpoint ReadExpectedCheckpoint()
            {
                RequireIdle();
                RequireProtectedDirectory(parent);
                RequireProtectedDirectory(ready);
                var actual = Journal.Read(ready, preparation.OperationId, token);
                if (actual is null || !DigestMatches(actual.FileSha256, checkpoint.CheckpointSha256) ||
                    !actual.Review.MatchesReview(ownerReviewedFingerprint))
                    throw InvalidPreparation();
                return actual;
            }

            var persisted = ReadExpectedCheckpoint();
            var review = persisted.Review;
            var manifest = await ReadApprovedScopedManifestAsync(ready, preparation, ownerReviewedFingerprint, token)
                .ConfigureAwait(false);
            if (manifest.GameId != review.GameId || manifest.ArchiveId != review.ArchiveId ||
                !DigestMatches(manifest.ArchiveSha256, review.ArchiveSha256) || manifest.Destination != review.Destination ||
                !manifest.Files.Select(item => item.Change).SequenceEqual(review.Files))
                throw InvalidPreparation();

            void CheckSelectedFolder()
            {
                RequireIdle();
                var admission = library.AdmitEmulatorSaveBackup(review.GameId, review.Destination);
                if (ValidateEmulatorSaveFolder(admission?.Folder ?? throw InvalidPreparation()) != review.Destination)
                    throw InvalidPreparation();
            }

            CheckSelectedFolder();
            var observations = new List<Journal.Observation>(review.Files.Count);
            var sampled = new List<(string Path, long? Length, DateTime? LastWrite)>(review.Files.Count);
            long remaining = ScopedReviewBytes;
            foreach (var change in review.Files)
            {
                RequireIdle();
                if (change.Name.Split('/').Any(IsDeviceName) ||
                    !TryResolveInside(review.Destination, change.Name, out var destination))
                    throw InvalidPreparation();
                long? length = GetScopedDestinationLength(review.Destination, destination);
                DateTime? lastWrite = null;
                Review.Content? actual = null;
                if (length is long bytes)
                {
                    if (bytes > remaining) throw InvalidPreparation();
                    lastWrite = File.GetLastWriteTimeUtc(destination);
                    await using var file = OpenScopedRegularFile(destination);
                    string hash = await HashBoundedExactAsync(file, bytes, remaining, RequireIdle, token)
                        .ConfigureAwait(false);
                    actual = new(bytes, hash);
                    remaining -= bytes;
                }
                sampled.Add((destination, length, lastWrite));
                CheckSample(sampled[^1]);
                observations.Add(new(change.Name, actual));
            }

            // Reject detectable drift across the observation window. Equal metadata is not
            // an identity witness and does not authorize any future mutation.
            _ = await ReadApprovedScopedManifestAsync(ready, preparation, ownerReviewedFingerprint, token).ConfigureAwait(false);
            _ = ReadExpectedCheckpoint();
            CheckSelectedFolder();
            foreach (var sample in sampled)
            {
                RequireIdle();
                CheckSample(sample);
            }
            RequireIdle();
            return new(persisted.Stage, Journal.Classify(review, observations));

            void CheckSample((string Path, long? Length, DateTime? LastWrite) sample)
            {
                if (GetScopedDestinationLength(review.Destination, sample.Path) != sample.Length ||
                    (sample.LastWrite is { } timestamp && File.GetLastWriteTimeUtc(sample.Path) != timestamp))
                    throw InvalidPreparation();
            }
        }
        finally { _restoreGate.Release(); }
    }
}
