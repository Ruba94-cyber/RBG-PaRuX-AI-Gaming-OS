using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Automation;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AutomationTaskRagSqliteLiteralPathTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-literal-stores-" + Guid.NewGuid().ToString("N"));
    private string State => Path.Combine(_root, "Dati locali; città");

    [Fact]
    public void Automation_round_trips_through_an_online_snapshot_with_literal_paths()
    {
        var store = new AutomationStore(State);
        AutomationDto saved = AddAutomation(store, "Morning report");
        string live = Path.Combine(State, "automations.db");
        string snapshot = SnapshotPath();
        store.BackupDatabaseTo(snapshot);
        AssertIntegrity(live);
        AssertIntegrity(snapshot);

        AutomationDto later = AddAutomation(store, "Afternoon report");
        Assert.Equal(2, store.List().Count);
        store.ReplaceDatabaseFile(snapshot);

        var reopened = new AutomationStore(State);
        Assert.Null(reopened.Get(later.Id));
        Assert.Equal(saved.Name, Assert.Single(reopened.List()).Name);
    }

    [Fact]
    public void Orchestrator_tasks_round_trip_through_an_online_snapshot_with_literal_paths()
    {
        var store = new TaskStore(State);
        AgentTaskDto saved = store.Create(new CreateAgentTaskRequest { Goal = "Summarize the project notes" });
        string live = Path.Combine(State, "orchestrator.db");
        string snapshot = SnapshotPath();
        store.BackupDatabaseTo(snapshot);
        AssertIntegrity(live);
        AssertIntegrity(snapshot);

        AgentTaskDto later = store.Create(new CreateAgentTaskRequest { Goal = "Review the draft" });
        Assert.Equal(2, store.List().Count);
        store.ReplaceDatabaseFile(snapshot);

        var reopened = new TaskStore(State);
        Assert.Null(reopened.Get(later.Id));
        Assert.Equal(saved.Goal, Assert.Single(reopened.List()).Goal);
    }

    [Fact]
    public void Rag_source_configuration_is_reopened_and_restored_at_the_literal_database_path()
    {
        var embeddings = new EmbeddingService(Path.Combine(_root, "no-installed-model"));
        var store = new RagStore(embeddings, State);
        string documents = Path.Combine(_root, "Appunti; résumé");
        Directory.CreateDirectory(documents);
        var added = store.AddSource(documents);
        List<RagSourceDto> exported = store.ListSources();
        AssertIntegrity(Path.Combine(State, "rag.db"));

        var reopened = new RagStore(embeddings, State);
        Assert.Equal(documents, Assert.Single(reopened.ListSources()).FolderPath);
        reopened.SetSourceEnabled(added.Id, false);
        Assert.False(Assert.Single(reopened.ListSources()).Enabled);
        // PaRuX carries RAG source configuration in backup, not the private document index database.
        reopened.ReplaceSources(exported);

        RagSourceDto restored = Assert.Single(new RagStore(embeddings, State).ListSources());
        Assert.Equal(added.Id, restored.Id);
        Assert.Equal(documents, restored.FolderPath);
        Assert.True(restored.Enabled);
    }

    private string SnapshotPath()
    {
        string folder = Path.Combine(_root, "Copie di sicurezza; archivio");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, "Istantanea; lunedì.db");
    }

    private static AutomationDto AddAutomation(AutomationStore store, string name) => store.Create(new CreateAutomationRequest
    {
        Name = name,
        TriggerType = AutomationTriggerType.Schedule,
        TriggerConfigJson = "{\"intervalSeconds\":3600}",
        ActionType = AutomationActionType.CreateAgentTask,
        ActionConfigJson = "{\"goalTemplate\":\"Summarize the notes\"}"
    });

    private static void AssertIntegrity(string path)
    {
        Assert.True(File.Exists(path), path);
        // Construct the fixture's independent read-only connection without the helper under test.
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ConnectionString);
        database.Open();
        using SqliteCommand command = database.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        Assert.Equal("ok", (string?)command.ExecuteScalar());
    }

    public void Dispose()
    {
        foreach (string file in new[] { "automations.db", "orchestrator.db", "rag.db" })
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, file));
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best-effort cleanup of the disposable fixture */ }
        catch (UnauthorizedAccessException) { /* best-effort cleanup of the disposable fixture */ }
    }
}
