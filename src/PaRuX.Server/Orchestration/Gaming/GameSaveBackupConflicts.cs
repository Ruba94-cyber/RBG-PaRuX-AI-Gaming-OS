using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Divergence between this PC's save backups and the mirror folder. Backups are immutable archives with unique ids, so a game has
/// diverged when BOTH sides hold newer backups the other lacks (two devices played on without syncing). Plain sync would merge
/// both histories silently; instead the game is held back, the owner sees the metadata side by side and chooses.
/// Nothing is ever deleted: every choice keeps every backup on both sides, and the choice only decides which one is marked current.
/// </summary>
public sealed partial class GameSaveBackupService
{
    private const string ConflictRevisionPrefix = "v2-";
    private readonly object _saveConflictDecisionGate = new();

    internal sealed class StaleSaveConflictException() : InvalidOperationException(
        "The save conflict changed or has not been reviewed. Refresh it and choose again.");

    private string DecisionsPath => Path.Combine(Path.GetDirectoryName(_root)!, "game-save-sync-decisions.json");

    private sealed record StoredDecision(string Label, string Choice, string? PreferredId, string Fingerprint, DateTime DecidedUtc);

    /// <summary>One game's raw comparison, before decisions are applied.</summary>
    internal sealed record Divergence(
        string Label, IReadOnlyList<GameSaveBackupDto> LocalOnly, IReadOnlyList<GameSaveBackupDto> MirrorOnly,
        int CommonCount, string Fingerprint);

    private static string Key(string? label) => (label ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>Pure comparison. A game diverged when each side has a backup newer than the last one both share.</summary>
    internal static IReadOnlyList<Divergence> Detect(IReadOnlyList<GameSaveBackupDto> local, IReadOnlyList<GameSaveBackupDto> mirror)
    {
        var result = new List<Divergence>();
        var mirrorIds = mirror.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var localIds = local.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        foreach (IGrouping<string, GameSaveBackupDto> group in local.Concat(mirror.Where(m => !localIds.Contains(m.Id))).GroupBy(b => Key(b.Label)))
        {
            List<GameSaveBackupDto> all = group.ToList();
            List<GameSaveBackupDto> common = all.Where(b => localIds.Contains(b.Id) && mirrorIds.Contains(b.Id)).ToList();
            List<GameSaveBackupDto> localOnly = all.Where(b => localIds.Contains(b.Id) && !mirrorIds.Contains(b.Id)).OrderByDescending(b => b.CreatedUtc).ThenBy(b => b.Id, StringComparer.Ordinal).ToList();
            List<GameSaveBackupDto> mirrorOnly = all.Where(b => mirrorIds.Contains(b.Id) && !localIds.Contains(b.Id)).OrderByDescending(b => b.CreatedUtc).ThenBy(b => b.Id, StringComparer.Ordinal).ToList();
            if (localOnly.Count == 0 || mirrorOnly.Count == 0) continue;
            DateTime baseline = common.Count == 0 ? DateTime.MinValue : common.Max(b => b.CreatedUtc);
            if (localOnly[0].CreatedUtc <= baseline || mirrorOnly[0].CreatedUtc <= baseline) continue;   // old stragglers, not a fork
            // Both bounded inventories contribute: bind decisions to the shown
            // candidates and to the shared baseline that makes this a fork.
            var localEntries = local.Where(b => Key(b.Label) == group.Key).OrderBy(b => b.Id, StringComparer.Ordinal);
            var mirrorEntries = mirror.Where(b => Key(b.Label) == group.Key).OrderBy(b => b.Id, StringComparer.Ordinal);
            string fingerprint = Digest(new { group.Key, Local = localEntries, Mirror = mirrorEntries });
            result.Add(new Divergence(localOnly[0].Label, localOnly, mirrorOnly, common.Count, fingerprint));
        }
        return result;
    }

    private static bool SameManifest(Manifest left, Manifest right) =>
        left.Version == right.Version && left.Backup == right.Backup &&
        left.ImportedGameId == right.ImportedGameId && left.Items.SequenceEqual(right.Items);

    private sealed record SyncHistoryComparison(
        IReadOnlyList<Divergence> Forks, Dictionary<string, string> IdentityHeldLabels);

    private static SyncHistoryComparison CompareHistories(IReadOnlyList<Manifest> local, IReadOnlyList<Manifest> mirror)
    {
        var mirrorById = mirror.ToDictionary(m => m.Backup.Id, StringComparer.Ordinal);
        var held = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Manifest left in local)
        {
            if (!mirrorById.TryGetValue(left.Backup.Id, out Manifest? right) || SameManifest(left, right))
                continue;
            // A shared ID with different completion metadata is not a common
            // ancestor. Neither of the labels can authorize a history merge.
            held.TryAdd(Key(left.Backup.Label), left.Backup.Label);
            held.TryAdd(Key(right.Backup.Label), right.Backup.Label);
        }

        IEnumerable<GameSaveBackupDto> Eligible(IReadOnlyList<Manifest> entries) =>
            entries.Select(m => m.Backup).Where(b => !held.ContainsKey(Key(b.Label)));
        return new(Detect(Eligible(local).ToArray(), Eligible(mirror).ToArray()), held);
    }

