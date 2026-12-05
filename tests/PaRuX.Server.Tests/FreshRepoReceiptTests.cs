using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

// A real live-store attempt intentionally refuses when another test holds the process-wide graph gate.
[CollectionDefinition("Fresh repository receipt", DisableParallelization = true)]
public sealed class FreshRepoReceiptCollection { }

[Collection("Fresh repository receipt")]
public sealed class FreshRepoReceiptTests
{
    [Theory]
    [InlineData("equal-count")]
    [InlineData("extra-entity")]
    [InlineData("missing-edge")]
    [InlineData("extra-user-edge")]
    [InlineData("topology-reference")]
    [InlineData("foreign-topology-input")]
    [InlineData("foreign-topology-import")]
    [InlineData("foreign-topology-call")]
    public void Receipt_verification_refuses_ordinary_graph_drift_without_repairing_it(string drift)
    {
        using var fixture = new Fixture();
        var prepared = fixture.Prepare();
        var receipt = fixture.App.Backups.TryPublishFreshRepoProjection(prepared, default)!;
        Assert.NotNull(receipt);
        // The detached intent can be reconstructed from the same owned bytes; stage-local IDs differ.
        Assert.True(fixture.App.Backups.VerifyFreshRepoProjection(fixture.Prepare(), receipt.PublicationId, default));
        Assert.False(fixture.App.Backups.VerifyFreshRepoProjection(prepared, Guid.NewGuid().ToString("N"), default));
        Assert.False(fixture.App.Backups.VerifyFreshRepoProjection(fixture.Prepare("other"), receipt.PublicationId, default));
        Assert.False(fixture.App.Backups.VerifyFreshRepoProjection(fixture.Prepare(content: 8), receipt.PublicationId, default));

        fixture.ApplyDrift(drift, receipt.Scope);
        string before = fixture.Fingerprint();
        Assert.False(fixture.App.Backups.VerifyFreshRepoProjection(prepared, receipt.PublicationId, default));
        Assert.Equal(before, fixture.Fingerprint());
    }

    [Fact]
    public void Receipt_tracks_whichever_exact_graph_database_is_current_after_restore()
    {
        using var fixture = new Fixture();
        var prepared = fixture.Prepare();
        string unpublished = Path.Combine(fixture.Root, "before.db");
        string published = Path.Combine(fixture.Root, "published.db");
        var first = fixture.Graph.CreateEntity(new CreateContextEntityRequest { EntityType = "project", Name = "Unrelated" });
        fixture.Graph.BackupDatabaseTo(unpublished);
        var receipt = fixture.App.Backups.TryPublishFreshRepoProjection(prepared, default)!;
        fixture.Graph.BackupDatabaseTo(published);

        fixture.Graph.ReplaceDatabaseFile(unpublished);
        string before = fixture.Fingerprint();
        Assert.False(fixture.App.Backups.VerifyFreshRepoProjection(prepared, receipt.PublicationId, default));
        Assert.Equal(before, fixture.Fingerprint());
        Assert.Equal(first.Id, Assert.Single(fixture.Graph.ExportSnapshot().Entities).Id);

        fixture.Graph.ReplaceDatabaseFile(published);
        Assert.True(fixture.App.Backups.VerifyFreshRepoProjection(prepared, receipt.PublicationId, default));
        Assert.Contains(fixture.Graph.ExportSnapshot().Entities, entity => entity.Id == first.Id);
    }

