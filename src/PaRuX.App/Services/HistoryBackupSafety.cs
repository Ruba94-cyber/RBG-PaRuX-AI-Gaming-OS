using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace PaRuX.Services
{
    /// <summary>
    /// Conservative daily-chat snapshot policy shared by desktop and portable.
    /// An empty or corrupt live store is NOT proof that the user intentionally
    /// deleted their history. Never use it to overwrite the last healthy
    /// non-empty snapshot. Recovery only runs after a SQLite open failure,
    /// and never merges/restores healthy live data automatically.
    /// </summary>
    public static class HistoryBackupSafety
    {
        internal static SqliteConnection CreateLiveConnection(string path) =>
            new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared
            }.ToString());

        /// <summary>
        /// Only proven SQLite corruption is eligible for automatic recovery.
        /// BUSY/LOCKED (5/6), IOERR (10), FULL (13), READONLY (8), etc.
        /// can be transient/environmental; quarantining a healthy live database
        /// on those errors could lose the only current copy of a conversation.
        /// </summary>
        public static bool IsCorruptionErrorCode(int sqlitePrimaryErrorCode) =>
            (sqlitePrimaryErrorCode & 0xff) is 11 or 26; // SQLITE_CORRUPT / SQLITE_NOTADB

        /// <summary>The on-disk backup has a usable conversation table and real
        /// rows. The fast SQLite integrity check rejects torn/corrupt snapshots
        /// before recovery. Uses a read-only handle and does not alter the file.</summary>
        public static bool IsUsableSnapshot(string path) => CheckSnapshot(path, requireRetained: false);

        private static bool IsRecoverableSnapshot(string path) => CheckSnapshot(path, requireRetained: true);

        private static bool CheckSnapshot(string path, bool requireRetained)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            try
            {
                using var connection = new SqliteConnection(
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
                    }.ToString());
                connection.Open();
                using var check = connection.CreateCommand();
                if (requireRetained)
                {
                    check.CommandText = "PRAGMA trusted_schema=OFF;";
                    check.ExecuteNonQuery();
                }
                check.CommandText = "PRAGMA quick_check;";
                if (!string.Equals(check.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!requireRetained) return CountRows(connection) > 0;

                check.CommandText = """
                    SELECT 1 FROM main.sqlite_master
                    WHERE type = 'table' AND name = 'conversations' AND rootpage > 0 LIMIT 1;
                    """;
                if (check.ExecuteScalar() is null) return false;
                check.CommandText = """
                    SELECT EXISTS(SELECT 1 FROM main.conversations NOT INDEXED WHERE
                        CASE
                        WHEN typeof(document_json) <> 'text' OR json_valid(document_json) <> 1 THEN 0
                        WHEN json_type(document_json) <> 'object' THEN 0
                        ELSE (SELECT count(*) = 0 OR
                                     (count(*) = 1 AND max(key = 'IsIncognito' AND type = 'false') = 1)
                              FROM json_each(document_json) WHERE key = 'IsIncognito' COLLATE NOCASE)
                        END);
                    """;
                // Match the retained conversation envelope. This only qualifies
                // recovery; a mixed backup is not sanitized by this probe.
                return check.ExecuteScalar() is long retained && retained == 1;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Remove device-local resume selections from a backup copy. A history
        /// snapshot can predate Core jobs, so its missing job records cannot authorize new work.</summary>
        internal static void DiscardTransientStoryboardResume(SqliteConnection copiedDatabase)
        {
            using var command = copiedDatabase.CreateCommand();
            command.CommandText = "DROP TABLE IF EXISTS local_story_render_resume;";
            command.ExecuteNonQuery();
        }

        /// <summary>Own and verify a fresh ordinary-history projection before
        /// the caller quarantines live files. Never clone the source pages.</summary>
        internal static void StageRecoverySnapshot(string backup, string staging)
        {
            string? ownedStaging = null;
            try
            {
                string sourcePath = Path.GetFullPath(backup);
                string targetPath = Path.GetFullPath(staging);
                if (!OrdinaryDirectory(Path.GetDirectoryName(sourcePath)!)
                    || !OrdinaryDirectory(Path.GetDirectoryName(targetPath)!)
                    || !OrdinaryRecoveryFile(sourcePath) || !PositiveAbsence(sourcePath + "-journal"))
                    throw new IOException("The history recovery source is not an ordinary local snapshot.");
                foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
                    if (!PositiveAbsence(targetPath + suffix))
                        throw new IOException("The recovery stage is not an unused standalone database slot.");

                bool hasWal = !PositiveAbsence(sourcePath + "-wal");
                bool hasShm = !PositiveAbsence(sourcePath + "-shm");
                if (hasWal != hasShm || (hasWal &&
                    (!OrdinaryRecoveryFile(sourcePath + "-wal") || !OrdinaryRecoveryFile(sourcePath + "-shm"))))
                    throw new IOException("The source WAL and SHM must be complete and already available.");
                // Immutable mode avoids creating source sidecars for a standalone
                // archive. An existing complete WAL needs SQLite's actual read
                // transaction instead, so its committed rows are not missed.
                using FileStream? standalone = hasWal ? null : new FileStream(sourcePath,
                    FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!hasWal && (!PositiveAbsence(sourcePath + "-wal") || !PositiveAbsence(sourcePath + "-shm")
                    || !PositiveAbsence(sourcePath + "-journal")))
                    throw new IOException("The standalone recovery source changed before observation.");

                using (new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    ownedStaging = targetPath;
                using (var original = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = hasWal ? sourcePath : new Uri(sourcePath).AbsoluteUri + "?immutable=1",
                    Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
                }.ToString()))
                using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = targetPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false
                }.ToString()))
                {
                    original.Open();
                    using (var settings = original.CreateCommand())
                    {
                        settings.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;";
                        settings.ExecuteNonQuery();
                    }
                    copy.Open();
                    using var journal = copy.CreateCommand();
                    journal.CommandText = "PRAGMA journal_mode=DELETE;";
                    if (!string.Equals(journal.ExecuteScalar()?.ToString(), "delete", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The recovery destination is not standalone.");
                    journal.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON;";
                    journal.ExecuteNonQuery();
                    HistoryRecoveryProjection.Copy(original, copy);
                }
                if (!IsRecoverableSnapshot(targetPath) || !PositiveAbsence(targetPath + "-wal")
                    || !PositiveAbsence(targetPath + "-shm") || !PositiveAbsence(targetPath + "-journal"))
                    throw new IOException("The ordinary-history recovery stage is not usable.");
            }
            catch (Exception ex)
            {
                if (ownedStaging is not null)
                {
                    try { File.Delete(ownedStaging); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                if (ex is SqliteException or System.Text.Json.JsonException)
                    throw new IOException("The history recovery stage could not preserve the supported snapshot.", ex);
                throw;
            }
        }

        private static bool OrdinaryRecoveryFile(string path) =>
            (File.GetAttributes(path) & (UnavailableRetentionPath | FileAttributes.Directory)) == 0;

        /// <summary>
        /// Promotes a SQLite-validated .pending backup without ever destroying
        /// a healthy existing snapshot. Even an invalid/empty existing file is
        /// archived rather than silently overwritten; the owner can inspect
        /// or discard it later. Caller creates staging in the same directory.
        /// </summary>
        public static bool PromoteSnapshot(string staging, string destination)
        {
            if (!IsUsableSnapshot(staging))
                throw new IOException("The pending chat backup is unreadable or empty.");
            if (IsUsableSnapshot(destination)) return false;
            if (File.Exists(destination))
            {
                string preserved = destination + ".previous-"
                    + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + "-"
                    + Guid.NewGuid().ToString("N") + ".db";
                // Atomic same-volume replacement: a crash between two
                // separate File.Move calls could otherwise leave no dated
                // recovery file at all. File.Replace saves the old bytes in
                // preserved while promoting the already-verified candidate.
                File.Replace(staging, destination, preserved, ignoreMetadataErrors: true);
                return true;
            }
            File.Move(staging, destination); // no previous file exists
            return true;
        }

        public static long CountRows(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM conversations;";
            return Convert.ToInt64(command.ExecuteScalar());
        }

        /// <summary>
        /// Prefer the newest canonical dated backup. If its promotion was
        /// interrupted and only a preserved ".previous" copy remains, that
        /// verified copy is still recoverable; never pick an unvalidated
        /// ".pending" file or a misleading filename as a daily snapshot.
        /// </summary>
        public static string? MostRecentUsableSnapshot(IEnumerable<string> candidates)
        {
            return candidates
                .Where(path => TryDateKey(path, out _))
                .OrderByDescending(path =>
                {
                    TryDateKey(path, out string day);
                    return day;
                }, StringComparer.Ordinal)
                .ThenBy(path => Path.GetFileName(path).Contains(".previous-", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(IsRecoverableSnapshot);
        }

        private const int DailySnapshotsToKeep = 7;
        private const int MaximumDailyRetentionInputs = 64;
        private const FileAttributes UnavailableRetentionPath = FileAttributes.ReparsePoint | FileAttributes.Offline
            | FileAttributes.Device | (FileAttributes)0x00440000; // Recall on open/access.

        private const long MaximumDailyRetentionProbeBytes = 256L * 1024 * 1024;
        internal readonly record struct DailyFileIdentity(ulong Volume, ulong Low, ulong High);
        internal sealed record DailyRetentionObservation(string Path, long Size, long WriteTicks, long CreationTicks,
            DailyFileIdentity? Identity = null, string? Digest = null);
        internal sealed record DailyRetentionPlan(IReadOnlyList<DailyRetentionObservation> Keep,
            IReadOnlyList<DailyRetentionObservation> Obsolete);
        private static readonly DailyRetentionPlan NoRetention = new([], []);

        // Unknown files and snapshots do not earn a retention slot. A report
        // that cannot establish a bounded set can leave extra backups behind.
        internal static DailyRetentionPlan PlanDailyRetention(string directory, DateTime utcNow)
        {
            if (utcNow.Kind != DateTimeKind.Utc || !OrdinaryDirectory(directory)) return NoRetention;
            try
            {
                string[] inputs = Directory.EnumerateFiles(directory, "history-????-??-??.db")
                    .Take(MaximumDailyRetentionInputs + 1).ToArray();
                if (inputs.Length <= DailySnapshotsToKeep || inputs.Length > MaximumDailyRetentionInputs) return NoRetention;
                var usable = new List<DailyRetentionObservation>();
                var physical = new Dictionary<DailyFileIdentity, int>();
                long availableProbeBytes = MaximumDailyRetentionProbeBytes;
                foreach (string path in inputs.OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
                {
                    string name = Path.GetFileName(path);
                    if (name.Length != 21 || !name.StartsWith("history-", StringComparison.Ordinal)
                        || !name.EndsWith(".db", StringComparison.Ordinal)
                        || !DateTime.TryParseExact(name.AsSpan(8, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out DateTime day)
                        || day.Date > utcNow.Date || day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != name.Substring(8, 10)
                        || ObserveDailyFile(path) is not { } before) continue;
                    if (before.Size > availableProbeBytes) return NoRetention;
                    availableProbeBytes -= before.Size;

                    using SafeFileHandle? lease = OperatingSystem.IsWindows() ? OpenRetentionHandle(before.Path, delete: false) : null;
                    if (OperatingSystem.IsWindows())
                    {
                        if (lease is null || ReadHeldObservation(lease, before) is not { } held) continue;
                        before = held;
                    }

                    if (!UsableStandaloneDailyFile(before.Path) || !MatchesRetainedFile(before, lease)) continue;
                    if (lease is not null)
                    {
                        if (before.Size > availableProbeBytes) return NoRetention;
                        availableProbeBytes -= before.Size;
                        string? digest = ReadRetentionDigest(lease, before.Size);
                        if (digest is null || !MatchesRetainedFile(before, lease)) continue;
                        before = before with { Digest = digest };
                    }
                    if (before.Identity is { } identity)
                        physical[identity] = physical.GetValueOrDefault(identity) + 1;
                    usable.Add(before);
                }
                var distinct = usable.Where(item => item.Identity is not { } id || physical[id] == 1).ToArray();
                return distinct.Length <= DailySnapshotsToKeep ? NoRetention
                    : new(distinct.Take(DailySnapshotsToKeep).ToArray(), distinct.Skip(DailySnapshotsToKeep).ToArray());
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return NoRetention; }
        }

        private static bool MatchesRetainedFile(DailyRetentionObservation observed, SafeFileHandle? lease)
        {
            var current = ObserveDailyFile(observed.Path);
            return current is not null && current == (observed with { Identity = null, Digest = null })
                && (lease is null ? observed.Identity is null : ReadHeldObservation(lease, current) == (observed with { Digest = null }));
        }

        // Never delete by reopening an unproven path. The same Windows file
        // handles hold the seven known-good survivors and mark only the stale
        // verified object for deletion. Unsupported platforms keep extra files.
        internal static void PruneReviewedDailyRetention(DailyRetentionPlan plan)
        {
            if (!OperatingSystem.IsWindows() || plan.Obsolete.Count == 0 || plan.Keep.Count != DailySnapshotsToKeep
                || plan.Keep.Any(file => file.Identity is null)
                || plan.Keep.Select(file => file.Identity).Distinct().Count() != DailySnapshotsToKeep) return;
            var survivorLeases = new List<SafeFileHandle>(DailySnapshotsToKeep);
            try
            {
                foreach (DailyRetentionObservation survivor in plan.Keep)
                {
                    SafeFileHandle? lease = OpenRetentionHandle(survivor.Path, delete: false);
                    if (lease is null) return;
                    survivorLeases.Add(lease);
                    if (!MatchesRetainedFile(survivor, lease)) return;
                }

                // Identity and timestamps alone do not protect the gap between planning
                // and acquiring these leases. Revalidate every survivor with all seven
                // write/delete-denying leases held, before marking any stale file.
                long availableProbeBytes = MaximumDailyRetentionProbeBytes;
                for (int i = 0; i < plan.Keep.Count; i++)
                    if (!RevalidateRetentionFile(plan.Keep[i], survivorLeases[i], ref availableProbeBytes)) return;

                foreach (DailyRetentionObservation obsolete in plan.Obsolete)
                {
                    if (obsolete.Identity is null || plan.Keep.Any(keep => keep.Identity == obsolete.Identity
                        || !string.Equals(Path.GetDirectoryName(keep.Path), Path.GetDirectoryName(obsolete.Path),
                            StringComparison.OrdinalIgnoreCase))) continue;
                    if (!plan.Keep.Select((file, i) => MatchesRetainedFile(file, survivorLeases[i])).All(match => match)) return;
                    using SafeFileHandle? lease = OpenRetentionHandle(obsolete.Path, delete: true);
                    if (lease is null || obsolete.Digest is null || obsolete.Size <= 0
                        || obsolete.Size > availableProbeBytes || !MatchesRetainedFile(obsolete, lease)) continue;
                    availableProbeBytes -= obsolete.Size;
                    if (!string.Equals(ReadRetentionDigest(lease, obsolete.Size), obsolete.Digest, StringComparison.Ordinal)
                        || !MatchesRetainedFile(obsolete, lease)) continue;
                    if (!plan.Keep.Select((file, i) => MatchesRetainedFile(file, survivorLeases[i])).All(match => match)) return;
                    _ = SetFileInformationByHandle(lease, 4 /* FileDispositionInfo */, [1], 1);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { /* No path-based fallback. */ }
            finally
            {
                foreach (SafeFileHandle lease in survivorLeases) lease.Dispose();
            }
        }

        private static bool RevalidateRetentionFile(DailyRetentionObservation snapshot, SafeFileHandle lease,
            ref long availableProbeBytes)
        {
            if (snapshot.Size <= 0 || snapshot.Size > availableProbeBytes || !MatchesRetainedFile(snapshot, lease))
                return false;
            availableProbeBytes -= snapshot.Size;
            return UsableStandaloneDailyFile(snapshot.Path) && MatchesRetainedFile(snapshot, lease);
        }

        private static string? ReadRetentionDigest(SafeFileHandle lease, long size)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> block = stackalloc byte[8192];
            for (long offset = 0; offset < size;)
            {
                int read = RandomAccess.Read(lease, block[..(int)Math.Min(block.Length, size - offset)], offset);
                if (read <= 0) return null;
                hash.AppendData(block[..read]);
                offset += read;
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        private static SafeFileHandle? OpenRetentionHandle(string path, bool delete)
        {
            const uint genericRead = 0x80000000, deleteAccess = 0x00010000, shareRead = 1, openExisting = 3;
            const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000;
            SafeFileHandle lease = CreateFileW(path, genericRead | (delete ? deleteAccess : 0), shareRead, IntPtr.Zero,
                openExisting, openReparsePoint | openNoRecall, IntPtr.Zero);
            if (!lease.IsInvalid) return lease;
            lease.Dispose();
            return null;
        }

        private static DailyRetentionObservation? ReadHeldObservation(SafeFileHandle lease, DailyRetentionObservation observed)
        {
            if (lease.IsClosed || lease.IsInvalid || GetFileType(lease) != 1 /* FILE_TYPE_DISK */
                || !GetHandleAttributes(lease, 9 /* FileAttributeTagInfo */, out HandleAttributes attributes, 8)
                || (attributes.Flags & (UnavailableRetentionPath | FileAttributes.Directory)) != 0
                || !GetHandleIdentity(lease, 18 /* FileIdInfo */, out HandleIdentity identity, 24)
                || (identity.Low == 0 && identity.High == 0)) return null;
            const int maximum = 32_768;
            var resolved = new StringBuilder(maximum);
            uint length = GetFinalPathNameByHandleW(lease, resolved, maximum, 0);
            return length is > 0 and < maximum
                && string.Equals(resolved.ToString(), @"\\?\" + observed.Path, StringComparison.OrdinalIgnoreCase)
                && RandomAccess.GetLength(lease) == observed.Size
                && File.GetLastWriteTimeUtc(lease).Ticks == observed.WriteTicks
                && File.GetCreationTimeUtc(lease).Ticks == observed.CreationTicks
                ? observed with { Identity = new(identity.Volume, identity.Low, identity.High) } : null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleAttributes
        {
            internal FileAttributes Flags;
            internal uint Tag;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleIdentity
        {
            internal ulong Volume, Low, High;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr attributes,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetFileType(SafeFileHandle handle);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetHandleAttributes(SafeFileHandle handle, int kind, out HandleAttributes attributes, uint size);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetHandleIdentity(SafeFileHandle handle, int kind, out HandleIdentity identity, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] data, uint size);

        private static DailyRetentionObservation? ObserveDailyFile(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (!OrdinaryDirectory(Path.GetDirectoryName(full)!)
                    || (File.GetAttributes(full) & (UnavailableRetentionPath | FileAttributes.Directory)) != 0
                    || !PositiveAbsence(full + "-wal") || !PositiveAbsence(full + "-shm") || !PositiveAbsence(full + "-journal"))
                    return null;
                var info = new FileInfo(full);
                return info.Length > 0 ? new(full, info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return null; }
        }

        private static bool OrdinaryDirectory(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (full.StartsWith(@"\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal)
                    || (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(full)!).DriveType
                        is not (DriveType.Fixed or DriveType.Removable))) return false;
                for (string? parent = full; parent is not null; parent = Path.GetDirectoryName(parent))
                    if ((File.GetAttributes(parent) & (UnavailableRetentionPath | FileAttributes.Directory)) != FileAttributes.Directory)
                        return false;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return false; }
        }

        private static bool PositiveAbsence(string path)
        {
            try { _ = File.GetAttributes(path); return false; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
        }

        private static bool UsableStandaloneDailyFile(string path)
        {
            try
            {
                // Standalone snapshots need no WAL replay or broker hydration.
                // The immutable read avoids creating SQLite sidecar files.
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = new Uri(path).AbsoluteUri + "?immutable=1",
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 1
                }.ToString());
                db.Open();
                using var check = db.CreateCommand();
                check.CommandText = "PRAGMA trusted_schema=OFF;";
                check.ExecuteNonQuery();
                check.CommandText = "PRAGMA quick_check;";
                if (!string.Equals(check.ExecuteScalar()?.ToString(), "ok", StringComparison.Ordinal)) return false;
                check.CommandText = "SELECT 1 FROM main.sqlite_master WHERE type='table' AND name='conversations' AND rootpage>0 LIMIT 1;";
                if (check.ExecuteScalar() is null) return false;
                check.CommandText = """
                    SELECT 1 FROM main.conversations
                    WHERE typeof(id)='text' AND length(id)>0 AND typeof(title)='text'
                      AND typeof(created_utc)='text' AND typeof(updated_utc)='text' AND typeof(document_json)='text'
                      AND CASE WHEN json_valid(document_json)=1 THEN
                        json_type(document_json)='object'
                        AND json_type(document_json, '$.Id')='text'
                        AND length(trim(json_extract(document_json, '$.Id')))>0
                        AND json_extract(document_json, '$.Id')=id COLLATE BINARY
                        AND json_type(document_json, '$.Messages')='array'
                        AND json_array_length(document_json, '$.Messages')>0
                        AND COALESCE(json_type(document_json, '$.IsIncognito'), 'missing') IN ('false', 'missing')
                        AND (SELECT count(*) FROM json_each(document_json) WHERE lower(key)='id')=1
                        AND (SELECT count(*) FROM json_each(document_json) WHERE lower(key)='messages')=1
                        AND (SELECT count(*) FROM json_each(document_json) WHERE lower(key)='isincognito')
                            = CASE WHEN json_type(document_json, '$.IsIncognito') IS NULL THEN 0 ELSE 1 END
                      ELSE 0 END
                    LIMIT 1;
                    """;
                return check.ExecuteScalar() is not null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or ArgumentException)
            { return false; }
        }

        private static bool TryDateKey(string path, out string day)
        {
            day = string.Empty;
            string name = Path.GetFileName(path) ?? string.Empty;
            if (name.Length < 21 || !name.StartsWith("history-", StringComparison.OrdinalIgnoreCase))
                return false;
            string date = name.Substring(8, 10);
            bool daily = name.Length == 21 &&
                name.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
            bool preserved = name.Length > 22 &&
                name.StartsWith("history-" + date + ".db.previous-", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
            if (!(daily || preserved) ||
                !DateTime.TryParseExact(date, "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _))
                return false;
            day = date;
            return true;
        }
    }
}
