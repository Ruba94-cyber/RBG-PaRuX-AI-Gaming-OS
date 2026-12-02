using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VisualApprovalSemanticSqliteLiteralPathTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-visual-paths-" + Guid.NewGuid().ToString("N"));
    private string State => Path.Combine(_root, "Dati locali; città");
    private string GraphState => Path.Combine(_root, "graph");

    [Fact]
    public void Visual_snapshot_backup_restore_and_retention_use_the_literal_paths()
    {
        var visuals = new VisualContextV2Store(State);
        VisualSnapshotDto user = visuals.CreateSnapshot(SnapshotRequest("user"));
        VisualSnapshotDto generated = visuals.CreateSnapshot(SnapshotRequest("ui-verification"));
        string backupDirectory = Path.Combine(_root, "Copie locali; lunedì");
        Directory.CreateDirectory(backupDirectory);
        string backup = Path.Combine(backupDirectory, "Evidenze; résumé.db");
        visuals.BackupDatabaseTo(backup);

        using (var saved = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backup,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ConnectionString))
        {
            Assert.True(File.Exists(backup));
            saved.Open();
            using SqliteCommand command = saved.CreateCommand();
            command.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", (string?)command.ExecuteScalar());
        }

        Assert.True(visuals.DeleteSnapshot(user.Id));
        visuals.ReplaceDatabaseFile(backup);

        var retention = new VisualContextRetentionService(State, maximumAge: TimeSpan.FromHours(1));
        Assert.Equal(1, retention.GetStatus().CurrentGeneratedSnapshots);
        VisualContextRetentionStatus result = retention.PruneGeneratedEvidence(generated.CreatedUtc.AddHours(2));
        Assert.Equal(1, result.DeletedSnapshots);
        Assert.False(result.ExplicitSnapshotsAutoDeleted);

        var reopened = new VisualContextV2Store(State);
        Assert.Equal(user.Sha256, reopened.GetSnapshot(user.Id)?.Sha256);
        Assert.Null(reopened.GetSnapshot(generated.Id));
    }

    [Fact]
    public void Approval_opens_the_literal_task_database_but_does_not_advance_an_ordinary_task()
    {
        // This test only evaluates a conditional database write. No scheduler or computer-use actions are invoked.
        var store = new TaskStore(State);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = "Summarize the project notes" });
        var approvals = new RemoteComputerUseApprovalService(State);

        Assert.Equal(RemoteComputerUseApprovalResult.NotPending, approvals.ApproveOnce(task.Id, "fixture-device"));
        Assert.Equal(AgentTaskStatus.Queued, new TaskStore(State).Get(task.Id)?.Status);
    }

    [Fact]
    public void Semantic_index_reopens_the_literal_registration_database_after_a_local_sync()
    {
        string repository = Path.Combine(_root, "Progetto locale; résumé");
        Directory.CreateDirectory(repository);
        File.WriteAllText(Path.Combine(repository, "Sample.cs"), "public sealed class ProjectNotes { }");
        var index = new RepoIndexService(new ContextGraphStore(GraphState));
        var service = new SemanticIndexV2Service(State, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repository });

        SemanticRepositorySyncResult sync = Assert.Single(service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = ["fixture"]
        }).Repositories);
        Assert.Equal(1, sync.IndexedFiles);
        Assert.True(File.Exists(Path.Combine(State, "semantic-index-v2.db")));

        var restarted = new SemanticIndexV2Service(State, index);
        SemanticRepositoryRegistrationDto registration = Assert.Single(restarted.ListRepositories());
        Assert.Equal("fixture", registration.Alias);
        Assert.Equal(repository, registration.RepositoryRoot);
        Assert.Equal(1, registration.IndexedFiles);
    }

    private static CreateVisualSnapshotRequest SnapshotRequest(string source) => new()
    {
        Scope = "workspace",
        ScopeId = "isolated-fixture",
        Label = "Synthetic image",
        Source = source,
        FileName = "fixture.png",
        MediaType = "image/png",
        // A PNG signature is enough for the media-type check; no authored or captured screen content is used.
        Base64Data = "iVBORw0KGgo="
    };

    public void Dispose()
    {
        foreach (string file in new[] { "visual-context-v2.db", "orchestrator.db", "semantic-index-v2.db" })
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, file));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(GraphState, "context-graph.db"));
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best-effort cleanup of the disposable fixture */ }
        catch (UnauthorizedAccessException) { /* best-effort cleanup of the disposable fixture */ }
    }
}
