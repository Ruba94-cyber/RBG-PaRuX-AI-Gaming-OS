using Microsoft.Data.Sqlite;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Pure SQLite fixtures in a private temp folder: never touch a
/// real user's desktop history or restore anything implicitly.</summary>
public sealed class HistoryBackupSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "parux-chat-history-safety-" + Guid.NewGuid().ToString("N"));

    public HistoryBackupSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Snapshot(string name, int rows)
    {
        string path = Path.Combine(_root, name);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false
        }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"CREATE TABLE conversations (
            id TEXT PRIMARY KEY,
            title TEXT NOT NULL,
            created_utc TEXT NOT NULL,
            updated_utc TEXT NOT NULL,
            document_json TEXT NOT NULL
        );";
        cmd.ExecuteNonQuery();
        for (int i = 0; i < rows; i++)
        {
            cmd.CommandText = "INSERT INTO conversations VALUES ($id, 'Test', '2026-11-01', '2026-11-01', '{\"messages\":[]}');";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", i.ToString());
            cmd.ExecuteNonQuery();
        }
        return path;
    }

    [Fact]
    public void Live_history_uses_the_exact_path_and_retains_data_after_reopen()
    {
        string dir = Directory.CreateDirectory(Path.Combine(_root, "Portable; dati 日本語")).FullName;
        string path = Path.Combine(dir, "history; 01.db");
        using (var live = HistoryBackupSafety.CreateLiveConnection(path))
        {
            var settings = new SqliteConnectionStringBuilder(live.ConnectionString);
            Assert.Equal(path, settings.DataSource);
            Assert.Equal(SqliteOpenMode.ReadWriteCreate, settings.Mode);
            Assert.Equal(SqliteCacheMode.Shared, settings.Cache);
            live.Open();
            using var write = live.CreateCommand();
            write.CommandText = "CREATE TABLE conversations (id TEXT); INSERT INTO conversations VALUES ('local')";
            write.ExecuteNonQuery();
        }

        using var reopened = HistoryBackupSafety.CreateLiveConnection(path);
        reopened.Open();
        Assert.Equal(1L, HistoryBackupSafety.CountRows(reopened));
        Assert.Equal(new[] { path }, Directory.GetFiles(dir));
    }

    [Theory]
    [InlineData(11, true)]    // SQLITE_CORRUPT
    [InlineData(26, true)]    // SQLITE_NOTADB
    [InlineData(267, true)]   // SQLITE_CORRUPT_VTAB (extended)
    [InlineData(5, false)]    // SQLITE_BUSY: another writer is active
    [InlineData(6, false)]    // SQLITE_LOCKED: wait/report, never quarantine
    [InlineData(10, false)]   // SQLITE_IOERR: filesystem issue
    [InlineData(13, false)]   // SQLITE_FULL: full disk
    [InlineData(8, false)]    // SQLITE_READONLY
    [InlineData(1, false)]    // SQLITE_ERROR: schema or query error
    [InlineData(0, false)]
    public void Auto_recovery_runs_only_for_real_corruption_not_transient_sqlite_failures(
        int code, bool expected)
    {
        Assert.Equal(expected, HistoryBackupSafety.IsCorruptionErrorCode(code));
    }

    [Fact]
    public void Empty_and_corrupt_daily_copies_are_never_selected_for_recovery()
    {
        string older = Snapshot("history-2026-11-04.db", 3);
        string empty = Snapshot("history-2026-11-05.db", 0);
        string corrupt = Path.Combine(_root, "history-2026-11-06.db");
        File.WriteAllBytes(corrupt, new byte[] { 1, 2, 3, 4, 5 });

        Assert.True(HistoryBackupSafety.IsUsableSnapshot(older));
        Assert.False(HistoryBackupSafety.IsUsableSnapshot(empty));
        Assert.False(HistoryBackupSafety.IsUsableSnapshot(corrupt));
        Assert.Equal(older, HistoryBackupSafety.MostRecentUsableSnapshot(new[]
        {
            older, empty, corrupt
        }));
    }

    [Fact]
    public void Recovery_copies_committed_wal_history_but_excludes_stale_local_story_work()
    {
        string backup = Snapshot("history-2026-11-07.db", 1);
        string staging = Path.Combine(_root, "recovery.pending");
        using var source = HistoryBackupSafety.CreateLiveConnection(backup);
        source.Open();
        using var write = source.CreateCommand();
        write.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
        write.ExecuteNonQuery();
        string chat = Guid.NewGuid().ToString("N");
        write.CommandText = "INSERT INTO conversations VALUES ($id, 'Pending', '2026-11-01', '2026-11-01', '{}');";
        write.Parameters.AddWithValue("$id", chat);
        write.ExecuteNonQuery();
        LocalStoryboardRenderArchive.EnsureSchema(source);
        var ticket = new StoryRenderResumeTicket(Guid.NewGuid().ToString("N"), new string('a', 64),
            [Guid.NewGuid().ToString("N")], true);
        Assert.True(LocalStoryboardRenderArchive.Save(source, chat, ticket));
        Assert.True(File.Exists(backup + "-wal"));
        byte[] sourceBytes = File.ReadAllBytes(backup);

        HistoryBackupSafety.StageRecoverySnapshot(backup, staging);

        Assert.Equal(sourceBytes, File.ReadAllBytes(backup));
        Assert.Equal(ticket.AttemptId, LocalStoryboardRenderArchive.Read(source, chat)?.AttemptId);
        Assert.False(File.Exists(staging + "-wal"));
        Assert.False(File.Exists(staging + "-shm"));
        using var recovered = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = staging, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        recovered.Open();
        Assert.Equal(2L, HistoryBackupSafety.CountRows(recovered));
        using var check = recovered.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='local_story_render_resume';";
        Assert.Equal(0L, check.ExecuteScalar());
    }

    [Fact]
    public void Recovery_neither_replaces_an_occupied_staging_path_nor_stages_corrupt_history()
    {
        string backup = Snapshot("history-2026-11-08.db", 1);
        string occupied = Path.Combine(_root, "occupied.pending");
        File.WriteAllText(occupied, "preexisting fixture");
        Assert.Throws<IOException>(() => HistoryBackupSafety.StageRecoverySnapshot(backup, occupied));
        Assert.Equal("preexisting fixture", File.ReadAllText(occupied));

        string corrupt = Path.Combine(_root, "corrupt.db");
        string absent = Path.Combine(_root, "not-created.pending");
        File.WriteAllBytes(corrupt, [1, 2, 3]);
        Assert.Throws<IOException>(() => HistoryBackupSafety.StageRecoverySnapshot(corrupt, absent));
        Assert.False(File.Exists(absent));
    }

    [Fact]
    public void Readiness_requires_real_rows_and_does_not_create_or_edit_a_snapshot()
    {
        string one = Snapshot("history-2026-11-01.db", 1);
        byte[] before = File.ReadAllBytes(one);
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = one, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        conn.Open();
        Assert.Equal(1L, HistoryBackupSafety.CountRows(conn));
        Assert.True(HistoryBackupSafety.IsUsableSnapshot(one));
        Assert.Equal(before, File.ReadAllBytes(one));
        Assert.Null(HistoryBackupSafety.MostRecentUsableSnapshot(Array.Empty<string>()));
    }

    [Fact]
    public void Promotion_never_overwrites_an_existing_healthy_chat_archive()
    {
        string healthy = Snapshot("history-2026-11-07.db", 3);
        string staging = Snapshot("history-2026-11-07.db.pending-new", 1);
        byte[] original = File.ReadAllBytes(healthy);

        Assert.False(HistoryBackupSafety.PromoteSnapshot(staging, healthy));
        Assert.Equal(original, File.ReadAllBytes(healthy));
        Assert.True(File.Exists(staging)); // caller decides whether to discard
    }

    [Fact]
    public void Promotion_preserves_the_invalid_prior_file_and_rejects_empty_candidates()
    {
        string daily = Snapshot("history-2026-11-07.db", 0);
        byte[] previous = File.ReadAllBytes(daily);
        string pending = Snapshot("history-2026-11-07.db.pending-good", 2);
        Assert.True(HistoryBackupSafety.PromoteSnapshot(pending, daily));
        Assert.True(HistoryBackupSafety.IsUsableSnapshot(daily));
        Assert.False(File.Exists(pending));

        string[] preserved = Directory.GetFiles(_root,
            "history-2026-11-07.db.previous-*.db");
        Assert.Single(preserved);
        Assert.Equal(previous, File.ReadAllBytes(preserved[0]));

        string invalid = Snapshot("history-2026-11-07.db.pending-empty", 0);
        Assert.Throws<IOException>(() => HistoryBackupSafety.PromoteSnapshot(invalid, daily));
        Assert.True(HistoryBackupSafety.IsUsableSnapshot(daily));
    }

    [Fact]
    public void Interrupted_daily_replacement_preserved_copy_can_be_recovered()
    {
        string prior = Snapshot("history-2026-11-06.db", 1);
        string original = Snapshot("history-2026-11-07.db", 2);
        string preserved = original + ".previous-20261107-120000-abc.db";
        File.Move(original, preserved); // simulate power loss after quarantine
        string newerUnverified = Snapshot("history-2026-11-08.db", 0);

        Assert.Equal(preserved, HistoryBackupSafety.MostRecentUsableSnapshot(new[]
        {
            prior, preserved, newerUnverified
        }));
    }

    [Fact]
    public void Canonical_daily_backup_takes_precedence_over_preserved_copy_of_same_day()
    {
        string liveDay = Snapshot("history-2026-11-07.db", 1);
        string preserved = Snapshot("history-2026-11-07.db.previous-20261107-090000-old.db", 3);
        string pending = Snapshot("history-2026-11-09.db.pending-new.db", 4);
        string badName = Snapshot("history-not-a-date.db", 5);
        Assert.Equal(liveDay, HistoryBackupSafety.MostRecentUsableSnapshot(new[]
        {
            pending, badName, preserved, liveDay
        }));
    }

    [Fact]
    public void A_newer_verified_nonempty_backup_wins_over_an_older_one()
    {
        string older = Snapshot("history-2026-10-31.db", 2);
        string newer = Snapshot("history-2026-11-02.db", 1);
        Assert.Equal(newer, HistoryBackupSafety.MostRecentUsableSnapshot(new[]
        {
            older, newer
        }));
    }
}
