using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("Fresh repository receipt")]
public sealed class SemanticLegacySyncIntentFenceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-legacy-sync-intent-");
    private string State => Path.Combine(_temp.FullName, "state");
    private string Repository => Path.Combine(_temp.FullName, "repo");
    private const string Alias = "main-alias";
    private const string FileName = "calc.ts";
    private const string Before = "export function Total() { return 7; }";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Restored_graph_without_witness_cannot_reopen_legacy_sync(bool finalized, bool forceFull)
    {
        var graph = new ContextGraphStore(State);
        var service = Register(graph);
        using var backup = OpenBackup(graph);
        graph.CreateEntity(new CreateContextEntityRequest { EntityType = "project", Name = "Unrelated" });
        string prePublication = Path.Combine(_temp.FullName, "before.db");
        graph.BackupDatabaseTo(prePublication);
        var prepared = Prepare();
        var intent = Reserve(service, prepared);
        Assert.Equal(intent.PublicationId,
            service.TryPublishReservedFreshGraph(backup.Backups, intent, prepared, default)!.PublicationId);
        if (finalized)
            Assert.True(service.TryFinalizeReservedFreshManifest(backup.Backups, intent, prepared, default));

        graph.ReplaceDatabaseFile(prePublication);
        Assert.False(backup.Backups.VerifyFreshRepoProjection(prepared, intent.PublicationId, default));
        graph.CreateEntity(new CreateContextEntityRequest
        {
            EntityType = "file", Name = "Restored owner row",
            Source = RepoIndexService.RepoScope(Repository) + FileName
        });
        using (var data = OpenSemantic())
        using (var command = data.CreateCommand())
        {
            command.CommandText = "INSERT INTO semantic_pending(alias,relative_path) VALUES ('main-alias','legacy-pending.ts');";
            command.ExecuteNonQuery();
        }
        string beforeManifest = SemanticSnapshot();
        Assert.Equal(finalized ? 1 : 0, service.ListRepositories().Single().IndexedFiles);
        Assert.Equal(finalized, service.ListRepositories().Single().LastSyncedUtc != null);
        string beforeGraph = GraphSnapshot(graph);
        File.WriteAllText(Path.Combine(Repository, FileName), "export function Changed() { return 8; }");

        var refused = Assert.Throws<SemanticIndexV2Service.FreshIntentOwnsLegacySyncException>(() =>
            service.Sync(new SemanticIndexSyncRequest { Aliases = [Alias.ToUpperInvariant()], ForceFull = forceFull }));
        Assert.Equal("Legacy sync cannot change this repository while a reserved publication exists.", refused.Message);
        Assert.Equal(beforeManifest, SemanticSnapshot());
        Assert.Equal(beforeGraph, GraphSnapshot(graph));

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            service.Sync(new SemanticIndexSyncRequest { Aliases = [Alias], ForceFull = forceFull }, stop.Token));
        Assert.Equal(beforeManifest, SemanticSnapshot());
        Assert.Equal(beforeGraph, GraphSnapshot(graph));
    }

    [Fact]
    public void Intent_reserved_after_scan_still_refuses_before_pending_or_graph_changes()
    {
        var graph = new ContextGraphStore(State);
        var maker = Register(graph);
        var prepared = Prepare();
        string? journalAtFence = null;
        var service = new SemanticIndexV2Service(State, NewIndex(graph))
        {
            BeforePublishForTests = () =>
            {
                Reserve(maker, prepared);
                journalAtFence = SemanticSnapshot();
            }
        };
        Assert.Throws<SemanticIndexV2Service.FreshIntentOwnsLegacySyncException>(() =>
            service.Sync(new SemanticIndexSyncRequest { Aliases = [Alias] }));
        Assert.NotNull(journalAtFence);
        Assert.Equal(journalAtFence, SemanticSnapshot());
        Assert.False(File.Exists(Path.Combine(State, "context-graph.db")));
    }

    [Fact]
    public void No_intent_legacy_sync_can_build_and_force_a_rebuild()
    {
        var graph = new ContextGraphStore(State);
        var service = Register(graph);
        Assert.True(Assert.Single(service.Sync(new SemanticIndexSyncRequest { Aliases = [Alias] }).Repositories).FullRebuild);
        File.WriteAllText(Path.Combine(Repository, FileName), "export function Latest() { return 1; }");
        Assert.True(Assert.Single(service.Sync(new SemanticIndexSyncRequest
            { Aliases = [Alias], ForceFull = true }).Repositories).FullRebuild);
        Assert.Contains(graph.ExportSnapshot().Entities, entity => entity.Name == "Latest");
        Assert.NotNull(service.ListRepositories().Single().LastSyncedUtc);
        Assert.DoesNotContain(graph.ExportSnapshot().Entities, entity => entity.Name == "Total");
    }

    private SemanticIndexV2Service Register(ContextGraphStore graph)
    {
        Directory.CreateDirectory(State);
        Directory.CreateDirectory(Repository);
        File.WriteAllText(Path.Combine(Repository, FileName), Before);
        var service = new SemanticIndexV2Service(State, NewIndex(graph));
        service.Register(new RegisterSemanticRepositoryRequest { Alias = Alias, RepositoryRoot = Repository });
        return service;
    }

    private static RepoIndexService NewIndex(ContextGraphStore graph) => new(graph)
    {
        GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int CommitCount, long LastCommitUnix)>()
    };

    private RepoIndexStageEvidence.PreparedRepoProjection Prepare()
    {
        RepoIndexStageEvidence.InputFile[] inputs = [new(FileName, System.Text.Encoding.UTF8.GetBytes(Before))];
        string digest = RepoIndexStageEvidence.Build(Repository, inputs, default).SnapshotSha256;
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(Repository, inputs, digest, default);
    }

    private static SemanticIndexV2Service.FreshIntent Reserve(SemanticIndexV2Service service,
        RepoIndexStageEvidence.PreparedRepoProjection prepared)
    {
        var captured = service.CaptureFreshRegistration(Alias, default)!;
        var manifest = prepared.Sources.Select(file =>
            new SemanticIndexV2Service.FreshManifestEntry(file.RelativePath, file.LengthBytes, 42, file.Sha256)).ToArray();
        return Assert.IsType<SemanticIndexV2Service.FreshIntent>(
            service.ReserveFreshIntent(captured, prepared, manifest, default));
    }

    private BackupResilienceTests.Instance OpenBackup(ContextGraphStore graph) => BackupResilienceTests.Build(State,
        Directory.CreateDirectory(Path.Combine(State, "client")).FullName,
        Directory.CreateDirectory(Path.Combine(State, "models")).FullName, graph);

    private static string GraphSnapshot(ContextGraphStore graph)
    {
        var rows = graph.ExportSnapshot();
        return JsonSerializer.Serialize(new { rows.Entities, rows.Relations });
    }

    private string SemanticSnapshot()
    {
        using var db = OpenSemantic();
        using var read = db.CreateCommand();
        read.CommandText = @"SELECT
(SELECT quote(last_synced_utc) FROM semantic_repositories WHERE alias='main-alias') || '|' ||
coalesce((SELECT group_concat(relative_path||':'||length_bytes||':'||last_write_ticks||':'||sha256)
    FROM semantic_files WHERE alias='main-alias'),'') || '|' ||
coalesce((SELECT group_concat(relative_path) FROM semantic_pending WHERE alias='main-alias'),'') || '|' ||
(SELECT publication_id||':'||manifest_sha256 FROM semantic_fresh_intents WHERE alias='main-alias');";
        return Assert.IsType<string>(read.ExecuteScalar());
    }

    private SqliteConnection OpenSemantic()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(State, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public void Dispose()
    {
        foreach (string file in new[] { "semantic-index-v2.db", "context-graph.db" })
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, file));
        _temp.Delete(recursive: true);
    }
}
