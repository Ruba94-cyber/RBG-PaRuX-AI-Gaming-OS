using Microsoft.Data.Sqlite;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class HistoryRecoveryRetainedSelectionTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-retained-recovery-");

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"IsIncognito\":false}")]
    public void Latest_hidden_only_snapshot_cannot_shadow_ordinary_history(string retained)
    {
        string ordinary = Snapshot("history-2026-01-01.db", retained);
        string hidden = Snapshot("history-2026-01-02.db", "{\"IsIncognito\":true}",
            "{\"isIncognito\":false}", "{\"IsIncognito\":null}",
            "{\"IsIncognito\":false,\"IsIncognito\":false}", "[]", "{");
        string unknown = Create("history-2026-01-03.db",
            "CREATE TABLE conversations (id TEXT); INSERT INTO conversations VALUES ('fixture');");
        byte[] source = File.ReadAllBytes(hidden);
        string ignoredStage = Path.Combine(_fixture.FullName, "ignored.pending");

        Assert.Null(HistoryBackupSafety.MostRecentUsableSnapshot([hidden, unknown]));
        Assert.Equal(ordinary, HistoryBackupSafety.MostRecentUsableSnapshot([hidden, unknown, ordinary]));
        Assert.Throws<IOException>(() => HistoryBackupSafety.StageRecoverySnapshot(hidden, ignoredStage));
        Assert.False(File.Exists(ignoredStage));
        Assert.Equal(source, File.ReadAllBytes(hidden));
        // Backup retention and archive promotion retain their original semantics.
        Assert.True(HistoryBackupSafety.IsUsableSnapshot(hidden));
    }

    [Fact]
    public void Ordinary_recovery_still_stages_and_mixed_backup_is_not_claimed_sanitized()
    {
        string ordinary = Snapshot("history-2026-01-01.db", "{}");
        string mixed = Snapshot("history-2026-01-02.db", "{\"IsIncognito\":true}", "{\"IsIncognito\":false}");
        Assert.Equal(mixed, HistoryBackupSafety.MostRecentUsableSnapshot([ordinary, mixed]));
        string stage = Path.Combine(_fixture.FullName, "ordinary.pending");
        HistoryBackupSafety.StageRecoverySnapshot(ordinary, stage);
        using var recovery = new SqliteConnection("Data Source=" + stage + ";Mode=ReadOnly;Pooling=False");
        recovery.Open();
        Assert.Equal(1L, HistoryBackupSafety.CountRows(recovery));
    }

    private string Snapshot(string name, params string[] documents)
    {
        string path = Create(name, "CREATE TABLE conversations (id TEXT PRIMARY KEY, document_json TEXT NOT NULL);");
        using var connection = new SqliteConnection("Data Source=" + path + ";Pooling=False");
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO conversations VALUES ($id, $document);";
        var id = insert.Parameters.Add("$id", SqliteType.Text);
        var document = insert.Parameters.Add("$document", SqliteType.Text);
        foreach (string value in documents)
        {
            id.Value = Guid.NewGuid().ToString("N");
            document.Value = value;
            insert.ExecuteNonQuery();
        }
        return path;
    }

    private string Create(string name, string sql)
    {
        string path = Path.Combine(_fixture.FullName, name);
        using var connection = new SqliteConnection("Data Source=" + path + ";Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
        return path;
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
