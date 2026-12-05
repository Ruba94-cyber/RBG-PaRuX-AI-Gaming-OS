using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Server.Knowledge;
using Journal = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreJournal;
using Review = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreReviewedPlan;

namespace PaRuX.Server.Orchestration.Gaming;

public sealed partial class GameSaveBackupService
{
    internal sealed record ScopedRestoreCheckpoint(Guid OperationId, string CheckpointSha256);
    private static readonly JsonSerializerOptions ScopedStagingJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12
    };

    // Durable managed checkpoint only: no game-folder writes and no filesystem lease or authority to publish later.
    internal async Task<ScopedRestoreCheckpoint> CheckpointScopedEmulatorRestoreAsync(ManualGameLibrary library,
        ScopedRestorePreparation preparation, string ownerReviewedFingerprint, bool ownerConfirmed,
        Func<bool> gameRunning, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(gameRunning);
        if (!ownerConfirmed || preparation.OperationId == Guid.Empty ||
            !DigestMatches(preparation.ReviewedFingerprint, ownerReviewedFingerprint) ||
            !IsDigest(preparation.ManifestSha256))
            throw new InvalidDataException("A bound, explicitly approved emulator restore preparation is required.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _gamingToken());
        CancellationToken token = linked.Token;
        void RequireIdle()
        {
            token.ThrowIfCancellationRequested();
            if (_gaming() || gameRunning())
                throw new OperationCanceledException("Gaming interrupted restore checkpoint verification.");
        }

        await _restoreGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireIdle();
            string parent = Path.Combine(_root, ScopedRestoreStagingFolder);
            RequireProtectedDirectory(parent);
            string ready = Path.Combine(parent, preparation.OperationId.ToString("N"));
            RequireProtectedDirectory(ready);

            StagedManifest manifest = await ReadApprovedScopedManifestAsync(ready, preparation,
                ownerReviewedFingerprint, token).ConfigureAwait(false);
            var reviewed = Review.Build(manifest.GameId, manifest.ArchiveId, manifest.ArchiveSha256, manifest.Destination,
                manifest.Files.Select(item => item.Change));
            if (!reviewed.MatchesReview(ownerReviewedFingerprint) ||
                reviewed.Files.Sum(item => item.Before?.Bytes ?? 0) > ScopedReviewBytes ||
                reviewed.Files.Sum(item => item.After.Bytes) > ScopedReviewBytes)
                throw InvalidPreparation();

            void CheckSelectedFolder()
            {
                RequireIdle();
                var admission = library.AdmitEmulatorSaveBackup(reviewed.GameId, reviewed.Destination);
                string selected = ValidateEmulatorSaveFolder(admission?.Folder ?? throw InvalidPreparation());
                if (!string.Equals(selected, reviewed.Destination, StringComparison.Ordinal)) throw InvalidPreparation();
            }

            CheckSelectedFolder();
            for (int i = 0; i < reviewed.Files.Count; i++)
            {
                RequireIdle();
                var expected = reviewed.Files[i];
                string stem = RequireCanonicalStageBinding(manifest, reviewed, i);
                if (expected.Before is { } before)
                    await VerifyStagedRestoreFileAsync(ready, stem + ".before", before, RequireIdle, token).ConfigureAwait(false);
                await VerifyStagedRestoreFileAsync(ready, stem + ".after", expected.After, RequireIdle, token).ConfigureAwait(false);
            }

            CheckLocalDirectory(_root);
            var archive = await ReadScopedReviewManifestAsync(reviewed.ArchiveId, token).ConfigureAwait(false);
            if (archive is null || archive.ImportedGameId != reviewed.GameId || archive.Items.Count != reviewed.Files.Count ||
                archive.Backup.Bytes > ScopedReviewBytes || !DigestMatches(archive.Backup.ArchiveSha256, reviewed.ArchiveSha256))
                throw InvalidPreparation();
            await using var container = OpenScopedRegularFile(Path.Combine(_root, "save-" + reviewed.ArchiveId + ".zip"));
            string archiveHash = await HashBoundedExactAsync(container, container.Length, ScopedReviewZipBytes, RequireIdle, token)
                .ConfigureAwait(false);
            if (!DigestMatches(archiveHash, reviewed.ArchiveSha256)) throw InvalidPreparation();

            CheckSelectedFolder();
            var (_, observed) = await BuildScopedReviewAsync(reviewed.GameId, reviewed.ArchiveId, reviewed.Destination,
                archive, RequireIdle, token).ConfigureAwait(false);
            if (!observed.MatchesReview(ownerReviewedFingerprint)) throw InvalidPreparation();
            var observations = observed.Files.Select(item => new Journal.Observation(item.Name, item.Before)).ToArray();

            CheckSelectedFolder();
            RequireProtectedDirectory(ready);
            var checkpoint = Journal.Read(ready, preparation.OperationId, token);
            if (checkpoint is null)
                checkpoint = Journal.Prepare(ready, preparation.OperationId, reviewed, ownerReviewedFingerprint, observations, token);
            else if (checkpoint.Stage != Journal.Phase.Prepared || checkpoint.Revision != 0 ||
                !checkpoint.Review.MatchesReview(ownerReviewedFingerprint) ||
                !checkpoint.Observed.SequenceEqual(observations))
                throw InvalidPreparation();
            return new(checkpoint.OperationId, checkpoint.FileSha256);

        }
        finally { _restoreGate.Release(); }
    }

    private static string RequireCanonicalStageBinding(StagedManifest manifest, Review review, int index)
    {
        var item = manifest.Files[index];
        var expected = review.Files[index];
        string stem = index.ToString("D3", CultureInfo.InvariantCulture);
        if (item.Change != expected || item.BeforeFile != (expected.Before is null ? null : stem + ".before") ||
            item.AfterFile != stem + ".after")
            throw InvalidPreparation();
        return stem;
    }

    private static async Task VerifyStagedRestoreFileAsync(string ready, string leaf, Review.Content expected,
        Action requireIdle, CancellationToken token)
    {
        requireIdle();
        await using var file = OpenProtectedStageFile(ready, leaf);
        string hash = await HashBoundedExactAsync(file, expected.Bytes, ScopedReviewBytes, requireIdle, token)
            .ConfigureAwait(false);
        if (!DigestMatches(hash, expected.Sha256)) throw InvalidPreparation();
    }

    private static async Task<StagedManifest> ReadApprovedScopedManifestAsync(string ready,
        ScopedRestorePreparation preparation, string ownerReviewedFingerprint, CancellationToken token)
    {
        await using var file = OpenProtectedStageFile(ready, "manifest.json");
        if (file.Length is < 1 or > MaxManifestBytes) throw InvalidPreparation();
        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (file.ReadByte() != -1 || !DigestMatches(Convert.ToHexString(SHA256.HashData(bytes)), preparation.ManifestSha256))
            throw InvalidPreparation();
        StagedManifest manifest;
        try { manifest = JsonSerializer.Deserialize<StagedManifest>(bytes, ScopedStagingJson) ?? throw InvalidPreparation(); }
        catch (JsonException) { throw InvalidPreparation(); }
        if (manifest.Version != 1 || manifest.OperationId != preparation.OperationId ||
            !DigestMatches(manifest.ReviewedFingerprint, ownerReviewedFingerprint) ||
            manifest.Files is not { Length: > 0 and <= ScopedReviewFiles } ||
            manifest.Files.Any(item => item?.Change is null))
            throw InvalidPreparation();
        return manifest;
    }

    private static void RequireProtectedDirectory(string directory)
    {
        CheckLocalDirectory(directory);
        RequireOwnerProtection(directory);
    }

    private static FileStream OpenProtectedStageFile(string directory, string leaf)
    {
        RequireProtectedDirectory(directory);
        string path = Path.Combine(directory, leaf); // Internal literal or generated canonical stage filename only.
        RequireOwnerProtection(path);
        return OpenScopedRegularFile(path);
    }

    private static void RequireOwnerProtection(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            !LocalFileProtection.IsRestricted(path) ||
            (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) &
                (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                 UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0))
            throw InvalidPreparation();
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool DigestMatches(string? left, string? right) => IsDigest(left) && IsDigest(right) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left!), Convert.FromHexString(right!));

    private static InvalidDataException InvalidPreparation() =>
        new("The approved emulator restore preparation or current game saves could not be verified.");
}
