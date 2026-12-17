using Microsoft.Data.Sqlite;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SqlitePoolIsolationTests
{
    [Fact]
    public void Copying_one_backup_and_clearing_one_database_preserves_unrelated_pooled_store()
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-sqlite-pool-isolation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string targetPath = Path.Combine(root, "target.db");
        string backupPath = Path.Combine(root, "backup.db");
        string unrelatedPath = Path.Combine(root, "unrelated.db");
        string unrelatedConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = unrelatedPath,
            Pooling = true
        }.ToString();

        try
        {
            // A TEMP table belongs to the physical SQLite connection rather than the database
            // file. Reopening must reuse the unrelated pooled handle; process-wide ClearAllPools
            // would discard it and make the table disappear.
            using (var unrelated = new SqliteConnection(unrelatedConnectionString))
            {
                unrelated.Open();
                using var create = unrelated.CreateCommand();
                create.CommandText = "CREATE TEMP TABLE preserved(value TEXT NOT NULL); INSERT INTO preserved VALUES ('still-here');";
                create.ExecuteNonQuery();
            }

            using (var target = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = targetPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared
            }.ToString()))
            {
                target.Open();
                using var create = target.CreateCommand();
                create.CommandText = "CREATE TABLE target_probe(value INTEGER);";
                create.ExecuteNonQuery();
            }

            using (var target = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(
                targetPath, SqliteOpenMode.ReadWriteCreate, SqliteCacheMode.Shared)))
            {
                target.Open();
                SqlitePoolIsolation.CopyToBackupStaging(target, backupPath);
                Assert.Equal(System.Data.ConnectionState.Open, target.State);
            }

            using (var copy = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(
                backupPath, SqliteOpenMode.ReadOnly, pooling: false)))
            {
                copy.Open();
                using var verify = copy.CreateCommand();
                verify.CommandText = "SELECT COUNT(*) FROM target_probe;";
                Assert.Equal(0L, verify.ExecuteScalar());
            }

            AssertUnrelatedPoolRetained(unrelatedConnectionString);

            // The database-file replacement path must clear the target's connection-string
            // variants only; the unrelated pooled file connection must remain reusable.
            SqlitePoolIsolation.ClearDatabasePools(targetPath);
            File.Delete(targetPath);
            Assert.False(File.Exists(targetPath));
            AssertUnrelatedPoolRetained(unrelatedConnectionString);

            File.Delete(backupPath);
            Assert.False(File.Exists(backupPath));
        }
        finally
        {
            using var unrelatedPoolKey = new SqliteConnection(unrelatedConnectionString);
            SqliteConnection.ClearPool(unrelatedPoolKey);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Failed_Staging_Copy_Releases_Only_Its_Own_Handle()
    {
        using var directory = new TemporaryBackupDirectory();
        var root = directory.Path;
        string original = System.IO.Path.Combine(root, "store.db");
        string staged = System.IO.Path.Combine(root, "snapshot.db");
        string unrelatedKey = SqlitePoolIsolation.BuildConnectionString(
            System.IO.Path.Combine(root, "unrelated.db"), pooling: true);
        File.WriteAllText(original, new string('x', 512));
        using var unrelated = new SqliteConnection(unrelatedKey);
        try
        {
            unrelated.Open();
            using (var cmd = unrelated.CreateCommand())
            {
                cmd.CommandText = "CREATE TEMP TABLE preserved(value TEXT); INSERT INTO preserved VALUES ('still-here');";
                cmd.ExecuteNonQuery();
            }
            unrelated.Close();

            using var invalid = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(
                original, SqliteOpenMode.ReadOnly, pooling: false));
            invalid.Open();
            var failure = Assert.Throws<SqliteException>(() => SqlitePoolIsolation.CopyToBackupStaging(invalid, staged));
            Assert.Equal(26 /* SQLITE_NOTADB */, failure.SqliteErrorCode);
            Assert.Equal(System.Data.ConnectionState.Open, invalid.State);
            Assert.True(File.Exists(staged)); // The error occurred after opening the destination.
            if (OperatingSystem.IsLinux() && Directory.Exists("/proc/self/fd"))
                Assert.DoesNotContain(Directory.EnumerateFiles("/proc/self/fd"),
                    fd => string.Equals(new FileInfo(fd).LinkTarget, staged, StringComparison.Ordinal));
            File.Delete(staged);
            Assert.False(File.Exists(staged));
            AssertUnrelatedPoolRetained(unrelatedKey);
        }
        finally
        {
            SqliteConnection.ClearPool(unrelated);
            using var stagingKey = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(staged, SqliteOpenMode.ReadWriteCreate));
            SqliteConnection.ClearPool(stagingKey);
        }
    }

    [Theory]
    [InlineData("ArtifactWorkspace/ArtifactStore.cs")]
    [InlineData("AutoLab/AutoLabStore.cs")]
    [InlineData("Automation/AutomationStore.cs")]
    [InlineData("Autopilot/AutopilotStore.cs")]
    [InlineData("CapabilityProfiler/CapabilityProfilerStore.cs")]
    [InlineData("ContextGraph/ContextGraphStore.cs")]
    [InlineData("ConversationStore.cs")]
    [InlineData("EngineRaceEvidenceStore.cs")]
    [InlineData("EvalLab/EvalStore.cs")]
    [InlineData("MemoryStore.cs")]
    [InlineData("ModelBenchmarkStore.cs")]
    [InlineData("SkillRegistryService.cs")]
    [InlineData("VisualContextV2Store.cs")]
    [InlineData("Workflow/WorkflowStore.cs")]
    public void Core_Store_Delegates_The_Copy_To_The_Unpooled_Staging_Path(string file)
    {
        const string relative = "src/PaRuX.Server/";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative, file))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative, file));
        int copy = source.IndexOf("public void BackupDatabaseTo(string destinationPath)", StringComparison.Ordinal);
        int next = source.IndexOf("public void ReplaceDatabaseFile(", copy, StringComparison.Ordinal);
        string method = source[copy..next];
        Assert.Contains("SqlitePoolIsolation.CopyToBackupStaging(source, destinationPath);", method);
        Assert.DoesNotContain("source.BackupDatabase(destination);", method);
    }

    private sealed class TemporaryBackupDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("parux-store-stage-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [Fact]
    public void ConnectionStringsFor_includes_all_store_modes_including_ReadWrite_shared_cache()
    {
        string path = @"C:\data\test.db";
        IReadOnlyList<string> variants = SqlitePoolIsolation.ConnectionStringsFor(path);
        Assert.Contains("Data Source=" + path + ";Mode=ReadWrite;Cache=Shared", variants);
        Assert.Contains("Data Source=" + path + ";Mode=ReadWrite", variants);
        Assert.Contains("Data Source=" + path + ";Mode=ReadWriteCreate;Cache=Shared", variants);
        Assert.Contains("Data Source=" + path + ";Mode=ReadOnly;Cache=Shared", variants);
    }

    [Fact]
    public void Structured_builder_preserves_an_ordinary_database_name_with_punctuation_and_unicode()
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-sqlite-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "rapporti; été 2026.db");
        try
        {
            string connectionString = SqlitePoolIsolation.BuildConnectionString(path,
                SqliteOpenMode.ReadWriteCreate, SqliteCacheMode.Shared, pooling: false);
            var parsed = new SqliteConnectionStringBuilder(connectionString);
            Assert.Equal(path, parsed.DataSource);
            Assert.Equal(SqliteOpenMode.ReadWriteCreate, parsed.Mode);
            Assert.Equal(SqliteCacheMode.Shared, parsed.Cache);
            Assert.False(parsed.Pooling);
            Assert.All(SqlitePoolIsolation.ConnectionStringsFor(path), variant =>
                Assert.Equal(path, new SqliteConnectionStringBuilder(variant).DataSource));

            using (var database = new SqliteConnection(connectionString))
            {
                database.Open();
                using var command = database.CreateCommand();
                command.CommandText = "CREATE TABLE actual_database_probe (value INTEGER);";
                command.ExecuteNonQuery();
            }
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void AssertUnrelatedPoolRetained(string connectionString)
    {
        using var unrelated = new SqliteConnection(connectionString);
        unrelated.Open();
        using var verify = unrelated.CreateCommand();
        verify.CommandText = "SELECT value FROM preserved;";
        Assert.Equal("still-here", verify.ExecuteScalar());
    }
}
