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

    private static string Digest<T>(T payload) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload))).ToLowerInvariant();

    // Bind to the configured folder too. Earlier ID-only choices remain visible
    // in history but cannot release a current hold without a fresh review.
    private static string ReviewRevision(string target, Divergence divergence) =>
        ConflictRevisionPrefix + Digest(new { Target = Path.TrimEndingDirectorySeparator(target), divergence.Fingerprint });

    private const int MaxMirrorManifests = MaxArchives * 2;

    private (IReadOnlyList<GameSaveBackupDto> Backups, int Occupied) ReadSyncInventory(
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
                return (Array.Empty<GameSaveBackupDto>(), 0);
            }
        }
        else CheckLocalDirectory(folder);

        int limit = mirror ? MaxMirrorManifests : MaxArchives;
        int occupied = 0;
        var list = new List<GameSaveBackupDto>();
        foreach (string path in Directory.EnumerateFiles(folder, "save-*.json"))
        {
            check?.Invoke();
            // Count incomplete manifests against the same bounded inventory.
            // Never make a conflict decision from an arbitrary truncated prefix.
            if (++occupied > limit)
                throw new InvalidDataException(mirror
                    ? "The sync folder has more than 200 backup records. Review its backups before syncing."
                    : "This PC has more than 100 backup records. Review its backups before syncing.");
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != 37) continue;
            string id = name[5..];
            Manifest? manifest = ReadManifestIn(folder, id);
            if (manifest is not null && File.Exists(Path.Combine(folder, "save-" + id + ".zip")))
                list.Add(manifest.Backup);
        }
        return (list.OrderByDescending(x => x.CreatedUtc).ToArray(), occupied);
    }

    private string? MirrorTarget()
    {
        string? configured = ReadSyncConfig();
        return configured is null ? null : Path.Combine(ValidateSyncFolder(configured), SyncSubfolder);
    }

    private List<StoredDecision> ReadDecisions()
    {
        try
        {
            return File.Exists(DecisionsPath)
                ? JsonSerializer.Deserialize<List<StoredDecision>>(File.ReadAllText(DecisionsPath)) ?? new List<StoredDecision>()
                : new List<StoredDecision>();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new List<StoredDecision>(); }
    }

    private void WriteDecisions(List<StoredDecision> decisions)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DecisionsPath)!);
        string temp = DecisionsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(decisions));
        File.Move(temp, DecisionsPath, overwrite: true);
    }

    private static GameSaveSideDto Side(GameSaveBackupDto b) => new(b.Id, b.CreatedUtc, b.Files, b.Bytes);

    /// <summary>The diverged games with a side-by-side metadata preview, and the choices already recorded. Reads only manifests.</summary>
    public GameSaveSyncConflictsDto SyncConflicts()
    {
        if (_gaming()) throw new InvalidOperationException("Save backups are unavailable during Gaming.");
        string? target = MirrorTarget();
        if (target is null) return new GameSaveSyncConflictsDto(Array.Empty<GameSaveSyncConflictDto>(), Array.Empty<GameSaveSyncDecisionDto>());
        List<StoredDecision> decisions = ReadDecisions();
        var conflicts = Detect(ReadSyncInventory(_root, mirror: false).Backups,
                ReadSyncInventory(target, mirror: true, allowMissingMirror: true).Backups).Select(d =>
        {
            string revision = ReviewRevision(target, d);
            StoredDecision? decided = decisions.FirstOrDefault(x => Key(x.Label) == Key(d.Label) && x.Fingerprint == revision);
            return new GameSaveSyncConflictDto(d.Label, Side(d.LocalOnly[0]), Side(d.MirrorOnly[0]), d.LocalOnly.Count, d.MirrorOnly.Count, d.CommonCount, decided?.Choice)
                { ReviewRevision = revision };
        }).ToList();
        return new GameSaveSyncConflictsDto(conflicts,
            decisions.Select(x => new GameSaveSyncDecisionDto(x.Label, x.Choice, x.PreferredId, x.DecidedUtc)).ToList());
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
            Divergence? divergence = Detect(ReadSyncInventory(_root, mirror: false).Backups,
                ReadSyncInventory(target, mirror: true, allowMissingMirror: true).Backups).FirstOrDefault(d => Key(d.Label) == Key(label));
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
    private (HashSet<string> HeldIds, List<string> HeldLabels) UndecidedConflicts(string target,
        IReadOnlyList<GameSaveBackupDto> localSnapshot, IReadOnlyList<GameSaveBackupDto> mirrorSnapshot)
    {
        List<StoredDecision> decisions = ReadDecisions();
        var held = new HashSet<string>(StringComparer.Ordinal);
        var labels = new List<string>();
        foreach (Divergence d in Detect(localSnapshot, mirrorSnapshot))
        {
            string revision = ReviewRevision(target, d);
            if (decisions.Any(x => Key(x.Label) == Key(d.Label) && x.Fingerprint == revision)) continue;
            foreach (GameSaveBackupDto b in d.LocalOnly.Concat(d.MirrorOnly)) held.Add(b.Id);
            labels.Add(d.Label);
        }
        return (held, labels);
    }
}
