using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("Fresh repository receipt")]
public sealed class FreshRepoTopologyFenceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-fresh-topology-fence-");
    private string State => Path.Combine(_temp.FullName, "state");

    [Fact]
    public void Mixed_topology_inputs_refuse_before_writes_for_witnessed_source_or_entity()
    {
        Directory.CreateDirectory(State);
        var graph = new ContextGraphStore(State);
        using var app = OpenBackup(graph);
        var prepared = Prepare();
        var publication = Assert.IsType<ContextGraphStore.FreshRepoPublication>(
            app.Backups.TryPublishFreshRepoProjection(prepared, default));
        var owned = graph.EnumerateTopologyInputs(publication.Scope).First();
        var (legacyScope, from, _) = AddLegacy(graph);
        string legacySource = from.Source!;
        var changed = new ContextGraphStore.TopologyInputs("[\"legacy-change\"]", "[]");

        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() => graph.UpsertTopologyInputs(
            [(legacySource, from.Id, changed), (owned.Source, from.Id, changed)]));
        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() => graph.UpsertTopologyInputs(
            [(legacySource, from.Id, changed), (legacyScope + "other.ts", owned.EntityId, changed)]));
        Assert.Equal("[]", Assert.Single(graph.EnumerateTopologyInputs(legacyScope)).ImportsJson);
        Assert.True(app.Backups.VerifyFreshRepoProjection(prepared, publication.PublicationId, default));

        graph.UpsertTopologyInputs([(legacySource, from.Id, changed)]);
        Assert.Equal(changed.ImportsJson, Assert.Single(graph.EnumerateTopologyInputs(legacyScope)).ImportsJson);
        Assert.True(app.Backups.VerifyFreshRepoProjection(prepared, publication.PublicationId, default));
        Assert.Equal(prepared.Evidence, Prepare().Evidence); // same exact repository, distinct sealed stage.
    }

    [Fact]
    public void Topology_delta_refuses_preexisting_unlabelled_edge_or_scoped_new_edge_as_a_whole()
    {
        Directory.CreateDirectory(State);
        var graph = new ContextGraphStore(State);
        using var app = OpenBackup(graph);
        var prepared = Prepare();
        var publication = Assert.IsType<ContextGraphStore.FreshRepoPublication>(
            app.Backups.TryPublishFreshRepoProjection(prepared, default));
        var (legacyScope, from, to) = AddLegacy(graph);
        var legacy = graph.CreateRelation(Edge(from.Id, to.Id, legacyScope));
        var owned = graph.EnumerateTopologyInputs(publication.Scope).First();
        var historic = graph.CreateRelation(Edge(from.Id, owned.EntityId, null));

        // Check the edge's endpoints even if its own source label is null.
        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() =>
            graph.ApplyRelationDelta([legacy.Id, historic.Id], []));
        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() =>
            graph.ApplyRelationDelta([legacy.Id], [Edge(from.Id, to.Id, publication.Scope)]));
        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() =>
            graph.ApplyRelationDelta([legacy.Id], [Edge(owned.EntityId, to.Id, legacyScope)]));
        Assert.Contains(graph.ExportSnapshot().Relations, edge => edge.Id == historic.Id);
        Assert.Contains(graph.ExportSnapshot().Relations, edge => edge.Id == legacy.Id);

        graph.ApplyRelationDelta([legacy.Id], [Edge(to.Id, from.Id, legacyScope)]);
        var after = graph.ExportSnapshot().Relations;
        Assert.DoesNotContain(after, edge => edge.Id == legacy.Id);
        Assert.Contains(after, edge => edge.Source == legacyScope && edge.FromEntityId == to.Id && edge.ToEntityId == from.Id);
        Assert.Contains(after, edge => edge.Id == historic.Id);
        // Generic owner CRUD retains its existing authority and is not part of this topology fence.
        Assert.True(graph.DeleteRelation(historic.Id));
        Assert.True(app.Backups.VerifyFreshRepoProjection(prepared, publication.PublicationId, default));
    }

    private static CreateContextRelationRequest Edge(string from, string to, string? scope) =>
        new() { FromEntityId = from, ToEntityId = to, RelationType = "DEPENDS_ON", Source = scope };

    private (string Scope, ContextEntityDto From, ContextEntityDto To) AddLegacy(ContextGraphStore graph)
    {
        string key = RepoIndexService.RepoScope(Path.Combine(_temp.FullName, "legacy"));
        var from = Assert.Single(graph.ReplaceSourceEntitiesWithContainment(key + "from.ts",
            [new() { EntityType = "file", Name = "From" }], new("[]", "[]")));
        var to = Assert.Single(graph.ReplaceSourceEntitiesWithContainment(key + "to.ts",
            [new() { EntityType = "file", Name = "To" }]));
        return (key, from, to);
    }

    private BackupResilienceTests.Instance OpenBackup(ContextGraphStore graph) => BackupResilienceTests.Build(State,
        Directory.CreateDirectory(Path.Combine(State, "client")).FullName,
        Directory.CreateDirectory(Path.Combine(State, "models")).FullName, graph);

    private RepoIndexStageEvidence.PreparedRepoProjection Prepare()
    {
        string root = Path.Combine(_temp.FullName, "repo");
        RepoIndexStageEvidence.InputFile[] files =
        [
            new("calc.ts", "export function Totals() { return 7; }"u8.ToArray()),
            new("calc.test.ts", "import { Totals } from './calc';\nexport function TestTotals() { return Totals(); }"u8.ToArray())
        ];
        string digest = RepoIndexStageEvidence.Build(root, files, default).SnapshotSha256;
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(root, files, digest, default);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
        _temp.Delete(recursive: true);
    }
}
