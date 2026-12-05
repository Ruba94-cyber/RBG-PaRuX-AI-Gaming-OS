using Journal = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreJournal;
using Review = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreReviewedPlan;

namespace PaRuX.Server.Orchestration.Gaming;

public sealed partial class GameSaveBackupService
{
    internal enum ScopedStageEvidence { Unavailable, VerifiedAtRead, NotRequired }

    internal sealed record ScopedRestoreRecoveryObservation(Journal.Phase CheckpointPhase,
        Journal.DestinationState ObservedContents,
        ScopedStageEvidence StagedBefore, ScopedStageEvidence StagedAfter);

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
                manifest.Files.Length != review.Files.Count ||
                review.Files.Sum(item => item.Before?.Bytes ?? 0) > ScopedReviewBytes ||
                review.Files.Sum(item => item.After.Bytes) > ScopedReviewBytes)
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
            var sampled = new List<(string Path, Review.Content? Content, DateTime? LastWrite)>(review.Files.Count);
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
                sampled.Add((destination, actual, lastWrite));
                CheckSample(sampled[^1]);
                observations.Add(new(change.Name, actual));
            }

            // Inventory the approved private stage independently of the live
            // saves. A missing rollback copy is neither a live-save conflict
            // nor permission to reconstruct or replace anything.
            ScopedStageEvidence stagedBefore = ScopedStageEvidence.NotRequired;
            ScopedStageEvidence stagedAfter = ScopedStageEvidence.VerifiedAtRead;
            for (int i = 0; i < review.Files.Count; i++)
            {
                RequireIdle();
                string stem = RequireCanonicalStageBinding(manifest, review, i);
                var change = review.Files[i];
                if (change.Before is { } before && stagedBefore != ScopedStageEvidence.Unavailable)
                    stagedBefore = await CheckStageAsync(stem + ".before", before).ConfigureAwait(false);
                if (stagedAfter != ScopedStageEvidence.Unavailable)
                    stagedAfter = await CheckStageAsync(stem + ".after", change.After).ConfigureAwait(false);
            }

            // A second bounded read detects a same-size save rewrite with an
            // unchanged timestamp while the private stage was being verified.
            // Neither pass establishes file ownership or an atomic snapshot.
            CheckSelectedFolder();
            long remainingRecheck = ScopedReviewBytes;
            foreach (var sample in sampled)
            {
                RequireIdle();
                CheckSample(sample);
                if (sample.Content is not { } expected) continue;
                await using var file = OpenScopedRegularFile(sample.Path);
                string hash = await HashBoundedExactAsync(file, expected.Bytes, remainingRecheck, RequireIdle, token)
                    .ConfigureAwait(false);
                if (!DigestMatches(hash, expected.Sha256)) throw InvalidPreparation();
                remainingRecheck -= expected.Bytes;
                CheckSample(sample);
            }
            _ = await ReadApprovedScopedManifestAsync(ready, preparation, ownerReviewedFingerprint, token).ConfigureAwait(false);
            _ = ReadExpectedCheckpoint();
            CheckSelectedFolder();
            foreach (var sample in sampled)
            {
                RequireIdle();
                CheckSample(sample);
            }
            RequireIdle();
            return new(persisted.Stage, Journal.Classify(review, observations), stagedBefore, stagedAfter);

            async Task<ScopedStageEvidence> CheckStageAsync(string leaf, Review.Content expected)
            {
                try
                {
                    await VerifyStagedRestoreFileAsync(ready, leaf, expected, RequireIdle, token).ConfigureAwait(false);
                    return ScopedStageEvidence.VerifiedAtRead;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    RequireIdle();
                    return ScopedStageEvidence.Unavailable; // Do not surface filesystem paths or exception text.
                }
            }

            void CheckSample((string Path, Review.Content? Content, DateTime? LastWrite) sample)
            {
                if (GetScopedDestinationLength(review.Destination, sample.Path) != sample.Content?.Bytes ||
                    (sample.LastWrite is { } timestamp && File.GetLastWriteTimeUtc(sample.Path) != timestamp))
                    throw InvalidPreparation();
            }
        }
        finally { _restoreGate.Release(); }
    }
}
