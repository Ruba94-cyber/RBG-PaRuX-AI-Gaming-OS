using System.Reflection;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("Fresh repository receipt")]
public sealed class SemanticFreshManifestFinalizationTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-manifest-finalize-");
    private string Repository => Path.Combine(_temp.FullName, "repo");
    private string State => Path.Combine(_temp.FullName, "state");
    private const string Alias = "repo";

    [Theory]
    [InlineData("commit-error")]
    [InlineData("caller-stop")]
    public void Uncommitted_manifest_recovers_after_reopening_without_replacing_the_exact_graph(string interruption)
    {
        using var stop = new CancellationTokenSource();
        Directory.CreateDirectory(Repository);
        Directory.CreateDirectory(State);
        var graph = new ContextGraphStore(State);
        var prepared = Prepare();
        int reachedPrecommit = 0;
        var original = new SemanticIndexV2Service(State, new RepoIndexService(graph))
        {
            BeforeFreshManifestCommitForTests = () =>
            {
                reachedPrecommit++;
                var gate = typeof(ContextGraphStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.True(Monitor.IsEntered(gate.GetValue(graph)!));
                if (interruption == "caller-stop") stop.Cancel();
                else throw new IOException("Inert test failure at SQLite manifest commit boundary.");
            }
        };
        SemanticIndexV2Service.FreshIntent intent;
        string committedGraph;
        using (var app = OpenBackup(graph))
        {
            intent = ReserveAndPublish(original, app.Backups, prepared);
            committedGraph = ReadGraphIds();
            if (interruption == "caller-stop")
                Assert.ThrowsAny<OperationCanceledException>(() =>
                    original.TryFinalizeReservedFreshManifest(app.Backups, intent, prepared, stop.Token));
            else
                Assert.Throws<IOException>(() =>
                    original.TryFinalizeReservedFreshManifest(app.Backups, intent, prepared, stop.Token));
            Assert.Equal(1, reachedPrecommit);
            Assert.Equal("0|0|1", CurrentSemanticShape());
            Assert.Equal(committedGraph, ReadGraphIds());
            Assert.Equal(intent.PublicationId, original.InspectFreshIntent(intent.Registration, default)!.PublicationId);
        }

        // Dispose all request services and close scoped connection pools before reconstructing.
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "semantic-index-v2.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
        var reopenedGraph = new ContextGraphStore(State);
        using var reopenedApp = OpenBackup(reopenedGraph);
        var reopened = new SemanticIndexV2Service(State, new RepoIndexService(reopenedGraph));
        Assert.True(reopened.TryFinalizeReservedFreshManifest(reopenedApp.Backups, intent, Prepare(), default));
        Assert.Equal("2|1|1", CurrentSemanticShape());
        Assert.Equal(committedGraph, ReadGraphIds());
        Assert.Equal(intent.Manifest.Select(row => $"{row.RelativePath}|{row.LengthBytes}|{row.LastWriteTicks}|{row.Sha256}"),
            CurrentManifest());
        Assert.False(reopened.TryFinalizeReservedFreshManifest(reopenedApp.Backups, intent, prepared, default));
        Assert.Null(reopened.InspectFreshIntent(intent.Registration, default));
    }

    [Fact]
    public void Wrong_old_or_drifted_graph_receipt_never_finalizes_a_manifest()
    {
        Directory.CreateDirectory(State);
        Directory.CreateDirectory(Repository);
        var graph = new ContextGraphStore(State);
        using var app = OpenBackup(graph);
        var service = new SemanticIndexV2Service(State, new RepoIndexService(graph));
        var prepared = Prepare();
        var unrelated = graph.CreateEntity(new CreateContextEntityRequest { EntityType = "project", Name = "Unrelated" });
        string prior = Path.Combine(_temp.FullName, "prior.db");
        string published = Path.Combine(_temp.FullName, "published.db");
        graph.BackupDatabaseTo(prior);
        var intent = ReserveAndPublish(service, app.Backups, prepared);
        graph.BackupDatabaseTo(published);
        Assert.False(service.TryFinalizeReservedFreshManifest(app.Backups,
            intent with { PublicationId = Guid.NewGuid().ToString("N") }, prepared, default));

        using (var db = Open("context-graph.db"))
        using (var update = db.CreateCommand())
        {
            update.CommandText = "UPDATE context_entities SET name='Ordinary edited caption' WHERE entity_type='file';";
            Assert.Equal(2, update.ExecuteNonQuery());
        }
        Assert.False(service.TryFinalizeReservedFreshManifest(app.Backups, intent, prepared, default));
        Assert.Equal("0|0|1", CurrentSemanticShape());

        graph.ReplaceDatabaseFile(prior);
        Assert.False(service.TryFinalizeReservedFreshManifest(app.Backups, intent, prepared, default));
        Assert.Equal("0|0|1", CurrentSemanticShape());
        Assert.Equal(unrelated.Id, Assert.Single(graph.ExportSnapshot().Entities).Id);

        graph.ReplaceDatabaseFile(published);
        Assert.True(service.TryFinalizeReservedFreshManifest(app.Backups, intent, prepared, default));
        Assert.Equal("2|1|1", CurrentSemanticShape());
    }

    private SemanticIndexV2Service.FreshIntent ReserveAndPublish(SemanticIndexV2Service service, BackupService backups,
        RepoIndexStageEvidence.PreparedRepoProjection prepared)
    {
        service.Register(new RegisterSemanticRepositoryRequest { Alias = Alias, RepositoryRoot = Repository });
        var captured = service.CaptureFreshRegistration(Alias, default)!;
        var entries = prepared.Sources.Select(row => new SemanticIndexV2Service.FreshManifestEntry(
            row.RelativePath, row.LengthBytes, 678, row.Sha256)).ToArray();
        var intent = service.ReserveFreshIntent(captured, prepared, entries, default)!;
        Assert.Equal(intent.PublicationId, service.TryPublishReservedFreshGraph(backups, intent, prepared, default)!.PublicationId);
        Assert.Equal("0|0|1", CurrentSemanticShape());
        return intent;
    }

    private RepoIndexStageEvidence.PreparedRepoProjection Prepare()
    {
        RepoIndexStageEvidence.InputFile[] files =
        [
            new("count.ts", "export function Count() { return 7; }"u8.ToArray()),
            new("count.test.ts", "import { Count } from './count';\nexport function TestCount() { return Count(); }"u8.ToArray())
        ];
        string digest = RepoIndexStageEvidence.Build(Repository, files, default).SnapshotSha256;
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(Repository, files, digest, default);
    }

    private BackupResilienceTests.Instance OpenBackup(ContextGraphStore graph) => BackupResilienceTests.Build(State,
        Directory.CreateDirectory(Path.Combine(State, "client")).FullName,
        Directory.CreateDirectory(Path.Combine(State, "models")).FullName, graph);

    private string CurrentSemanticShape() => ReadScalar("semantic-index-v2.db",
        "SELECT (SELECT COUNT(*) FROM semantic_files)||'|'||(SELECT COUNT(*) FROM semantic_repositories WHERE last_synced_utc IS NOT NULL)||'|'||(SELECT COUNT(*) FROM semantic_fresh_intents);");

    private IEnumerable<string> CurrentManifest()
    {
        using var db = Open("semantic-index-v2.db");
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT relative_path||'|'||length_bytes||'|'||last_write_ticks||'|'||sha256 FROM semantic_files ORDER BY relative_path;";
        using var rows = cmd.ExecuteReader();
        var result = new List<string>();
        while (rows.Read()) result.Add(rows.GetString(0));
        return result;
    }

    private string ReadGraphIds() => ReadScalar("context-graph.db",
        "SELECT group_concat(id) FROM (SELECT id FROM context_entities UNION ALL SELECT id FROM context_relations ORDER BY id);");

    private string ReadScalar(string file, string sql)
    {
        using var db = Open(file);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Assert.IsType<string>(cmd.ExecuteScalar());
    }

    private SqliteConnection Open(string file)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(State, file), Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public void Dispose()
    {
        foreach (string file in new[] { "context-graph.db", "semantic-index-v2.db" })
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, file));
        _temp.Delete(recursive: true);
    }
}