    private static string Digest<T>(T payload) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload))).ToLowerInvariant();

    // Bind to the configured folder too. Earlier ID-only choices remain visible
    // in history but cannot release a current hold without a fresh review.
    private static string ReviewRevision(string target, Divergence divergence) =>
        ConflictRevisionPrefix + Digest(new { Target = Path.TrimEndingDirectorySeparator(target), divergence.Fingerprint });

    private const int MaxMirrorSlots = MaxArchives * 2;

    private readonly record struct SaveSlot(bool Manifest, bool Archive, bool Ambiguous);

    private static Dictionary<string, SaveSlot> ReadSaveSlots(string folder, int limit, string overLimit,
        Action? check = null)
    {
        var slots = new Dictionary<string, SaveSlot>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive
        };
        foreach (string path in Directory.EnumerateFileSystemEntries(folder, "save-*", options))
        {
            check?.Invoke();
            string extension = Path.GetExtension(path);
            bool manifest = extension.Equals(".json", StringComparison.OrdinalIgnoreCase);
            if (!manifest && !extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            string stem = Path.GetFileNameWithoutExtension(path);
            if (!stem.StartsWith("save-", StringComparison.OrdinalIgnoreCase)) continue;

            slots.TryGetValue(stem, out SaveSlot existing);
            // Completion metadata and its archive share one slot. An incomplete
            // archive still occupies the name. A case variant reserves that same
            // logical slot without becoming a selectable canonical record.
            bool canonicalName = stem.StartsWith("save-", StringComparison.Ordinal)
                && stem == stem.ToLowerInvariant() && extension == (manifest ? ".json" : ".zip");
            bool ambiguous = existing.Ambiguous || !canonicalName || (manifest ? existing.Manifest : existing.Archive);
            slots[stem] = new(existing.Manifest || manifest, existing.Archive || !manifest, ambiguous);
            if (slots.Count > limit) throw new InvalidDataException(overLimit);
        }
        return slots;
    }

    private (IReadOnlyList<Manifest> Manifests, Dictionary<string, SaveSlot> Occupied) ReadSyncInventory(
        string folder, bool mirror, Action? check = null, bool allowMissingMirror = false)
    {
        if (mirror)
        {
            // A new mirror subfolder is empty, but an unavailable parent or
            // an unreadable directory is not an empty inventory.
            try { EnsurePlainSyncDirectory(folder); }
            catch (Exception ex) when (allowMissingMirror && ex is (FileNotFoundException or DirectoryNotFoundException))
            {
                EnsurePlainSyncDirectory(Path.GetDirectoryName(folder)!);
                return (Array.Empty<Manifest>(), new(StringComparer.OrdinalIgnoreCase));
            }
        }
        else CheckLocalDirectory(folder);

        var slots = ReadSaveSlots(folder, mirror ? MaxMirrorSlots : MaxArchives, mirror
            ? "The sync folder has more than 200 backup records. Review its backups before syncing."
            : "This PC has more than 100 backup records. Review its backups before syncing.", check);
        var list = new List<Manifest>();
        foreach ((string stem, SaveSlot slot) in slots)
        {
            check?.Invoke();
            if (slot.Ambiguous || !slot.Manifest || !slot.Archive || stem.Length != 37) continue;
            string id = stem[5..];
            Manifest? manifest = ReadManifestIn(folder, id);
            if (manifest is not null && File.Exists(Path.Combine(folder, stem + ".zip")))
                list.Add(manifest);
        }
        return (list.OrderByDescending(x => x.Backup.CreatedUtc).ToArray(), slots);
    }

    private string? MirrorTarget()
    {
        string? configured = ReadSyncConfig();
        return configured is null ? null : Path.Combine(ValidateSyncFolder(configured), SyncSubfolder);
    }

    private const int MaxDecisionFileBytes = 1024 * 1024;
    private const string DecisionHistoryUnavailable =
        "Saved conflict choices could not be read safely. Existing choices and backups were preserved. Restore a readable copy before retrying.";

    private List<StoredDecision> ReadDecisions()
    {
        try
        {
            string path = DecisionsPath;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            { return []; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidOperationException(DecisionHistoryUnavailable);

            using var input = OpenScopedRegularFile(path);
            long length = input.Length;
            if (length is <= 0 or > MaxDecisionFileBytes)
                throw new InvalidOperationException(DecisionHistoryUnavailable);
            byte[] bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidOperationException(DecisionHistoryUnavailable);

            ReadOnlySpan<byte> data = bytes;
            if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) data = data[3..];
            var decisions = JsonSerializer.Deserialize<List<StoredDecision>>(data);
            var labels = new HashSet<string>(StringComparer.Ordinal);
            if (decisions is null || decisions.Any(d => d is null
                || string.IsNullOrWhiteSpace(d.Label) || d.Label.Length > 100 || d.Label.Any(char.IsControl)
                || !labels.Add(Key(d.Label)) || !GameSaveConflictChoices.IsValid(d.Choice)
                || (d.Choice == GameSaveConflictChoices.KeepBoth ? d.PreferredId != null : !ValidId(d.PreferredId))
                || d.DecidedUtc == default || !KnownStoredFingerprint(d.Fingerprint)))
                throw new InvalidOperationException(DecisionHistoryUnavailable);
            return decisions;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { throw new InvalidOperationException(DecisionHistoryUnavailable); }
    }

    private static bool KnownStoredFingerprint(string? fingerprint) =>
        fingerprint is { Length: 64 } && IsLowerHex(fingerprint.AsSpan()) ||
        fingerprint is { Length: 67 } && fingerprint.StartsWith(ConflictRevisionPrefix, StringComparison.Ordinal)
            && IsLowerHex(fingerprint.AsSpan(ConflictRevisionPrefix.Length));

    private void WriteDecisions(List<StoredDecision> decisions)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(decisions);
        if (bytes.Length > MaxDecisionFileBytes)
            throw new InvalidOperationException("The saved conflict choice history is full. Existing choices were preserved.");
        string parent = Path.GetDirectoryName(DecisionsPath)!;
        Directory.CreateDirectory(parent);
        string temp = Path.Combine(parent, ".parux-sync-decisions-" + Guid.NewGuid().ToString("N"));
        bool ownsTemp = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            RequireSyncIdle(CancellationToken.None);
            File.Move(temp, DecisionsPath, overwrite: true);
            ownsTemp = false;
        }
        finally
        {
            if (ownsTemp) DeleteOwnedSyncStaging(temp);
        }
    }

    private static GameSaveSideDto Side(GameSaveBackupDto b) => new(b.Id, b.CreatedUtc, b.Files, b.Bytes);

    /// <summary>The diverged games with a side-by-side metadata preview, and the choices already recorded. Reads only manifests.</summary>
    public GameSaveSyncConflictsDto SyncConflicts()
    {
        if (_gaming()) throw new InvalidOperationException("Save backups are unavailable during Gaming.");
        string? target = MirrorTarget();
        if (target is null) return new GameSaveSyncConflictsDto(Array.Empty<GameSaveSyncConflictDto>(), Array.Empty<GameSaveSyncDecisionDto>());
        List<StoredDecision> decisions = ReadDecisions();
        var comparison = CompareHistories(ReadSyncInventory(_root, mirror: false).Manifests,
            ReadSyncInventory(target, mirror: true, allowMissingMirror: true).Manifests);
        var conflicts = comparison.Forks.Select(d =>
        {
            string revision = ReviewRevision(target, d);
            StoredDecision? decided = decisions.FirstOrDefault(x => Key(x.Label) == Key(d.Label) && x.Fingerprint == revision);
            return new GameSaveSyncConflictDto(d.Label, Side(d.LocalOnly[0]), Side(d.MirrorOnly[0]), d.LocalOnly.Count, d.MirrorOnly.Count, d.CommonCount, decided?.Choice)
                { ReviewRevision = revision };
        }).ToList();
        return new GameSaveSyncConflictsDto(conflicts,
            decisions.Select(x => new GameSaveSyncDecisionDto(x.Label, x.Choice, x.PreferredId, x.DecidedUtc)).ToList())
            { IdentityConflictLabels = comparison.IdentityHeldLabels.Values.ToArray() };
    }

    /// <summary>Records a choice only for the exact previously reviewed conflict, not an unseen update.</summary>
    public GameSaveSyncDecisionDto ResolveConflict(string label, string choice, string? reviewRevision)
    {
        if (_gaming()) throw new InvalidOperationException("Save backups are unavailable during Gaming.");
        if (string.IsNullOrWhiteSpace(label) || label.Length > 100 || label.Any(char.IsControl))
            throw new InvalidDataException("Choose a valid game label.");
        if (!GameSaveConflictChoices.IsValid(choice)) throw new InvalidDataException("The choice must be keep-local, keep-mirror or keep-both.");
        if (string.IsNullOrEmpty(reviewRevision)) throw new StaleSaveConflictException();
        if (reviewRevision.Length != ConflictRevisionPrefix.Length + 64 ||
            !reviewRevision.StartsWith(ConflictRevisionPrefix, StringComparison.Ordinal) ||
            !IsLowerHex(reviewRevision.AsSpan(ConflictRevisionPrefix.Length)))
            throw new InvalidDataException("Invalid save conflict review revision.");

        lock (_saveConflictDecisionGate)
        {
            if (_gaming()) throw new InvalidOperationException("Save backups are unavailable during Gaming.");
            string target = MirrorTarget() ?? throw new StaleSaveConflictException();
            Divergence? divergence = CompareHistories(ReadSyncInventory(_root, mirror: false).Manifests,
                ReadSyncInventory(target, mirror: true, allowMissingMirror: true).Manifests).Forks.FirstOrDefault(d => Key(d.Label) == Key(label));
            if (divergence is null || !string.Equals(ReviewRevision(target, divergence), reviewRevision, StringComparison.Ordinal))
                throw new StaleSaveConflictException();

            string? preferred = choice == GameSaveConflictChoices.KeepLocal ? divergence.LocalOnly[0].Id
                : choice == GameSaveConflictChoices.KeepMirror ? divergence.MirrorOnly[0].Id : null;
            var stored = new StoredDecision(divergence.Label, choice, preferred, reviewRevision, DateTime.UtcNow);
            List<StoredDecision> all = ReadDecisions();
            all.RemoveAll(x => Key(x.Label) == Key(divergence.Label));
            all.Add(stored);
            WriteDecisions(all);
            return new GameSaveSyncDecisionDto(stored.Label, stored.Choice, stored.PreferredId, stored.DecidedUtc);
        }
    }

    private static bool IsLowerHex(ReadOnlySpan<char> input)
    {
        foreach (char c in input)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    /// <summary>The labels (normalized) whose ids must be held back this run: diverged and not decided for this exact divergence.</summary>
    private (HashSet<string> HeldIds, List<string> HeldLabels, string[] IdentityConflictLabels) UndecidedConflicts(string target,
        IReadOnlyList<Manifest> localSnapshot, IReadOnlyList<Manifest> mirrorSnapshot)
    {
        List<StoredDecision> decisions = ReadDecisions();
        var held = new HashSet<string>(StringComparer.Ordinal);
        var labels = new List<string>();
        var comparison = CompareHistories(localSnapshot, mirrorSnapshot);
        foreach (Manifest manifest in localSnapshot.Concat(mirrorSnapshot))
            if (comparison.IdentityHeldLabels.ContainsKey(Key(manifest.Backup.Label)))
                held.Add(manifest.Backup.Id);
        foreach (Divergence d in comparison.Forks)
        {
            string revision = ReviewRevision(target, d);
            if (decisions.Any(x => Key(x.Label) == Key(d.Label) && x.Fingerprint == revision)) continue;
            foreach (GameSaveBackupDto b in d.LocalOnly.Concat(d.MirrorOnly)) held.Add(b.Id);
            labels.Add(d.Label);
        }
        return (held, labels, comparison.IdentityHeldLabels.Values.ToArray());
    }
}
