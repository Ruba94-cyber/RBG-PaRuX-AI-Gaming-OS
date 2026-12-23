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

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(_root, recursive: true); } catch { }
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
            cmd.CommandText = "INSERT INTO conversations VALUES ($id, 'Test', '2026-11-01', '2026-11-01', $document);";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", i.ToString());
            cmd.Parameters.AddWithValue("$document", System.Text.Json.JsonSerializer.Serialize(new
            {
                Id = i.ToString(),
                Messages = new[] { new { Id = "message-fixture", Content = "Synthetic history" } },
                IsIncognito = false
            }));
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
        write.CommandText = "INSERT INTO conversations VALUES ($id, 'Pending', '2026-11-01', '2026-11-01', $document);";
        write.Parameters.AddWithValue("$id", chat);
        write.Parameters.AddWithValue("$document", System.Text.Json.JsonSerializer.Serialize(new
        {
            Id = chat,
            Messages = new[] { new { Role = "user", Content = "Committed WAL fixture" } },
            IsIncognito = false
        }));
        write.ExecuteNonQuery();
        LocalStoryboardRenderArchive.EnsureSchema(source);
        var ticket = new StoryRenderResumeTicket(Guid.NewGuid().ToString("N"), new string('a', 64),
            [Guid.NewGuid().ToString("N")], true);
        Assert.True(LocalStoryboardRenderArchive.Save(source, chat, ticket));
        Assert.True(File.Exists(backup + "-wal"));
        byte[] sourceBytes = ReadShared(backup);
        byte[] sourceWalBytes = ReadShared(backup + "-wal");

        HistoryBackupSafety.StageRecoverySnapshot(backup, staging);

        Assert.Equal(sourceBytes, ReadShared(backup));
        Assert.Equal(sourceWalBytes, ReadShared(backup + "-wal"));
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
    private static readonly DateTime RetentionToday = new(2026, 11, 19, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Daily_retention_never_counts_empty_corrupt_future_or_nondaily_sqlite_as_live_backup()
    {
        string good = Snapshot("history-2026-11-01.db", 1);
        for (int date = 2; date <= 9; date++) Snapshot($"history-2026-11-{date:00}.db", 0);
        File.WriteAllText(Path.Combine(_root, "history-2026-11-10.db"), "Corrupt fixture");
        Snapshot("history-2026-11-39.db", 1);
        Snapshot("history-2026-11-20.db", 1);
        Snapshot("history-2026-11-11.db.previous-preserved.db", 1);
        Snapshot("history-2026-11-12.db.pending-fixture", 1);
        Assert.Empty(Obsolete());
        Assert.True(HistoryBackupSafety.IsUsableSnapshot(good));
    }

    [Fact]
    public void Retention_only_offers_old_complete_ordinary_daily_backups_after_seven_distinct_verified_days()
    {
        string oldest = Snapshot("history-2026-11-01.db", 1);
        for (int date = 2; date <= 8; date++) Snapshot($"history-2026-11-{date:00}.db", 1);
        string empty = Snapshot("history-2026-11-03.db.previous-empty.db", 0);
        string malformed = Snapshot("history-2026-11-99.db", 1);
        string tomorrow = Snapshot("history-2026-11-20.db", 1);
        string unrelated = Snapshot("history-2026-11-18.db", 1);
        File.WriteAllText(unrelated + "-journal", "Incomplete DB fixture");
        var result = Obsolete();
        Assert.Equal(new[] { oldest }, result);
        Assert.True(File.Exists(oldest)); // selection alone never deletes
        Assert.True(File.Exists(unrelated + "-journal"));
        Assert.True(File.Exists(empty));
        Assert.True(File.Exists(malformed));
        Assert.True(File.Exists(tomorrow));
    }

    [Fact]
    public void A_shadowed_or_redirected_pool_cannot_earn_or_publish_pruning_authority()
    {
        if (!OperatingSystem.IsLinux()) return; // Windows real reparse/ACL acceptance is separate.
        string oldest = Snapshot("history-2026-11-01.db", 1);
        for (int date = 2; date <= 7; date++) Snapshot($"history-2026-11-{date:00}.db", 1);
        string linkedTarget = Snapshot("not-an-exported-daily.db", 1);
        File.CreateSymbolicLink(Path.Combine(_root, "history-2026-11-08.db"), linkedTarget);
        Assert.Empty(Obsolete());
        Assert.True(File.Exists(oldest) && File.Exists(linkedTarget));
    }

    [Fact]
    public void Unbounded_unverified_pools_leave_existing_snapshots_untouched()
    {
        string good = Snapshot("history-2026-11-01.db", 1);
        for (int day = 1; day <= 20; day++)
            for (int month = 1; month <= 4; month++)
                File.WriteAllBytes(Path.Combine(_root, $"history-2026-{month:00}-{day:00}.db"), []);
        Assert.Empty(Obsolete());
        Assert.True(HistoryBackupSafety.IsUsableSnapshot(good));
    }

    [Fact]
    public void A_healthy_sqlite_file_with_no_recoverable_chat_row_cannot_fill_retention_slots()
    {
        string oldest = Snapshot("history-2026-11-01.db", 1);
        for (int date = 2; date <= 6; date++) Snapshot($"history-2026-11-{date:00}.db", 1);
        string badJson = Snapshot("history-2026-11-07.db", 1);
        string badSchema = Snapshot("history-2026-11-08.db", 1);
        foreach (var (path, sql) in new[]
        {
            (badJson, "UPDATE conversations SET document_json='not a conversation';"),
            (badSchema, "DROP TABLE conversations; CREATE TABLE conversations(id TEXT); INSERT INTO conversations VALUES('fixture');")
        })
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var write = db.CreateCommand();
            write.CommandText = sql;
            write.ExecuteNonQuery();
        }
        Assert.Empty(Obsolete());
        Assert.True(File.Exists(oldest) && File.Exists(badJson) && File.Exists(badSchema));
    }

    [Fact]
    public void Retention_requires_exact_nonempty_ordinary_chat_identity_before_counting_a_survivor()
    {
        string oldest = Snapshot("history-2026-11-01.db", 1);
        for (int date = 2; date <= 7; date++) Snapshot($"history-2026-11-{date:00}.db", 1);
        string candidate = Snapshot("history-2026-11-08.db", 1);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = candidate, Pooling = false }.ToString());
        db.Open();
        foreach (string document in new[]
        {
            """{}""",
            """{"Id":"1","Messages":[{}],"IsIncognito":false}""",
            """{"Id":"","Messages":[{}],"IsIncognito":false}""",
            """{"Id":"0","Messages":[],"IsIncognito":false}""",
            """{"Id":"0","Messages":[{}],"IsIncognito":true}""",
            """{"Id":"0","Messages":[{}],"IsIncognito":"false"}""",
            """{"Id":"0","Messages":[{}],"IsIncognito":null}""",
            """{"Id":"0","Messages":[{}],"IsIncognito":false,"isIncognito":true}""",
            """{"Id":"0","Messages":[{}],"IsIncognito":false,"IsIncognito":true}"""
        })
        {
            using var write = db.CreateCommand();
            write.CommandText = "UPDATE conversations SET document_json=$document;";
            write.Parameters.AddWithValue("$document", document);
            write.ExecuteNonQuery();
            Assert.Empty(Obsolete());
            Assert.True(File.Exists(oldest) && File.Exists(candidate));
        }
    }

    [Fact]
    public void The_normal_sqlite_backup_writer_produces_eligible_daily_retention_snapshots()
    {
        string live = Snapshot("fixture-live.db", 2);
        using (var source = HistoryBackupSafety.CreateLiveConnection(live))
        {
            source.Open();
            using var journal = source.CreateCommand();
            journal.CommandText = "PRAGMA journal_mode=WAL;";
            journal.ExecuteScalar();
            for (int day = 1; day <= 8; day++)
            {
                using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = Path.Combine(_root, $"history-2026-11-{day:00}.db"), Pooling = false }.ToString());
                copy.Open();
                source.BackupDatabase(copy);
            }
        }

        Assert.Equal(new[] { Path.Combine(_root, "history-2026-11-01.db") }, Obsolete());
    }

    [Fact]
    public void Overlarge_daily_files_make_the_bounded_retention_plan_conservative()
    {
        string oldest = Snapshot("history-2026-11-01.db", 1);
        for (int date = 2; date <= 8; date++) Snapshot($"history-2026-11-{date:00}.db", 1);
        string large = Path.Combine(_root, "history-2026-11-18.db");
        using (var sparse = File.Create(large)) sparse.SetLength(257L * 1024 * 1024);
        Assert.Empty(Obsolete());
        Assert.True(File.Exists(oldest));
        Assert.Equal(257L * 1024 * 1024, new FileInfo(large).Length);
    }

    [Fact]
    public void Only_the_exact_windows_handle_is_eligible_and_there_is_no_path_delete_fallback()
    {
        const string relative = "src/PaRuX.App/Services/HistoryBackupSafety.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("internal static void PruneReviewedDailyRetention", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string body = source[start..source.IndexOf("private static SafeFileHandle? OpenRetentionHandle", start, StringComparison.Ordinal)];
        Assert.Contains("!OperatingSystem.IsWindows()", body);
        Assert.Contains("plan.Keep.Select(file => file.Identity).Distinct()", body);
        Assert.Contains("survivorLeases.Add(lease)", body);
        Assert.Contains("MatchesRetainedFile(survivor, lease)", body);
        int recheck = body.IndexOf("RevalidateRetentionFile(plan.Keep[i], survivorLeases[i]", StringComparison.Ordinal);
        int revisitObsolete = body.IndexOf("ReadRetentionDigest(lease, obsolete.Size)", StringComparison.Ordinal);
        int delete = body.IndexOf("SetFileInformationByHandle", StringComparison.Ordinal);
        Assert.True(body.IndexOf("survivorLeases.Add(lease)", StringComparison.Ordinal) < recheck);
        Assert.True(recheck > 0 && recheck < revisitObsolete && revisitObsolete < delete);
        Assert.Contains("return UsableStandaloneDailyFile(snapshot.Path) && MatchesRetainedFile(snapshot, lease)", body);
        Assert.Contains("availableProbeBytes -= snapshot.Size", body);
        Assert.Contains("MatchesRetainedFile(obsolete, lease)", body);
        Assert.Contains("SetFileInformationByHandle(lease,", body);
        Assert.DoesNotContain("File.Delete(", body);
        string history = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "HistoryStore.cs"));
        Assert.Contains("HistoryBackupSafety.PruneReviewedDailyRetention(", history);
        Assert.Contains("HistoryBackupSafety.PlanDailyRetention(AppPaths.BackupsDir, DateTime.UtcNow)", history);
    }

    private string[] Obsolete()
    {
        // Comparator for the production wildcard ranking before the fix.
        const System.Reflection.BindingFlags staticNonpublic =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var plan = typeof(HistoryBackupSafety).GetMethod("PlanDailyRetention", staticNonpublic);
        if (plan is null) return new DirectoryInfo(_root).GetFiles("history-????-??-??.db")
            .OrderByDescending(file => file.Name).Skip(7).Select(file => file.FullName).ToArray();
        object result = plan.Invoke(null, [_root, RetentionToday])!;
        var entries = (System.Collections.IEnumerable)result.GetType().GetProperty("Obsolete")!.GetValue(result)!;
        return entries.Cast<object>().Select(entry => (string)entry.GetType().GetProperty("Path")!.GetValue(entry)!).ToArray();
    }

}
