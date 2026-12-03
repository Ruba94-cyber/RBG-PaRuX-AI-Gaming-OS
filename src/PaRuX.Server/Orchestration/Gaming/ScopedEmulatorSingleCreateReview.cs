using Journal = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreJournal;

namespace PaRuX.Server.Orchestration.Gaming;

public sealed partial class GameSaveBackupService
{
    internal enum ScopedSingleCreateReview
    {
        OutsideSingleCreateScope,
        EligibleForOwnerReviewOnly,
        MatchingContentsOwnershipUnknown,
        DestinationConflict
    }

    // Read-only observation. No result attests a native writer, grants publish authority,
    // advances a checkpoint, or identifies a file as created by this operation.
    internal async Task<ScopedSingleCreateReview> AnalyzeScopedEmulatorSingleCreateAsync(ManualGameLibrary library,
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
                throw new OperationCanceledException("Gaming interrupted the restore review.");
        }

        await _restoreGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireIdle();
            string parent = Path.Combine(_root, ScopedRestoreStagingFolder);
            RequireProtectedDirectory(parent);
            string ready = Path.Combine(parent, preparation.OperationId.ToString("N"));
            Journal.Checkpoint ReadPrepared()
            {
                RequireIdle();
                RequireProtectedDirectory(ready);
                var actual = Journal.Read(ready, preparation.OperationId, token);
                if (actual is not { Stage: Journal.Phase.Prepared, Revision: 0 } ||
                    !DigestMatches(actual.FileSha256, checkpoint.CheckpointSha256) ||
                    !actual.Review.MatchesReview(ownerReviewedFingerprint))
                    throw InvalidPreparation();
                return actual;
            }

            var persisted = ReadPrepared();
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
                string selected = ValidateEmulatorSaveFolder(admission?.Folder ?? throw InvalidPreparation());
                if (selected != review.Destination) throw InvalidPreparation();
            }

            CheckSelectedFolder();
            if (review.Files.Count != 1 || review.Files[0].Before is not null || review.Files[0].Name.Contains('/'))
                return ScopedSingleCreateReview.OutsideSingleCreateScope;

            var change = review.Files[0];
            if (persisted.Observed.Count != 1 || persisted.Observed[0].Name != change.Name ||
                persisted.Observed[0].Actual is not null || manifest.Files[0].BeforeFile is not null ||
                manifest.Files[0].AfterFile != "000.after" || IsDeviceName(change.Name) ||
                !TryResolveInside(review.Destination, change.Name, out var destination))
                throw InvalidPreparation();

            await using var staged = OpenProtectedStageFile(ready, "000.after");
            string stagedHash = await HashBoundedExactAsync(staged, change.After.Bytes, ScopedReviewBytes, RequireIdle, token)
                .ConfigureAwait(false);
            if (!DigestMatches(stagedHash, change.After.Sha256)) throw InvalidPreparation();

            var length = GetScopedDestinationLength(review.Destination, destination);
            ScopedSingleCreateReview outcome;
            DateTime? lastWrite = null;
            if (length is null)
                outcome = ScopedSingleCreateReview.EligibleForOwnerReviewOnly;
            else if (length != change.After.Bytes)
                outcome = ScopedSingleCreateReview.DestinationConflict;
            else
            {
                lastWrite = File.GetLastWriteTimeUtc(destination);
                await using var file = OpenScopedRegularFile(destination);
                string hash = await HashBoundedExactAsync(file, change.After.Bytes, ScopedReviewBytes, RequireIdle, token)
                    .ConfigureAwait(false);
                if (GetScopedDestinationLength(review.Destination, destination) != length ||
                    File.GetLastWriteTimeUtc(destination) != lastWrite)
                    throw InvalidPreparation();
                outcome = DigestMatches(hash, change.After.Sha256)
                    ? ScopedSingleCreateReview.MatchingContentsOwnershipUnknown
                    : ScopedSingleCreateReview.DestinationConflict;
            }

            CheckSelectedFolder();
            _ = ReadPrepared();
            if (GetScopedDestinationLength(review.Destination, destination) != length ||
                (lastWrite is { } timestamp && File.GetLastWriteTimeUtc(destination) != timestamp))
                throw InvalidPreparation();
            RequireIdle();
            return outcome;
        }
        finally { _restoreGate.Release(); }
    }
}