    [Fact]
    public void Missing_graph_receipt_is_read_only_and_does_not_initialize_a_live_database()
    {
        using var fixture = new Fixture();
        var prepared = fixture.Prepare();
        Assert.False(File.Exists(fixture.GraphPath));
        Assert.False(fixture.App.Backups.VerifyFreshRepoProjection(prepared, Guid.NewGuid().ToString("N"), default));
        Assert.False(File.Exists(fixture.GraphPath));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-repo-receipt-");
        private string State => Path.Combine(Root, "state");
        internal string Root => _temp.FullName;
        internal string GraphPath => Path.Combine(State, "context-graph.db");
        internal ContextGraphStore Graph { get; }
        internal BackupResilienceTests.Instance App { get; }

        internal Fixture()
        {
            Directory.CreateDirectory(State);
            Graph = new ContextGraphStore(State);
            App = BackupResilienceTests.Build(State, _temp.CreateSubdirectory("client").FullName,
                _temp.CreateSubdirectory("models").FullName, Graph);
        }

        internal RepoIndexStageEvidence.PreparedRepoProjection Prepare(string name = "work", int content = 7)
        {
            string repository = Path.Combine(Root, name);
            RepoIndexStageEvidence.InputFile[] files =
            [
                new("calc.ts", System.Text.Encoding.UTF8.GetBytes($"export function Totals() {{ return {content}; }}")),
                new("calc.test.ts", "import { Totals } from './calc';\nexport function TestTotals() { return Totals(); }"u8.ToArray())
            ];
            string digest = RepoIndexStageEvidence.Build(repository, files, default).SnapshotSha256;
            return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(repository, files, digest, default);
        }

        internal void ApplyDrift(string drift, string scope)
        {
            if (drift is "extra-entity" or "extra-user-edge")
            {
                var user = Graph.CreateEntity(new CreateContextEntityRequest { Name = "Extra owner note",
                    EntityType = "project", Source = drift == "extra-entity" ? scope + "note" : "user:note" });
                if (drift == "extra-user-edge")
                {
                    var file = Graph.ExportSnapshot().Entities.First(row => row.EntityType == "file");
                    Graph.CreateRelation(new CreateContextRelationRequest { RelationType = "REFERENCES",
                        FromEntityId = user.Id, ToEntityId = file.Id, Source = "user:note" });
                }
                return;
            }
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = drift switch
            {
                "equal-count" => "UPDATE context_entities SET name='Edited owner caption' WHERE id=(SELECT id FROM context_entities WHERE entity_type='file' LIMIT 1);",
                "missing-edge" => "DELETE FROM context_relations WHERE id=(SELECT id FROM context_relations WHERE relation_type='CONTAINS' LIMIT 1);",
                "foreign-topology-input" => @"INSERT INTO repo_topology_inputs VALUES ('owner:alternate',
(SELECT id FROM context_entities WHERE entity_type='file' LIMIT 1),'[]','[]');",
                "foreign-topology-import" => @"INSERT INTO repo_topology_import_refs VALUES ('owner:alternate',
(SELECT id FROM context_entities WHERE entity_type='file' LIMIT 1),'DetachedImport');",
                "foreign-topology-call" => @"INSERT INTO repo_topology_call_refs VALUES ('owner:alternate',
(SELECT id FROM context_entities WHERE entity_type='file' LIMIT 1),'DetachedCall');",
                _ => "UPDATE repo_topology_call_refs SET call_name='DifferentSymbol' WHERE call_name='Totals';"
            };
            Assert.True(cmd.ExecuteNonQuery() > 0);
        }

        internal string Fingerprint()
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT coalesce((SELECT group_concat(id || ':' || name) FROM context_entities),'') || '|' || " +
                "coalesce((SELECT group_concat(id) FROM context_relations),'') || '|' || " +
                "coalesce((SELECT group_concat(source || ':' || call_name) FROM repo_topology_call_refs),'') || '|' || " +
                "coalesce((SELECT group_concat(source || ':' || import_spec) FROM repo_topology_import_refs),'') || '|' || " +
                "coalesce((SELECT group_concat(source || ':' || entity_id) FROM repo_topology_inputs),'');";
            return Assert.IsType<string>(cmd.ExecuteScalar());
        }

        private SqliteConnection Open()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = GraphPath, Pooling = false }.ToString());
            db.Open();
            return db;
        }

        public void Dispose()
        {
            App.Dispose();
            SqlitePoolIsolation.ClearDatabasePools(GraphPath);
            _temp.Delete(recursive: true);
        }
    }
}
