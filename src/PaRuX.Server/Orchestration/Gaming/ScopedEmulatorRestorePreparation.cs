using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Server.Knowledge;
using Review = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreReviewedPlan;

namespace PaRuX.Server.Orchestration.Gaming;

public sealed partial class GameSaveBackupService
{
    internal const string ScopedRestoreStagingFolder = "scoped-restore-staging";
    internal sealed record ScopedRestorePreparation(Guid OperationId, string ReviewedFingerprint, string ManifestSha256);
    private sealed record StagedFile(Review.FileChange Change, string? BeforeFile, string AfterFile);
    private sealed record StagedManifest(int Version, Guid OperationId, string GameId, string ArchiveId,
        string ArchiveSha256, string Destination, string ReviewedFingerprint, StagedFile[] Files);

    // Internal only. Any future caller must obtain explicit desktop-owner approval.
    // Preparation neither writes to the game folder nor authorizes a later commit.
    // A confirmed manifest is evidence of staged bytes, not of a game-save lock.
    internal async Task<ScopedRestorePreparation> PrepareScopedEmulatorRestoreAsync(ManualGameLibrary library,
        string gameId, string id, string archiveSha256, string reviewedFolder, string reviewedFingerprint,
        bool ownerConfirmed, Func<bool> gameRunning, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(gameRunning);
        if (!ownerConfirmed || !ValidId(gameId) || !ValidId(id) ||
            archiveSha256 is not { Length: 64 } || !archiveSha256.All(Uri.IsHexDigit) ||
            reviewedFingerprint is not { Length: 64 } || !reviewedFingerprint.All(Uri.IsHexDigit))
            throw new InvalidDataException("A bound, explicitly approved emulator restore review is required.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _gamingToken());
        CancellationToken token = linked.Token;
        void RequireIdle()
        {
            token.ThrowIfCancellationRequested();
            if (_gaming() || gameRunning())
                throw new OperationCanceledException("Gaming interrupted restore preparation.");
        }
        string SelectedFolder()
        {
            RequireIdle();
            var admission = library.AdmitEmulatorSaveBackup(gameId, reviewedFolder);
            return ValidateEmulatorSaveFolder(admission?.Folder
                ?? throw new InvalidOperationException("The selected emulator game is no longer available."));
        }

        await _restoreGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string target = SelectedFolder();
            CheckLocalDirectory(_root);
            Manifest? archive = await ReadScopedReviewManifestAsync(id, token).ConfigureAwait(false);
            if (archive is null || archive.ImportedGameId != gameId || archive.Items.Count > ScopedReviewFiles ||
                archive.Backup.Bytes > ScopedReviewBytes ||
                !string.Equals(archive.Backup.ArchiveSha256, archiveSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The same-game archive does not match the reviewed backup.");

            await using var container = OpenScopedRegularFile(Path.Combine(_root, "save-" + id + ".zip"));
            long archiveLength = container.Length;
            async Task RequireArchiveAsync()
            {
                container.Position = 0;
                string hash = await HashBoundedExactAsync(container, archiveLength, ScopedReviewZipBytes, RequireIdle, token)
                    .ConfigureAwait(false);
                if (!string.Equals(hash, archiveSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The archive no longer matches the reviewed checksum.");
                container.Position = 0;
            }
            await RequireArchiveAsync().ConfigureAwait(false);
            var (_, review) = await BuildScopedReviewAsync(gameId, id, target, archive, RequireIdle, token).ConfigureAwait(false);
            if (!review.MatchesReview(reviewedFingerprint))
                throw new InvalidDataException("The restore destinations changed since the approved review.");

            string parent = Path.Combine(_root, ScopedRestoreStagingFolder);
            bool existingParent = Directory.Exists(parent);
            Directory.CreateDirectory(parent);
            CheckLocalDirectory(parent);
            if ((!existingParent && !LocalFileProtection.RestrictToCurrentUser(parent)) ||
                !LocalFileProtection.IsRestricted(parent) ||
                (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(parent) &
                    (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                     UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0))
                throw new IOException("Restore preparation storage is not owner-protected.");
            // Bound retained operations, including crash-left .building directories.
            if (Directory.EnumerateFileSystemEntries(parent).Take(8).Count() >= 8)
                throw new InvalidOperationException("Restore preparation storage is full; existing evidence was retained.");
            Guid operation = Guid.NewGuid();
            string ready = Path.Combine(parent, operation.ToString("N"));
            string building = ready + ".building";
            if (Path.Exists(building) || Path.Exists(ready))
                throw new IOException("The new restore preparation directory is occupied.");
            Directory.CreateDirectory(building);
            var ownedFiles = new List<string>();
            bool published = false;
            try
            {
                CheckLocalDirectory(building);
                if (!LocalFileProtection.RestrictToCurrentUser(building))
                    throw new IOException("Could not protect the new restore staging directory.");

                var staged = new List<StagedFile>(review.Files.Count);
                using (var zip = new ZipArchive(container, ZipArchiveMode.Read, leaveOpen: true))
                {
                    if (zip.Comment != EmulatorBinding(gameId, id) || zip.Entries.Count != review.Files.Count)
                        throw new InvalidDataException("The archive file list or game binding differs from the review.");
                    var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
                    foreach (var item in zip.Entries)
                        if (!entries.TryAdd(item.FullName, item))
                            throw new InvalidDataException("The archive contains duplicate paths.");

                    foreach (var change in review.Files)
                    {
                        RequireIdle();
                        if (!TryResolveInside(target, change.Name, out var destination) ||
                            GetScopedDestinationLength(target, destination) != change.Before?.Bytes ||
                            !entries.TryGetValue(change.Name, out var entry) || entry.Length != change.After.Bytes)
                            throw new InvalidDataException("The source or target changed during restore preparation.");
                        string? before = null;
                        string after = staged.Count.ToString("D3") + ".after";
                        if (change.Before is { } original)
                        {
                            before = staged.Count.ToString("D3") + ".before";
                            await using var current = OpenScopedRegularFile(destination);
                            await CopyVerifiedAsync(current, before, original).ConfigureAwait(false);
                        }
                        await using var replacement = entry.Open();
                        await CopyVerifiedAsync(replacement, after, change.After).ConfigureAwait(false);
                        staged.Add(new(change, before, after));
                    }
                }

                // Recheck the open archive, selected folder, and destination set before publishing.
                await RequireArchiveAsync().ConfigureAwait(false);
                if (SelectedFolder() != target) throw new InvalidOperationException("The saved folder changed.");
                var (_, observed) = await BuildScopedReviewAsync(gameId, id, target, archive, RequireIdle, token).ConfigureAwait(false);
                if (!observed.MatchesReview(review.Fingerprint))
                    throw new InvalidDataException("The destination changed during restore preparation.");
                var manifest = new StagedManifest(1, operation, gameId, id, review.ArchiveSha256,
                    target, review.Fingerprint, staged.ToArray());
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
                if (bytes.Length > MaxManifestBytes) throw new InvalidDataException("Restore staging metadata exceeds its limit.");
                await using (var file = CreateStageFile("manifest.json"))
                {
                    await file.WriteAsync(bytes, token).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }
                RequireIdle();
                CheckLocalDirectory(building);
                Directory.Move(building, ready); // No replacement. Only this complete directory can be treated as published.
                published = true;
                return new(operation, review.Fingerprint, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());

                FileStream CreateStageFile(string name)
                {
                    RequireIdle();
                    CheckLocalDirectory(building);
                    string path = Path.Combine(building, name);
                    var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
                    ownedFiles.Add(path);
                    if (LocalFileProtection.RestrictToCurrentUser(path)) return stream;
                    stream.Dispose();
                    throw new IOException("Could not protect a restore staging file.");
                }

                async Task CopyVerifiedAsync(Stream source, string fileName, Review.Content expected)
                {
                    await using var targetFile = CreateStageFile(fileName);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    byte[] buffer = new byte[64 * 1024];
                    long remaining = expected.Bytes;
                    while (remaining > 0)
                    {
                        RequireIdle();
                        int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token)
                            .ConfigureAwait(false);
                        if (count == 0) throw new InvalidDataException("A staged file shrank.");
                        await targetFile.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, count);
                        remaining -= count;
                    }
                    RequireIdle();
                    if (await source.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0 ||
                        !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("A staged file differs from its reviewed bytes.");
                    targetFile.Flush(flushToDisk: true);
                    await targetFile.DisposeAsync().ConfigureAwait(false);
                    await using var saved = OpenScopedRegularFile(Path.Combine(building, fileName));
                    string savedHash = await HashBoundedExactAsync(saved, expected.Bytes, ScopedReviewBytes, RequireIdle, token)
                        .ConfigureAwait(false);
                    if (!string.Equals(savedHash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("A staged file failed its disk readback verification.");
                }
            }
            finally
            {
                if (!published)
                {
                    try
                    {
                        CheckLocalDirectory(building);
                        foreach (var path in ownedFiles)
                            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                                File.Delete(path);
                        Directory.Delete(building); // Never recursively remove unexpected entries.
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    { /* Leave unpublished .building evidence; it does not confer readiness. */ }
                }
            }
        }
        finally { _restoreGate.Release(); }
    }
}
