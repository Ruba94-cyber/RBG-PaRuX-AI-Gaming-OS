using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Mirrors PaRuX save backups to a folder the owner picks (a synced cloud folder, a NAS share or a USB drive) and brings back the
/// backups that folder has and this PC lacks. PaRuX never talks to a cloud service itself: the folder's own sync client does that.
/// Every copied archive is hashed against its manifest before it is published, nothing is ever overwritten or deleted on either
/// side, and nothing runs while Gaming is active.
/// </summary>
public sealed partial class GameSaveBackupService
{
    // One Core instance owns the configured destination from admission until its transfer unwinds.
    private readonly SemaphoreSlim _syncConfigurationGate = new(1, 1);
    private const string SyncSubfolder = "PaRuX-save-backups";
    private string SyncConfigPath => Path.Combine(Path.GetDirectoryName(_root)!, "game-save-sync.json");

    private sealed record SyncConfig(string? Folder);

    private const int MaxSyncConfigBytes = 8192; // The stored folder is at most 1024 characters, even when JSON escaped.
    private const string SyncConfigUnavailable = "PaRuX could not read the saved sync settings. Choose the folder again or explicitly turn sync off.";

    /// <summary>Report an unavailable saved configuration separately from intentionally disabled sync.</summary>
    public GameSaveSyncStatusDto SyncStatus()
    {
        try
        {
            string? folder = ReadSyncConfig();
            return new GameSaveSyncStatusDto(folder ?? string.Empty, folder is not null);
        }
        catch (InvalidDataException)
        {
            return new GameSaveSyncStatusDto(string.Empty, false) { ConfigurationUnavailable = true };
        }
    }

