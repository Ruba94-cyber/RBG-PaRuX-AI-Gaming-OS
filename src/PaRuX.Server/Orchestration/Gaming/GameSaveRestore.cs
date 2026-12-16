using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// User-initiated, confirmed restore of a PaRuX-owned save backup. Order of operations:
/// verify the archive (SHA-256 of the archive and of every file) -> dry-run plan -> automatic
/// pre-restore backup of the target -> extract to a staging folder inside the target (same volume),
/// re-hashing while writing -> move into place -> re-hash the result. Any name that could escape the
/// target (rooted, drive/stream colon, backslash, dot segments, trailing dot/space, links) is refused.
/// Disabled while Gaming is active. Never deletes files that are not in the backup.
/// </summary>
public sealed partial class GameSaveBackupService
{
    private readonly SemaphoreSlim _restoreGate = new(1, 1);

    /// <summary>True when <paramref name="name"/> is a plain forward-slash relative path that resolves strictly inside <paramref name="targetFull"/>.</summary>
    internal static bool TryResolveInside(string targetFull, string name, out string full)
    {
        full = string.Empty;
        if (string.IsNullOrEmpty(name) || name.Length > 512 || name.Any(char.IsControl) ||
            name.Contains('\\') || name.Contains(':') || name.Contains('*') || name.Contains('?') ||
            name.Contains('"') || name.Contains('<') || name.Contains('>') || name.Contains('|') ||
            Path.IsPathRooted(name))
            return false;
        foreach (string part in name.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')) return false;
        }
        try
        {
            string prefix = targetFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(prefix, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            full = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private string ValidateRestoreTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target) || target.Length > 1024 || target.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(target))
            throw new InvalidDataException("Choose a fully qualified save folder.");
        string full = Path.GetFullPath(target);
        string prefix = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string targetPrefix = full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (full.Equals(_root, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            _root.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A restore target must not be or contain the managed backup directory.");
        CheckLocalDirectory(full);
        return full;
    }

    internal bool IsGamingForSaveFolderSelection() => _gaming();

    internal string ValidateEmulatorSaveFolder(string? folder)
    {
        string normalized = Path.TrimEndingDirectorySeparator(ValidateRestoreTarget(folder));
        if (string.Equals(normalized, Path.GetPathRoot(normalized), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose the specific emulator save folder, not a drive root.");
        return normalized;
    }

    private sealed record RestoreReview(string Target, Manifest Manifest,
        IReadOnlyDictionary<string, RestoreDestination> Destinations);

    private sealed record RestoreDestination(string Name, long Bytes, string Sha256);

    internal static bool IsRestoreReviewFingerprint(string? fingerprint) =>
        fingerprint is { Length: 64 } && fingerprint.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Dry run. Verifies the backup and plans changes from the same manifest snapshot. Writes nothing.</summary>
    public async Task<GameSaveRestorePlanDto> PlanRestoreAsync(string id, string targetFolder, CancellationToken ct)
    {
        var (plan, _) = await ReviewRestoreAsync(id, targetFolder, null, ct);
        return plan;
    }

    private async Task<(GameSaveRestorePlanDto Plan, RestoreReview? Review)> ReviewRestoreAsync(string id,
        string targetFolder, Func<bool>? gameRunning, CancellationToken ct)
    {
        (GameSaveRestorePlanDto, RestoreReview?) Refuse(string message) => (new(id, false, message, []), null);
        bool Active() => _gaming() || gameRunning?.Invoke() == true;
        void RequireIdle()
        {
            ct.ThrowIfCancellationRequested();
            if (Active()) throw new OperationCanceledException("An active game interrupted the restore review.");
        }
        try
        {
            RequireIdle();
            string target = Path.TrimEndingDirectorySeparator(ValidateRestoreTarget(targetFolder));
            if (!ValidId(id) || !Directory.Exists(_root))
                return Refuse("Backup or manifest is missing or unreadable.");
            CheckLocalDirectory(_root);
            Manifest? manifest = await ReadScopedReviewManifestAsync(id, ct);
            if (manifest is null) return Refuse("Backup or manifest is missing or unreadable.");
            var verification = await VerifyManifestAsync(id, manifest, ct, gameRunning);
            if (!verification.Valid) return Refuse("Backup does not verify: " + verification.Message);
            var (items, destinations) = await BuildRestorePlanAsync(target, manifest, RequireIdle, ct);
            RequireIdle();
            ValidateRestoreTarget(target);
            int changes = items.Count(i => i.Action != "unchanged");
            // Domain separate generic review from the same-game scoped preparation fingerprint.
            string fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { Kind = "generic-restore-review-v1", Id = id, Target = target, manifest.Backup.ArchiveSha256,
                    Items = items, Observed = destinations.Values.OrderBy(d => d.Name, StringComparer.Ordinal) }))).ToLowerInvariant();
            var plan = new GameSaveRestorePlanDto(id, true, changes == 0 ? "The target already matches this backup." :
                changes + " file(s) would be written; a backup of the target is made first.", items)
                { ReviewedFingerprint = fingerprint };
            return (plan, new(target, manifest, destinations));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Refuse("Restore is unavailable during Gaming or an active game. No save file was written.");
        }
        catch (InvalidDataException ex)
        {
            return Refuse(ex.Message + " Nothing was changed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refuse("The backup or destination could not be verified safely; nothing was changed.");
        }
    }

    internal async Task<GameSaveRestorePlanDto?> PlanScopedEmulatorRestoreAsync(string gameId, string id,
        string reviewedSha, string admittedFolder, Func<bool> gameRunning, CancellationToken ct)
    {
        if (!ValidId(gameId) || !ValidId(id) || reviewedSha is not { Length: 64 } || !reviewedSha.All(Uri.IsHexDigit))
            throw new ArgumentException("Invalid game, archive, or archive checksum.");
        void RequireIdle()
        {
            ct.ThrowIfCancellationRequested();
            if (_gaming() || gameRunning())
                throw new InvalidOperationException("Exit Gaming and close the game before previewing a restore.");
        }
        RequireIdle();
        if (!Directory.Exists(_root)) return null;
        CheckLocalDirectory(_root);
        Manifest? selected = await ReadScopedReviewManifestAsync(id, ct);
        RequireIdle();
        if (selected is null || !string.Equals(selected.ImportedGameId, gameId, StringComparison.Ordinal))
            return null;
        if (!string.Equals(selected.Backup.ArchiveSha256, reviewedSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The archive checksum has changed. Review the backup list again.");
        // Keep one receipt snapshot for identity, verification, and planning.
        if (selected.Items.Count > ScopedReviewFiles || selected.Backup.Bytes > ScopedReviewBytes)
            return new(id, false, "This archive exceeds the scoped review limit. Nothing was changed.", []);
        var verdict = await VerifyManifestAsync(id, selected, ct, gameRunning, ScopedReviewZipBytes);
        RequireIdle();
        if (!verdict.Valid)
            return new(id, false, "The same-game archive could not be verified within the preview limit; nothing was changed.", []);
        string target = ValidateEmulatorSaveFolder(admittedFolder);
        try
        {
            var (plan, _) = await BuildScopedReviewAsync(gameId, id, target, selected, RequireIdle, ct);
            RequireIdle();
            ValidateEmulatorSaveFolder(target);
            return plan;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(id, false, "The destination changed, is unsafe, or exceeds the scoped read limit; nothing was changed.", []);
        }
    }

    internal const long ScopedReviewBytes = 64L * 1024 * 1024;
    private const long ScopedReviewZipBytes = ScopedReviewBytes + 1024 * 1024;
    internal const int ScopedReviewFiles = 128;

    private static async Task<(GameSaveRestorePlanDto Preview, ScopedEmulatorRestoreReviewedPlan Reviewed)> BuildScopedReviewAsync(string gameId, string id, string target,
        Manifest manifest, Action requireIdle, CancellationToken ct)
    {
        var changes = new List<ScopedEmulatorRestoreReviewedPlan.FileChange>();
        var items = new List<GameSaveRestoreItemDto>();
        var remaining = ScopedReviewBytes;
        foreach (Item item in manifest.Items.OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            requireIdle();
            if (!TryResolveInside(target, item.Name, out var destination) ||
                item.Name.Split('/').Any(IsDeviceName))
                throw new InvalidDataException("Unsafe destination name.");
            ScopedEmulatorRestoreReviewedPlan.Content? before = null;
            if (GetScopedDestinationLength(target, destination) is { } length)
            {
                if (length > remaining) throw new InvalidDataException("Scoped destination limit exceeded.");
                DateTime lastWrite = File.GetLastWriteTimeUtc(destination);
                await using var file = OpenScopedRegularFile(destination);
                string digest = await HashBoundedExactAsync(file, length, remaining, requireIdle, ct);
                if (GetScopedDestinationLength(target, destination) != length ||
                    File.GetLastWriteTimeUtc(destination) != lastWrite)
                    throw new InvalidDataException("Destination changed while hashing.");
                remaining -= length;
                before = new(length, digest);
            }
            var after = new ScopedEmulatorRestoreReviewedPlan.Content(item.Bytes, item.Sha256);
            changes.Add(new(item.Name, before, after));
            string action = before is null ? "create" : before.Bytes == after.Bytes &&
                string.Equals(before.Sha256, after.Sha256, StringComparison.OrdinalIgnoreCase) ? "unchanged" : "overwrite";
            items.Add(new(item.Name, item.Bytes, action));
        }
        var reviewed = ScopedEmulatorRestoreReviewedPlan.Build(gameId, id, manifest.Backup.ArchiveSha256, target, changes);
        int count = items.Count(i => i.Action != "unchanged");
        return (new(id, true, count == 0 ? "The target already matches this backup."
            : count + " file(s) would be written in a restore. Preview only; nothing was changed.", items)
            { ReviewedFingerprint = reviewed.Fingerprint }, reviewed);
    }

    private static bool IsDeviceName(string part)
    {
        string stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
             stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    private static long? GetScopedDestinationLength(string target, string destination)
    {
        var components = Path.GetRelativePath(target, destination).Split(Path.DirectorySeparatorChar);
        string current = target;
        for (int i = 0; i < components.Length; i++)
        {
            current = Path.Combine(current, components[i]);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            bool last = i == components.Length - 1;
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                ((attributes & FileAttributes.Directory) == 0) != last)
                throw new InvalidDataException("The scoped destination is not a plain file path.");
        }
        if (OperatingSystem.IsLinux()) LinuxRequireRegular(-100, destination, 0x100);
        return new FileInfo(destination).Length;
    }

    private static FileStream OpenScopedRegularFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Only plain scoped files are supported.");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new InvalidDataException("The scoped reader cannot verify regular files on this platform.");
        LinuxRequireRegular(-100, path, 0x100); // AT_FDCWD, AT_SYMLINK_NOFOLLOW
        try
        {
            int fd = LinuxOpen(path, 0x800 | 0x20000 | 0x80000); // NONBLOCK, NOFOLLOW, CLOEXEC (x64/arm64)
            if (fd < 0) throw new IOException("The scoped file could not be opened safely.");
            var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            try
            {
                LinuxRequireRegular(fd, string.Empty, 0x1000); // AT_EMPTY_PATH: verify the opened inode.
                return new FileStream(handle, FileAccess.Read, 64 * 1024, isAsync: false);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        catch (EntryPointNotFoundException)
        {
            throw new InvalidDataException("Regular-file verification is unavailable.");
        }
    }

    // Linux UAPI statx has a fixed 256-byte layout; statx mask and mode are
    // read at the offsets from <linux/stat.h>. Nothing reads unchecked bytes.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int LinuxOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags, uint mask, out LinuxFileStat stat);

    private static void LinuxRequireRegular(int fd, string pathname, int flags)
    {
        try
        {
            if (LinuxStat(fd, pathname, flags, 1, out var stat) != 0 ||
                (stat.Mask & 1) == 0 || (stat.Mode & 0xf000) != 0x8000)
                throw new InvalidDataException("Only verified regular local scoped files are supported.");
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            throw new InvalidDataException("Regular-file verification is unavailable.", ex);
        }
    }

    internal static async Task<string> HashBoundedExactAsync(Stream stream, long expected, long budget,
        Action requireIdle, CancellationToken ct)
    {
        if (expected < 0 || expected > budget || stream.Length != expected)
            throw new InvalidDataException("The measured byte count is out of bounds.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = expected;
        while (remaining > 0)
        {
            requireIdle();
            int count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct);
            if (count == 0) throw new InvalidDataException("The measured file shrank.");
            hash.AppendData(buffer, 0, count);
            remaining -= count;
        }
        requireIdle();
        // Probe for EOF without hashing or permitting one byte beyond the approved bound.
        if (stream.Length != expected || await stream.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
            throw new InvalidDataException("The measured file grew.");
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static async Task<(List<GameSaveRestoreItemDto> Items, Dictionary<string, RestoreDestination> Destinations)>
        BuildRestorePlanAsync(string target, Manifest manifest, Action requireIdle, CancellationToken ct)
    {
        var items = new List<GameSaveRestoreItemDto>();
        var destinations = new Dictionary<string, RestoreDestination>(StringComparer.Ordinal);
        long remaining = MaxBytes;
        foreach (Item item in manifest.Items.OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            requireIdle();
            if (!TryResolveInside(target, item.Name, out string dest) || item.Name.Split('/').Any(IsDeviceName))
                throw new InvalidDataException("The backup contains an unsafe destination name.");
            if (FirstLinkBelow(target, dest) is not null)
                throw new InvalidDataException("A linked folder or file lies inside the target.");
            if (HasDestinationTypeConflict(target, dest))
                throw new InvalidDataException("A restore path is occupied by a different file or folder type.");
            string action = "create";
            if (GetScopedDestinationLength(target, dest) is { } length)
            {
                if (length > remaining) throw new InvalidDataException("Destination review limit exceeded.");
                await using var file = OpenScopedRegularFile(dest);
                string sha = await HashBoundedExactAsync(file, length, remaining, requireIdle, ct);
                remaining -= length;
                destinations.Add(item.Name, new(item.Name, length, sha));
                action = length == item.Bytes && sha.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? "unchanged" : "overwrite";
            }
            items.Add(new(item.Name, item.Bytes, action));
        }
        return (items, destinations);
    }

    private static bool HasDestinationTypeConflict(string target, string dest)
    {
        if (Directory.Exists(dest)) return true;
        for (string? parent = Path.GetDirectoryName(dest); parent is not null && parent.Length > target.Length;
            parent = Path.GetDirectoryName(parent))
        {
            if (File.Exists(parent)) return true;
        }
        return false;
    }

    /// <summary>The first existing link (reparse point) at or below <paramref name="target"/> on the way to <paramref name="dest"/>, or null.</summary>
    private static string? FirstLinkBelow(string target, string dest)
    {
        for (string? current = dest; current is not null &&
             current.Length > target.Length; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return current;
        }
        return null;
    }

    public Task<GameSaveRestoreResultDto> RestoreAsync(string id, GameSaveRestoreRequest request, CancellationToken ct) =>
        RestoreAsync(id, request, ct, gameRunning: null);

    internal Task<GameSaveRestoreResultDto> ApplyReviewedRestoreAsync(string id, GameSaveRestoreRequest request,
        CancellationToken ct, Func<bool> gameRunning)
    {
        ct.ThrowIfCancellationRequested();
        if (!request.Confirm || !IsRestoreReviewFingerprint(request.ReviewedFingerprint))
            return Task.FromResult(new GameSaveRestoreResultDto(id, false,
                "Review the current backup and destination before confirming the restore. Nothing was changed.", 0, null));
        return RestoreAsync(id, request, ct, gameRunning);
    }

    internal async Task<GameSaveRestoreResultDto> RestoreAsync(string id, GameSaveRestoreRequest request,
        CancellationToken ct, Func<bool>? gameRunning)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool ActiveGame() => _gaming() || gameRunning?.Invoke() == true;
        GameSaveRestoreResultDto Busy() => new(id, false,
            "Exit Gaming and close the game before restoring saves. No save file was written.", 0, null);
        if (ActiveGame()) return Busy();
        if (!request.Confirm) return new(id, false, "Restore needs explicit confirmation; nothing was changed.", 0, null);
        await _restoreGate.WaitAsync(ct);
        try
        {
            if (ActiveGame()) return Busy();
            var (plan, review) = await ReviewRestoreAsync(id, request.TargetFolder, gameRunning, ct);
            if (review is null) return new(id, false, plan.Message, 0, null);
            if (request.ReviewedFingerprint is { } expected &&
                !string.Equals(expected, plan.ReviewedFingerprint, StringComparison.Ordinal))
                return new(id, false, "The backup or destination changed since preview. Review it again; nothing was changed.", 0, null);
            string target = review.Target;
            Manifest manifest = review.Manifest;
            var changed = plan.Items.Where(i => i.Action is "create" or "overwrite")
                .ToDictionary(i => i.Name, i => i.Action == "overwrite", StringComparer.Ordinal);
            if (changed.Count == 0) return new(id, true, plan.Message, 0, null);

            if (ActiveGame()) return Busy();

            // Safety copy of what is there now. Without it nothing is overwritten.
            string? preId = null;
            Dictionary<string, Item>? protectedItems = null;
            try
            {
                var pre = await CreateCoreAsync(new GameSaveBackupRequest(target,
                    ("Pre-restore " + manifest.Backup.Label).Length > 100 ? ("Pre-restore " + manifest.Backup.Label)[..100]
                        : "Pre-restore " + manifest.Backup.Label), ct, gameRunning, importedGameId: null);
                preId = pre.Id;
                if (changed.ContainsValue(true) && ReadManifest(pre.Id) is { } snapshot &&
                    snapshot.Backup.ArchiveSha256.Equals(pre.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                    protectedItems = snapshot.Items.ToDictionary(item => item.Name, StringComparer.Ordinal);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new(id, false, "Gaming or an active game interrupted the safety backup. No save file was written.", 0, null);
            }
            catch (InvalidOperationException) when (ActiveGame())
            {
                return Busy();
            }
            catch (InvalidDataException ex) when (ex.Message == NoFilesMessage) { /* empty target: nothing to protect */ }
            catch (InvalidDataException ex)
            {
                return new(id, false, "The current files could not be backed up first (" + ex.Message + "); nothing was changed.", 0, null);
            }

            if (changed.Any(pair => pair.Value && protectedItems?.ContainsKey(pair.Key) != true))
                return new(id, false, "The safety backup did not include every file that would be replaced. No save file was written.", 0, preId);
            if (request.ReviewedFingerprint is not null && changed.Any(pair => pair.Value &&
                (!review.Destinations.TryGetValue(pair.Key, out var observed) ||
                 protectedItems![pair.Key].Bytes != observed.Bytes ||
                 !protectedItems[pair.Key].Sha256.Equals(observed.Sha256, StringComparison.OrdinalIgnoreCase))))
                return new(id, false, "A reviewed save changed before the safety copy. Review it again; no save file was written.", 0, preId);

            string staging = Path.Combine(target, ".parux-restore-" + Guid.NewGuid().ToString("N"));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _gamingToken());
            int written = 0;
            GameSaveRestoreResultDto Stopped(string message)
            {
                if (written == 0)
                    return new(id, false, message + " No save file was written.", 0, preId);
                string backupNotice = preId is null
                    ? "No pre-restore backup was needed for the original empty folder."
                    : "The pre-restore backup preserves the earlier files.";
                return new(id, false, message + " Partial restore: " + written + " file(s) were written. "
                    + backupNotice + " No automatic rollback was performed.", written, preId);
            }
            void RequireRestoreIdle()
            {
                linked.Token.ThrowIfCancellationRequested();
                if (ActiveGame()) throw new OperationCanceledException("A game session started during restore.");
            }

            try
            {
                RequireRestoreIdle();
                string zipPath = Path.Combine(_root, "save-" + id + ".zip");
                Directory.CreateDirectory(staging);
                var staged = new List<(string Staged, string Dest, Item Item, bool Overwrite)>();
                await using (var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true))
                {
                    foreach (Item item in manifest.Items.Where(i => changed.ContainsKey(i.Name)))
                    {
                        RequireRestoreIdle();
                        ZipArchiveEntry? entry = zip.GetEntry(item.Name);
                        if (entry is null || entry.Length != item.Bytes || !TryResolveInside(target, item.Name, out string dest))
                            return new(id, false, "The archive does not match its manifest; nothing was changed.", 0, preId);
                        string temp = Path.Combine(staging, staged.Count.ToString("D4") + ".tmp");
                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        await using (var input = entry.Open())
                        await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
                        {
                            byte[] buffer = new byte[64 * 1024];
                            long total = 0;
                            int read;
                            while ((read = await input.ReadAsync(buffer.AsMemory(), linked.Token)) != 0)
                            {
                                RequireRestoreIdle();
                                total += read;
                                if (total > item.Bytes) return new(id, false, "A file exceeds its recorded size; nothing was changed.", 0, preId);
                                hash.AppendData(buffer, 0, read);
                                await output.WriteAsync(buffer.AsMemory(0, read), linked.Token);
                            }
                            if (total != item.Bytes) return new(id, false, "A file is shorter than recorded; nothing was changed.", 0, preId);
                        }
                        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                            return new(id, false, "A file failed the SHA-256 check; nothing was changed.", 0, preId);
                        staged.Add((temp, dest, item, changed[item.Name]));
                    }
                }

                foreach (var (stagedPath, dest, item, overwrite) in staged)
                {
                    RequireRestoreIdle();
                    string? dir = Path.GetDirectoryName(dest);
                    if (FirstLinkBelow(target, dest) is not null)
                        return Stopped("A link appeared inside the target; restore stopped.");
                    if (HasDestinationTypeConflict(target, dest))
                        return Stopped("A file or folder appeared at an incompatible restore path.");
                    if (overwrite)
                    {
                        Item protectedItem = protectedItems![item.Name];
                        if (GetScopedDestinationLength(target, dest) != protectedItem.Bytes)
                            return Stopped("A save changed after the safety backup; restore stopped.");
                        string currentDigest;
                        await using (var current = OpenScopedRegularFile(dest))
                            currentDigest = await HashBoundedExactAsync(current, protectedItem.Bytes,
                                protectedItem.Bytes, RequireRestoreIdle, linked.Token);
                        RequireRestoreIdle();
                        if (!currentDigest.Equals(protectedItem.Sha256, StringComparison.OrdinalIgnoreCase) ||
                            GetScopedDestinationLength(target, dest) != protectedItem.Bytes)
                            return Stopped("A save changed after the safety backup; restore stopped.");
                    }
                    else
                    {
                        Directory.CreateDirectory(dir!);
                    }
                    // A planned create never authorizes replacing a new save.
                    // An overwrite's final validation is not a filesystem CAS;
                    // a writer can still race it, so close the game and sync first.
                    RequireRestoreIdle();
                    File.Move(stagedPath, dest, overwrite);
                    written++;
                    RequireRestoreIdle();
                    // A writer may have replaced the destination after the move.
                    // Check observed ancestry and size before opening it, and cap
                    // the read to the exact admitted payload.
                    CheckLocalDirectory(target);
                    if (GetScopedDestinationLength(target, dest) != item.Bytes)
                        return Stopped("A restored member changed before its post-restore SHA-256 check.");
                    string restoredDigest;
                    await using (var restored = OpenScopedRegularFile(dest))
                        restoredDigest = await HashBoundedExactAsync(restored, item.Bytes,
                            item.Bytes, RequireRestoreIdle, linked.Token);
                    RequireRestoreIdle();
                    CheckLocalDirectory(target);
                    if (GetScopedDestinationLength(target, dest) != item.Bytes ||
                        !string.Equals(restoredDigest, item.Sha256, StringComparison.OrdinalIgnoreCase))
                        return Stopped("A restored file failed its post-restore SHA-256 check.");
                }
                // Files reviewed as unchanged were intentionally not written. Their earlier
                // digest does not prove they still match after the other files were restored.
                foreach (Item item in manifest.Items.Where(i => !changed.ContainsKey(i.Name)))
                {
                    RequireRestoreIdle();
                    if (!TryResolveInside(target, item.Name, out string dest) ||
                        FirstLinkBelow(target, dest) is not null ||
                        GetScopedDestinationLength(target, dest) != item.Bytes)
                        return Stopped("A save previously marked unchanged no longer matches the backup.");
                    string currentDigest;
                    await using (var current = OpenScopedRegularFile(dest))
                        currentDigest = await HashBoundedExactAsync(current, item.Bytes,
                            item.Bytes, RequireRestoreIdle, linked.Token);
                    RequireRestoreIdle();
                    if (!currentDigest.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                        return Stopped("A save previously marked unchanged no longer matches the backup.");
                }
                return new(id, true, written + " file(s) restored and verified.", written, preId);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Stopped("Gaming or an active game interrupted the restore.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return Stopped("The restore could not be completed.");
            }
            finally
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        finally { _restoreGate.Release(); }
    }
}
