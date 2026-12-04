using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

// Sharing the existing isolated receipt collection avoids contention with the
// process-wide nonblocking live graph gate; no product lock semantics are changed.
[Collection("Fresh repository receipt")]
public sealed class SemanticFreshGraphBridgeTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-reserved-graph-");
    private string Repository => Path.Combine(_temp.FullName, "repo");
    private string State => Path.Combine(_temp.FullName, "state");
    private const string Alias = "repo";

    [Fact]
    public void Reserved_graph_commit_uses_exact_persisted_id_and_never_writes_active_semantic_manifest()
    {
        var graph = new ContextGraphStore(State);
        using var app = OpenBackup(State, graph);
        var service = Register(graph);
        var projection = Prepare();
        var expected = Reserve(service, projection);
        var reopened = new SemanticIndexV2Service(State, new RepoIndexService(graph));

        var witness = Assert.IsType<ContextGraphStore.FreshRepoPublication>(
            reopened.TryPublishReservedFreshGraph(app.Backups, expected, Prepare(), default));
        Assert.Equal(expected.PublicationId, witness.PublicationId);
        Assert.Equal(expected.SnapshotSha256, witness.SnapshotSha256);
        Assert.True(app.Backups.VerifyFreshRepoProjection(projection, expected.PublicationId, default));
        Assert.Null(reopened.TryPublishReservedFreshGraph(app.Backups, expected, projection, default));
        Assert.Equal(expected.PublicationId, reopened.InspectFreshIntent(expected.Registration, default)!.PublicationId);
        Assert.Equal(0, Assert.Single(reopened.ListRepositories()).IndexedFiles);
        Assert.Null(Assert.Single(reopened.ListRepositories()).LastSyncedUtc);
    }

    [Fact]
    public void Graph_cancellation_rolls_back_and_retry_preserves_the_reserved_id()
    {
        using var stop = new CancellationTokenSource();
        bool armed = true;
        var graph = new ContextGraphStore(State)
        {
            BeforeFreshPublicationCommitForTests = () => { if (armed) stop.Cancel(); }
        };
        using var app = OpenBackup(State, graph);
        var service = Register(graph);
        var projection = Prepare();
        var expected = Reserve(service, projection);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            service.TryPublishReservedFreshGraph(app.Backups, expected, projection, stop.Token));
        Assert.Empty(graph.ExportSnapshot().Entities);
        Assert.Empty(graph.ExportSnapshot().Relations);
        Assert.False(app.Backups.VerifyFreshRepoProjection(projection, expected.PublicationId, default));
        Assert.Equal(expected.PublicationId, service.InspectFreshIntent(expected.Registration, default)!.PublicationId);

        armed = false;
        var witness = Assert.IsType<ContextGraphStore.FreshRepoPublication>(
            service.TryPublishReservedFreshGraph(app.Backups, expected, projection, default));
        Assert.Equal(expected.PublicationId, witness.PublicationId);
    }

    [Fact]
    public void Forged_different_or_stale_intent_and_wrong_state_root_are_refused_before_graph_creation()
    {
        var graph = new ContextGraphStore(State);
        using var app = OpenBackup(State, graph);
        var service = Register(graph);
        var projection = Prepare();
        var expected = Reserve(service, projection);
        string graphPath = Path.Combine(State, "context-graph.db");
        string foreign = _temp.CreateSubdirectory("foreign").FullName;
        using var other = OpenBackup(foreign, new ContextGraphStore(foreign));

        Assert.Null(service.TryPublishReservedFreshGraph(other.Backups, expected, projection, default));
        Assert.False(File.Exists(Path.Combine(foreign, "context-graph.db")));
        Assert.Null(service.TryPublishReservedFreshGraph(app.Backups,
            expected with { PublicationId = Guid.NewGuid().ToString("N") }, projection, default));
        Assert.Null(service.TryPublishReservedFreshGraph(app.Backups, expected, Prepare(content: 8), default));
        var changedRows = expected.Manifest.Select(row => row with { LastWriteTicks = row.LastWriteTicks + 1 }).ToArray();
        Assert.Null(service.TryPublishReservedFreshGraph(app.Backups,
            expected with { Manifest = changedRows }, projection, default));
        Assert.False(File.Exists(graphPath));

        // Deliberate persisted fixture drift: the public operations now refuse
        // to remove this registration while its intent is retained.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(State, "semantic-index-v2.db"), Pooling = false
        }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.Parameters.AddWithValue("$alias", Alias);
            command.CommandText = "DELETE FROM semantic_repositories WHERE alias=$alias;";
            Assert.Equal(1, command.ExecuteNonQuery());

            command.CommandText = "INSERT INTO semantic_repositories(alias,repository_root,registered_utc) VALUES ($alias,$root,$time);";
            command.Parameters.AddWithValue("$root", Repository);
            command.Parameters.AddWithValue("$time", expected.Registration.RegisteredUtc);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.Null(service.TryPublishReservedFreshGraph(app.Backups, expected, projection, default));
        Assert.False(File.Exists(graphPath));
    }

    private SemanticIndexV2Service Register(ContextGraphStore graph)
    {
        Directory.CreateDirectory(Repository);
        var service = new SemanticIndexV2Service(State, new RepoIndexService(graph));
        service.Register(new RegisterSemanticRepositoryRequest { Alias = Alias, RepositoryRoot = Repository });
        return service;
    }

    private BackupResilienceTests.Instance OpenBackup(string state, ContextGraphStore graph)
    {
        Directory.CreateDirectory(state);
        return BackupResilienceTests.Build(state, Directory.CreateDirectory(Path.Combine(state, "client")).FullName,
            Directory.CreateDirectory(Path.Combine(state, "models")).FullName, graph);
    }

    private static SemanticIndexV2Service.FreshIntent Reserve(SemanticIndexV2Service service,
        RepoIndexStageEvidence.PreparedRepoProjection projected)
    {
        var registration = service.CaptureFreshRegistration(Alias, default)!;
        var manifest = projected.Sources.Select(row =>
            new SemanticIndexV2Service.FreshManifestEntry(row.RelativePath, row.LengthBytes, 800, row.Sha256)).ToArray();
        return Assert.IsType<SemanticIndexV2Service.FreshIntent>(
            service.ReserveFreshIntent(registration, projected, manifest, default));
    }

    private RepoIndexStageEvidence.PreparedRepoProjection Prepare(int content = 7)
    {
        RepoIndexStageEvidence.InputFile[] files =
        [
            new("calc.ts", System.Text.Encoding.UTF8.GetBytes($"export function Totals() {{ return {content}; }}")),
            new("calc.test.ts", "import { Totals } from './calc';\nexport function TestTotals() { return Totals(); }"u8.ToArray())
        ];
        string identity = RepoIndexStageEvidence.Build(Repository, files, default).SnapshotSha256;
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(Repository, files, identity, default);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "semantic-index-v2.db"));
        _temp.Delete(recursive: true);
    }
}
