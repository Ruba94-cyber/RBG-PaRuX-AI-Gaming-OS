using System;
using System.Collections.Generic;
using System.IO;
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
        public static bool IsUsableSnapshot(string path)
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
                check.CommandText = "PRAGMA quick_check;";
                if (!string.Equals(check.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
                    return false;
                return CountRows(connection) > 0;
            }
            catch (Exception) { return false; }
        }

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
                .FirstOrDefault(IsUsableSnapshot);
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
