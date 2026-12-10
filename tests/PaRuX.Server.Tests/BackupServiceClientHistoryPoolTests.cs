using Microsoft.Data.Sqlite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupServiceClientHistoryPoolTests
{
    [Fact]
    public void Failed_conversation_snapshot_does_not_keep_its_staging_connection_in_a_pool()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-synthetic-backup-pool-");
        try
        {
            string invalid = Path.Combine(root.FullName, "invalid.db");
            File.WriteAllText(invalid, new string('x', 512));
            string valid = Path.Combine(root.FullName, "source.db");
            string staging = Path.Combine(root.FullName, "staging.db");
            using var unrelated = Connection(Path.Combine(root.FullName, "unrelated.db"), pooling: true);
            try
            {
                unrelated.Open();
                Execute(unrelated, "CREATE TABLE unrelated (value INTEGER); INSERT INTO unrelated VALUES (73);");
                var unrelatedHandle = unrelated.Handle;
                Assert.NotNull(unrelatedHandle);
                unrelated.Close(); // The exact unrelated handle is idle in its own pool.

                // Opening the corrupt source itself succeeds. SQLite reads it
                // during the backup, after the staging destination was opened.
                using (var malformed = Connection(invalid, mode: SqliteOpenMode.ReadOnly)) malformed.Open();
                var refused = Assert.Throws<SqliteException>(() => BackupService.BackupSqliteFileTo(invalid, staging));
                Assert.Equal(26 /* SQLITE_NOTADB */, refused.SqliteErrorCode);
                Assert.True(File.Exists(staging)); // Proves the failure was after opening staging.
                if (OperatingSystem.IsLinux() && Directory.Exists("/proc/self/fd"))
                    Assert.DoesNotContain(Directory.EnumerateFiles("/proc/self/fd"),
                        fd => string.Equals(new FileInfo(fd).LinkTarget, staging, StringComparison.Ordinal));
                File.Delete(staging);
                Assert.False(File.Exists(staging));

                using (var source = Connection(valid))
                {
                    source.Open();
                    Execute(source, "CREATE TABLE conversations (value INTEGER); INSERT INTO conversations VALUES (42);");
                }
                BackupService.BackupSqliteFileTo(valid, staging);
                using (var copy = Connection(staging, mode: SqliteOpenMode.ReadOnly))
                {
                    copy.Open();
                    using var command = copy.CreateCommand();
                    command.CommandText = "SELECT value FROM conversations;";
                    Assert.Equal(42L, command.ExecuteScalar());
                }

                unrelated.Open();
                Assert.Same(unrelatedHandle, unrelated.Handle);
                using var check = unrelated.CreateCommand();
                check.CommandText = "SELECT value FROM unrelated;";
                Assert.Equal(73L, check.ExecuteScalar());
            }
            finally
            {
                // Fixture teardown only; never clear shared process-wide pools.
                SqliteConnection.ClearPool(unrelated);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static SqliteConnection Connection(string path, bool pooling = false,
        SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = pooling }.ToString());

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
