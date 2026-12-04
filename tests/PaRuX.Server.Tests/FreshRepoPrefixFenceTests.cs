using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("Fresh repository receipt")]
public sealed class FreshRepoPrefixFenceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-fresh-prefix-");
    private string State => Path.Combine(_temp.FullName, "state");

    [Fact]
    public void Legacy_database_without_publication_table_still_removes_only_existing_scope()
    {
        Directory.CreateDirectory(State);
        var graph = new ContextGraphStore(State);
        string scope = RepoIndexService.RepoScope(Path.Combine(_temp.FullName, "legacy"));
        AddLegacyFile(graph, scope);
        Assert.Equal(ContextGraphStore.PrefixDeletionOutcome.Removed, graph.DeleteSourcePrefix(scope));
        Assert.Equal(ContextGraphStore.PrefixDeletionOutcome.NoRows, graph.DeleteSourcePrefix(scope));
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(State, "context-graph.db"), Pooling = false,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
        }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='repo_fresh_publications';";
        Assert.Equal(0L, sql.ExecuteScalar());
    }

    [Fact]
    public void Fresh_witness_blocks_exact_containing_and_partial_prefix_deletions_but_not_unrelated_legacy()
    {
        Directory.CreateDirectory(State);
        var graph = new ContextGraphStore(State);
        var index = new RepoIndexService(graph);
        using var app = OpenBackup(graph);
        string selected = _temp.CreateSubdirectory("work").FullName;
        var prepared = Prepare(selected);
        var receipt = Assert.IsType<ContextGraphStore.FreshRepoPublication>(
            app.Backups.TryPublishFreshRepoProjection(prepared, default));
        var user = graph.CreateEntity(new CreateContextEntityRequest { EntityType = "project", Name = "Owner note" });
        var owned = graph.ExportSnapshot().Entities.First(row => row.EntityType == "file");
        graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = user.Id, ToEntityId = owned.Id, RelationType = "REFERENCES", Source = "user:note"
        });
        string before = Snapshot(graph);

        Assert.Equal(ContextGraphStore.PrefixDeletionOutcome.Protected, graph.DeleteSourcePrefix(receipt.Scope));
        Assert.Equal(ContextGraphStore.PrefixDeletionOutcome.Protected, graph.DeleteSourcePrefix("repo-index:"));
        Assert.Equal(ContextGraphStore.PrefixDeletionOutcome.Protected, graph.DeleteSourcePrefix(receipt.Scope + "calc.ts"));
        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() => index.RemoveRepositoryIndex(selected));
        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() => index.IndexRepository(selected));
        Assert.Equal(before, Snapshot(graph));

        string legacy = _temp.CreateSubdirectory("work-other").FullName;
        string legacyScope = RepoIndexService.RepoScope(legacy);
        AddLegacyFile(graph, legacyScope);
        Assert.Equal(ContextGraphStore.PrefixDeletionOutcome.Removed, graph.DeleteSourcePrefix(legacyScope));
        Assert.Equal(ContextGraphStore.PrefixDeletionOutcome.NoRows, graph.DeleteSourcePrefix(legacyScope));
        Assert.Equal(before, Snapshot(graph));
    }

    [Fact]
    public void Prune_preserves_a_witnessed_old_worktree_and_counts_only_the_unprotected_deleted_worktree()
    {
        Directory.CreateDirectory(State);
        var graph = new ContextGraphStore(State);
        var index = new RepoIndexService(graph);
        using var app = OpenBackup(graph);
        DirectoryInfo worktrees = _temp.CreateSubdirectory(".parux-agents");
        string protectedRoot = worktrees.CreateSubdirectory("oldest-protected").FullName;
        var prepared = Prepare(protectedRoot);
        var receipt = Assert.IsType<ContextGraphStore.FreshRepoPublication>(
            app.Backups.TryPublishFreshRepoProjection(prepared, default));

        DateTime now = DateTime.UtcNow;
        Directory.SetLastWriteTimeUtc(protectedRoot, now.AddDays(-10));
        string oldLegacy = "";
        for (int i = 0; i < 7; i++)
        {
            string root = worktrees.CreateSubdirectory("legacy-" + i).FullName;
            Directory.SetLastWriteTimeUtc(root, now.AddDays(-8 + i));
            string scope = RepoIndexService.RepoScope(root);
            if (i == 0) oldLegacy = scope;
            AddLegacyFile(graph, scope);
        }

        Assert.Equal(1, index.PruneStaleAgentWorktreeScopes(_temp.FullName, now.AddHours(1)));
        Assert.True(app.Backups.VerifyFreshRepoProjection(prepared, receipt.PublicationId, default));
        Assert.Empty(graph.ListEntitiesBySourcePrefix("file", oldLegacy));
        Assert.Equal(7, graph.ListEntities("file").Count); // one witnessed and six retained legacy.
    }

    private BackupResilienceTests.Instance OpenBackup(ContextGraphStore graph) => BackupResilienceTests.Build(State,
        _temp.CreateSubdirectory("client").FullName, _temp.CreateSubdirectory("models").FullName, graph);

    private static string Snapshot(ContextGraphStore graph)
    {
        var rows = graph.ExportSnapshot();
        return JsonSerializer.Serialize(new { rows.Entities, rows.Relations });
    }

    private static void AddLegacyFile(ContextGraphStore graph, string scope) =>
        graph.CreateEntity(new CreateContextEntityRequest { EntityType = "file", Name = "Legacy", Source = scope + "legacy.ts" });

    private static RepoIndexStageEvidence.PreparedRepoProjection Prepare(string root)
    {
        RepoIndexStageEvidence.InputFile[] files =
            [new("calc.ts", "export function Total() { return 9; }"u8.ToArray())];
        string digest = RepoIndexStageEvidence.Build(root, files, default).SnapshotSha256;
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(root, files, digest, default);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
        _temp.Delete(recursive: true);
    }
}