    private string? ReadSyncConfig()
    {
        try
        {
            string path = SyncConfigPath;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }

            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException(SyncConfigUnavailable);
            using var stream = OpenScopedRegularFile(path);
            byte[] configBytes = new byte[MaxSyncConfigBytes + 1];
            int length = stream.ReadAtLeast(configBytes, configBytes.Length, throwOnEndOfStream: false);
            if (length == configBytes.Length) throw new InvalidDataException(SyncConfigUnavailable);

            var config = JsonSerializer.Deserialize<SyncConfig>(configBytes.AsSpan(0, length));
            if (config?.Folder is not { Length: > 0 and <= 1024 } folder || !Path.IsPathFullyQualified(folder) || folder.Any(char.IsControl))
                throw new InvalidDataException(SyncConfigUnavailable);
            return folder;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            // Callers get a fixed recovery message, not parser text or a filesystem path.
            throw new InvalidDataException(SyncConfigUnavailable);
        }
    }

    /// <summary>Choose (or clear, with an empty path) the mirror folder. The folder must exist and must not overlap the managed backup directory.</summary>
    public GameSaveSyncStatusDto SetSyncFolder(string? folder)
    {
        if (_gaming()) throw new InvalidOperationException("Save backups are unavailable during Gaming.");
        if (!_syncConfigurationGate.Wait(0))
            throw new InvalidOperationException("Wait for the current save sync to finish before changing its folder.");
        try
        {
            RequireSyncIdle(CancellationToken.None);
            if (string.IsNullOrWhiteSpace(folder))
            {
                try { File.Delete(SyncConfigPath); }
                catch (DirectoryNotFoundException) { } // No config has been created here yet.
                return new GameSaveSyncStatusDto(string.Empty, false);
            }

            string full = ValidateSyncFolder(folder);
            string parent = Path.GetDirectoryName(SyncConfigPath)!;
            Directory.CreateDirectory(parent);
            string stage = Path.Combine(parent, ".parux-sync-config-" + Guid.NewGuid().ToString("N"));
            bool owned = false;
            try
            {
                using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    owned = true;
                    JsonSerializer.Serialize(output, new SyncConfig(full));
                    output.Flush(flushToDisk: true);
                }
                RequireSyncIdle(CancellationToken.None);
                File.Move(stage, SyncConfigPath, overwrite: true);
                owned = false;
            }
            finally
            {
                if (owned) DeleteOwnedSyncStaging(stage);
            }
            return new GameSaveSyncStatusDto(full, true);
        }
        finally { _syncConfigurationGate.Release(); }
    }

    private string ValidateSyncFolder(string folder)
    {
        if (folder.Length > 1024 || !Path.IsPathFullyQualified(folder) || folder.Any(char.IsControl))
            throw new InvalidDataException("Choose a fully qualified folder.");
        string full = Path.GetFullPath(folder);
        if (!Directory.Exists(full)) throw new InvalidDataException("That folder does not exist.");
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A linked folder cannot be used for save sync.");
        string root = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string candidate = full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) || root.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The sync folder must be separate from PaRuX's own backup directory.");
        return full;
    }

    /// <summary>Copy new local backups to the mirror folder and new mirror backups here. Both directions are additive and hash-checked.</summary>
    public Task<GameSaveSyncResultDto> SyncAsync(CancellationToken ct) =>
        SyncWithSessionGuardAsync(ct, gameRunning: null);

    internal async Task<GameSaveSyncResultDto> SyncWithSessionGuardAsync(CancellationToken ct, Func<bool>? gameRunning)
    {
        bool observedGame = false;
        // An observed session stops this request even if it ends before the
        // next check. Only a new explicit sync may continue.
        bool ObservedGame() => observedGame || (observedGame = gameRunning?.Invoke() == true);
        RequireSyncIdle(ct, ObservedGame);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _gamingToken());
        await _syncConfigurationGate.WaitAsync(linked.Token);
        try { return await SyncWithConfiguredFolderAsync(linked.Token, ObservedGame); }
        finally { _syncConfigurationGate.Release(); }
    }

    private async Task<GameSaveSyncResultDto> SyncWithConfiguredFolderAsync(CancellationToken ct, Func<bool> gameRunning)
    {
        RequireSyncIdle(ct, gameRunning);
        string? configured = ReadSyncConfig();
        if (configured is null) throw new InvalidDataException("Choose a sync folder first.");
        string mirror = ValidateSyncFolder(configured);
        EnsurePlainSyncDirectory(mirror);
        string target = Path.Combine(mirror, SyncSubfolder);
        if (!Directory.Exists(_root))
        {
            // Validate the existing local ancestor before making the backup
            // directory, then validate the exact new directory before any files.
            string ancestor = Path.GetDirectoryName(_root)!;
            while (!Directory.Exists(ancestor))
                ancestor = Path.GetDirectoryName(ancestor)
                    ?? throw new InvalidDataException("The managed backup directory has no readable local ancestor.");
            CheckLocalDirectory(ancestor);
            RequireSyncIdle(ct, gameRunning);
            Directory.CreateDirectory(_root);
        }
        CheckLocalDirectory(_root);
        RequireSyncIdle(ct, gameRunning);
        using var lease = await AcquireLeaseAsync(ct);
        RequireSyncIdle(ct, gameRunning);
        Directory.CreateDirectory(target);
        EnsurePlainSyncDirectory(target);
        int pushed = 0, pulled = 0, already = 0;
        bool mirrorCapacityReported = false;
        var problems = new List<string>();
        // Games whose histories forked are not merged silently: both sides' newer backups stay where they are until the owner chooses.
        void CheckInventory() => RequireSyncIdle(ct, gameRunning);
        var (localSnapshot, localOccupied) = ReadSyncInventory(_root, mirror: false, CheckInventory);
        var (mirrorSnapshot, mirrorOccupied) = ReadSyncInventory(target, mirror: true, CheckInventory);
        CheckInventory();
        (HashSet<string> held, List<string> heldLabels) = UndecidedConflicts(target, localSnapshot, mirrorSnapshot);

        // The same admission vectors govern the whole operation. A new
        // mirror file may only participate in a later explicit sync.
        foreach (GameSaveBackupDto backup in localSnapshot)
        {
            RequireSyncIdle(ct, gameRunning);
            if (held.Contains(backup.Id)) continue;
            try
            {
                SyncTransfer transfer = await TransferSyncPairAsync(backup, _root, target, allowAlreadyThere: true,
                    mirrorOccupied, MaxMirrorSlots, ct, gameRunning);
                if (transfer == SyncTransfer.Copied) pushed++;
                else if (transfer == SyncTransfer.AlreadyThere) already++;
                else if (!mirrorCapacityReported)
                {
                    problems.Add("The sync folder capacity of 200 backup records was reached.");
                    mirrorCapacityReported = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            { problems.Add("Could not copy " + Shorten(backup.Id) + " to the sync folder. Existing files were preserved; review incomplete backup pairs separately."); }
        }

        // Pull: mirror backups this PC lacks.
        var local = new HashSet<string>(localSnapshot.Select(b => b.Id), StringComparer.Ordinal);
        foreach (GameSaveBackupDto backup in mirrorSnapshot)
        {
            RequireSyncIdle(ct, gameRunning);
            string id = backup.Id;
            if (local.Contains(id) || held.Contains(id)) continue;
            if (localOccupied.Count >= MaxArchives) { problems.Add("The local capacity of 100 backups was reached."); break; }
            try
            {
                await TransferSyncPairAsync(backup, target, _root, allowAlreadyThere: false,
                    localOccupied, MaxArchives, ct, gameRunning);
                local.Add(id);
                pulled++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            { problems.Add("Could not bring " + Shorten(id) + " from the sync folder. Existing files were preserved; review incomplete backup pairs separately."); }
        }
        RequireSyncIdle(ct, gameRunning);
        return new GameSaveSyncResultDto(pushed, pulled, already, problems) { Conflicts = heldLabels };
    }

    private static string Shorten(string id) => id.Length > 8 ? id[..8] : id;

    private static void EnsurePlainSyncDirectory(string path)
    {
        // A mirror may be a user-selected NAS; retain that policy while
        // refusing reparse directories, including a redirected mirror subfolder.
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes = File.GetAttributes(current);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException("A sync directory is missing, linked or not a directory.");
        }
    }

    private static bool SyncPathOccupied(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        // A missing parent or lack of permission is not proof of an empty slot.
    }

    private enum SyncTransfer { Copied, AlreadyThere, DestinationFull }

    private async Task<SyncTransfer> TransferSyncPairAsync(GameSaveBackupDto admitted, string from, string to,
        bool allowAlreadyThere, Dictionary<string, SaveSlot> occupied, int limit, CancellationToken ct, Func<bool> gameRunning)
    {
        RequireSyncIdle(ct, gameRunning);
        const long maxArchiveBytes = MaxBytes + 16L * 1024 * 1024;
        EnsurePlainSyncDirectory(from);
        EnsurePlainSyncDirectory(to);
        string id = admitted.Id;
        string stem = "save-" + id;
        string sourceJson = Path.Combine(from, stem + ".json");
        string sourceZip = Path.Combine(from, stem + ".zip");
        string finalJson = Path.Combine(to, stem + ".json");
        string finalZip = Path.Combine(to, stem + ".zip");
        if (occupied.TryGetValue(stem, out SaveSlot known) && known.Ambiguous)
            throw new InvalidDataException("A differently cased destination backup filename is already occupied.");
        bool occupiedJson = SyncPathOccupied(finalJson), occupiedZip = SyncPathOccupied(finalZip);
        if (occupiedJson || occupiedZip)
        {
            occupied.TryAdd(stem, new(occupiedJson, occupiedZip, false));
            if (!allowAlreadyThere || !occupiedJson || !occupiedZip)
                throw new InvalidDataException("A destination backup filename is already occupied.");

            Manifest? source = ReadManifestIn(from, id);
            Manifest? destination = ReadManifestIn(to, id);
            if (source is null || destination is null || source.Backup != admitted || destination.Backup != admitted ||
                source.ImportedGameId != destination.ImportedGameId || !source.Items.SequenceEqual(destination.Items))
                throw new InvalidDataException("The destination pair does not match the local backup.");
            // AlreadyThere is presence, not integrity acceptance. Do not
            // stream or inflate existing backups on every no-op sync; use
            // explicit Verify to establish archive and per-file integrity.
            using var sourceArchive = OpenScopedRegularFile(sourceZip);
            using var destinationArchive = OpenScopedRegularFile(finalZip);
            long size = sourceArchive.Length;
            if (size <= 0 || size > maxArchiveBytes || destinationArchive.Length != size)
                throw new InvalidDataException("The destination archive size does not match the local backup.");
            RequireSyncIdle(ct, gameRunning);
            return SyncTransfer.AlreadyThere;
        }

        if (occupied.ContainsKey(stem))
            throw new InvalidDataException("A destination backup filename changed during sync.");
        if (occupied.Count >= limit) return SyncTransfer.DestinationFull;

        // Random, create-new, same-volume staging names do not match the
        // canonical save-* listing. Verify the exact staged pair first.
        string stage = Path.Combine(to, ".parux-save-sync-" + Guid.NewGuid().ToString("N"));
        string stagedJson = stage + ".json", stagedZip = stage + ".zip";
        bool ownsJson = false, ownsZip = false;
        try
        {
            RequireSyncIdle(ct, gameRunning);
            await using (var output = new FileStream(stagedJson, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                ownsJson = true;
                await CopyBoundedSyncFileAsync(sourceJson, output, MaxManifestBytes, ct, gameRunning);
            }
            Manifest? manifest;
            await using (var input = OpenScopedRegularFile(stagedJson))
                manifest = ValidateManifest(await JsonSerializer.DeserializeAsync<Manifest>(input, cancellationToken: ct), id);
            if (manifest is null || manifest.Backup != admitted)
                throw new InvalidDataException("The staged manifest no longer matches the admitted backup.");

            EnsurePlainSyncDirectory(to);
            RequireSyncIdle(ct, gameRunning);
            await using (var output = new FileStream(stagedZip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                ownsZip = true;
                await CopyBoundedSyncFileAsync(sourceZip, output, maxArchiveBytes, ct, gameRunning);
            }
            var verdict = await VerifyManifestAsync(id, manifest, ct, gameRunning,
                scopedArchiveLimit: maxArchiveBytes, archivePath: stagedZip);
            RequireSyncIdle(ct, gameRunning);
            if (!verdict.Valid) throw new InvalidDataException("The staged backup was not verified.");

            EnsurePlainSyncDirectory(to);
            if (SyncPathOccupied(finalJson) || SyncPathOccupied(finalZip))
            {
                occupied.TryAdd(stem, default);
                throw new InvalidDataException("A destination backup filename became occupied.");
            }

            RequireSyncIdle(ct, gameRunning);
            File.Move(stagedZip, finalZip, overwrite: false);
            ownsZip = false;
            occupied.TryAdd(stem, new(Manifest: false, Archive: true, Ambiguous: false));
            // A manifest is the completion marker. If publication fails or
            // stops here, leave even our archive untouched; it may already
            // be observed by a sync client. Never retract a canonical name.
            RequireSyncIdle(ct, gameRunning);
            File.Move(stagedJson, finalJson, overwrite: false);
            ownsJson = false;
            return SyncTransfer.Copied;
        }
        finally
        {
            if (ownsJson) DeleteOwnedSyncStaging(stagedJson);
            if (ownsZip) DeleteOwnedSyncStaging(stagedZip);
        }
    }

    private void RequireSyncIdle(CancellationToken ct, Func<bool>? gameRunning = null)
    {
        ct.ThrowIfCancellationRequested();
        if (_gaming() || gameRunning?.Invoke() == true)
            throw new InvalidOperationException("Gaming or an active game stopped the sync. Previously copied backups remain.");
    }

    private async Task CopyBoundedSyncFileAsync(string path, FileStream output, long cap, CancellationToken ct, Func<bool> gameRunning)
    {
        await using var input = OpenScopedRegularFile(path);
        long expected = input.Length;
        if (expected <= 0 || expected > cap)
            throw new InvalidDataException("A sync input has an invalid size.");
        byte[] buffer = new byte[65536];
        long remaining = expected;
        while (remaining > 0)
        {
            RequireSyncIdle(ct, gameRunning);
            int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read == 0) throw new InvalidDataException("A sync input shrank during copy.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
        if (input.Length != expected || await input.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
            throw new InvalidDataException("A sync input grew during copy.");
    }

    private static void DeleteOwnedSyncStaging(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
