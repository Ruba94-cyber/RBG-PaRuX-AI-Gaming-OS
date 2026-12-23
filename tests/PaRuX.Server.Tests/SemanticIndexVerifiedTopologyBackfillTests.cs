using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexVerifiedTopologyBackfillTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Backfill_requires_captured_bytes_and_pending_sync_retries_cleanly(bool scoped, bool missing)
    {
        string root = Directory.CreateTempSubdirectory("parux-topology-snapshot-").FullName;
        string repo = Path.Combine(root, "repo"), state = Path.Combine(root, "state");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(state);
        string importer = Path.Combine(repo, "importer.cpp");
        string seed = Path.Combine(repo, scoped ? "first.h" : "unrelated.h");
        const string original = "#include \"first.h\"\nint OriginalFixture;\n";
        const string replacement = "#include \"other.h\"\nint OriginalFixture;\n";
        try
        {
            File.WriteAllText(importer, original);
            File.WriteAllText(Path.Combine(repo, "first.h"), "struct FirstFixture {};\n");
            File.WriteAllText(Path.Combine(repo, "other.h"), "struct OtherFixture {};\n");
            File.WriteAllText(Path.Combine(repo, "unrelated.h"), "struct UnrelatedFixture {};\n");
            var graph = new ContextGraphStore(state);
            var index = new RepoIndexService(graph)
                { GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int, long)>() };
            var sync = new SemanticIndexV2Service(state, index);
            sync.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
            Assert.True(Assert.Single(sync.Sync(request).Repositories).FullRebuild);

            var prior = FindFile("importer.cpp");
            string scope = prior.Source![..^"importer.cpp".Length];
            string firstId = FindFile("first.h").Id, otherId = FindFile("other.h").Id;
            Assert.Contains(Dependencies(), relation => relation.ToEntityId == firstId && relation.Source == scope);
            var note = graph.CreateEntity(new CreateContextEntityRequest { EntityType = "note", Name = "fixture note", Source = "fixture-owner" });
            var manual = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = prior.Id, ToEntityId = note.Id, RelationType = "DEPENDS_ON", Source = "fixture-owner" });

            var obsolete = graph.CreateEntity(new CreateContextEntityRequest { EntityType = "note", Name = "obsolete engine fixture", Source = "fixture-owner" });
            var staleOwned = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = prior.Id, ToEntityId = obsolete.Id, RelationType = "DEPENDS_ON", Source = scope });
            string seedName = Path.GetFileName(seed);
            string? priorSeedMetadata = FindFile(seedName).MetadataJson;
            if (!scoped) DeleteLegacyInput();
            File.AppendAllText(seed, "\n// new indexable bytes\n");
            void ChangeAfterScan()
            {
                if (missing) File.Delete(importer);
                else File.WriteAllText(importer, replacement);
            }
            var raced = new SemanticIndexV2Service(state, index)
            {
                BeforePublishForTests = () => { if (!scoped) ChangeAfterScan(); }
            };
            if (scoped)
            {
                // The neighbor list and eligibility were already selected;
                // force a missing scoped topology row after its initial count.
                index.AfterFileProjectedForTest = _ =>
                {
                    DeleteLegacyInput();
                    ChangeAfterScan();
                };
            }

            var failure = Assert.Throws<IOException>(() => raced.Sync(request));
            Assert.Contains("changed during indexing", failure.Message, StringComparison.Ordinal);
            Assert.Equal(0L, LegacyInputCount());
            Assert.Equal(1L, PendingSeedCount());
            Assert.NotEqual(priorSeedMetadata, FindFile(seedName).MetadataJson);
            Assert.Contains(Dependencies(), relation => relation.Id == staleOwned.Id);
            Assert.DoesNotContain(Dependencies(), relation => relation.ToEntityId == otherId && relation.Source == scope);
            Assert.Contains(Dependencies(), relation => relation.Id == manual.Id);
            if (!scoped)
                Assert.Contains(Dependencies(), relation => relation.ToEntityId == firstId && relation.Source == scope);

            index.AfterFileProjectedForTest = null;
            File.WriteAllText(importer, original);
            var retried = Assert.Single(sync.Sync(request).Repositories);
            Assert.False(retried.FullRebuild);
            Assert.Equal(prior.Id, FindFile("importer.cpp").Id);
            Assert.Equal(1L, LegacyInputCount());
            Assert.Equal(0L, PendingSeedCount());
            Assert.DoesNotContain(Dependencies(), relation => relation.Id == staleOwned.Id);
            string resolvedFirstId = FindFile("first.h").Id;
            Assert.Contains(Dependencies(), relation => relation.ToEntityId == resolvedFirstId && relation.Source == scope);
            Assert.Contains(Dependencies(), relation => relation.Id == manual.Id);
            Assert.DoesNotContain(Dependencies(), relation => relation.ToEntityId == otherId && relation.Source == scope);

            ContextEntityDto FindFile(string name) => Assert.Single(graph.ListEntities("file"), row => row.Name == name);
            IEnumerable<ContextRelationDto> Dependencies() =>
                graph.GetNeighborhood(prior.Id)!.OutgoingRelations.Where(relation => relation.RelationType == "DEPENDS_ON");
            void DeleteLegacyInput() => _ = Execute("DELETE FROM repo_topology_inputs WHERE entity_id=$entity;");
            long LegacyInputCount() => (long)Execute("SELECT count(*) FROM repo_topology_inputs WHERE entity_id=$entity;")!;
            long PendingSeedCount()
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false
                }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT count(*) FROM semantic_pending WHERE alias='fixture' AND relative_path=$path;";
                command.Parameters.AddWithValue("$path", seedName);
                return (long)command.ExecuteScalar()!;
            }
            object? Execute(string sql)
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(state, "context-graph.db"), Pooling = false
                }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.Parameters.AddWithValue("$entity", prior.Id);
                return command.ExecuteScalar();
            }
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, recursive: true); }
    }
}
