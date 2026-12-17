using Microsoft.Data.Sqlite;

namespace PaRuX.Server;

/// <summary>
/// SQLite pool cleanup for backup/restore paths. These helpers deliberately never call
/// ClearAllPools: a backup of one PaRuX store must not invalidate pooled handles belonging to
/// conversations, memory, agents, or another database that happens to be active in the process.
/// </summary>
internal static class SqlitePoolIsolation
{
    /// <summary>
    /// Copies an open store into a one-shot staging file. The destination
    /// handle is never pooled, including when SQLite fails during the copy.
    /// This does not clear or close the source or any other connection.
    /// </summary>
    internal static void CopyToBackupStaging(SqliteConnection source, string destinationPath)
    {
        ArgumentNullException.ThrowIfNull(source);
        string connectionString = BuildConnectionString(destinationPath, SqliteOpenMode.ReadWriteCreate, pooling: false);
        if (File.Exists(destinationPath)) File.Delete(destinationPath);
        using var destination = new SqliteConnection(connectionString);
        destination.Open();
        source.BackupDatabase(destination);
    }

    /// <summary>
    /// Clears only the connection-string variants PaRuX uses for one live database before a file
    /// replacement. The common store path uses shared cache; the non-shared/read-only variants
    /// cover migration/validation helpers without touching pools for any other database path.
    /// </summary>
    internal static void ClearDatabasePools(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        foreach (string connectionString in ConnectionStringsFor(databasePath))
        {
            using var key = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(key);
        }
    }

    internal static string BuildConnectionString(
        string databasePath, SqliteOpenMode? mode = null, SqliteCacheMode? cache = null, bool? pooling = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var builder = new SqliteConnectionStringBuilder { DataSource = databasePath };
        if (mode.HasValue) builder.Mode = mode.Value;
        if (cache.HasValue) builder.Cache = cache.Value;
        if (pooling.HasValue) builder.Pooling = pooling.Value;
        return builder.ConnectionString;
    }

    internal static IReadOnlyList<string> ConnectionStringsFor(string databasePath)
    {
        SqliteOpenMode?[] modes = [SqliteOpenMode.ReadWriteCreate, SqliteOpenMode.ReadWrite, SqliteOpenMode.ReadOnly, null];
        return modes.SelectMany(mode => new[]
        {
            BuildConnectionString(databasePath, mode, SqliteCacheMode.Shared),
            BuildConnectionString(databasePath, mode)
        }).ToArray();
    }
}
