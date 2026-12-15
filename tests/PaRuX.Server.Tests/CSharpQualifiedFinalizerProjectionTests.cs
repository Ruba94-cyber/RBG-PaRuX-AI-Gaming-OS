using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedFinalizerProjectionTests
{
    internal const string Fixture = """
        namespace First {
            class Envelope<T> {
                class Resource {
        #line 800
                    ~Resource() {
                        void @Release() { void Nested() {} Nested(); }
                        System.Action callback = () => { void InLambda() {} InLambda(); };
                        @Release();
                    }
                }
            }
        }
        namespace Second {
            class Resource { ~Resource() => System.GC.KeepAlive(this); }
        }
        """;

    [Fact]
    public void Same_leaf_finalizers_and_cleanup_helpers_have_distinct_physical_saved_locations()
    {
        var rows = CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!;
        Assert.Equal(2, rows.Count(row => row.Name == "~Resource"));
        Assert.Equal(5, Assert.Single(rows, row => row.Name == "finalizer First.Envelope<>.Resource").LineNumber);
        Assert.Equal(14, Assert.Single(rows, row => row.Name == "finalizer Second.Resource").LineNumber);
        var local = Assert.Single(rows, row => row.Name == "finalizer local First.Envelope<>.Resource.Release");
        Assert.Equal(6, local.LineNumber);
        Assert.Equal("finalizer local First.Envelope<>.Resource.@Release", local.Signature);
        Assert.DoesNotContain(rows, row => row.Name.EndsWith(".Nested") || row.Name.EndsWith(".InLambda"));
    }

    [Fact]
    public void Competing_owner_or_local_spelling_never_guesses_an_exact_location()
    {
        const string text = """
            namespace Fixture;
            partial class Resource { ~Resource() { void Hidden() {} } }
            partial class @Resource { ~Resource() => System.GC.KeepAlive(this); }
            class Other {
                ~Other() {
                    { void Alias() {} }
                    { void alias() {} }
                    void Exact() {}
                }
            }
            """;
        var rows = CSharpDeclarationIndex.TryRead(text.Split('\n'), default)!;
        Assert.DoesNotContain(rows, row => row.Name.StartsWith("finalizer", StringComparison.Ordinal)
            && row.Name.Contains(".Resource", StringComparison.Ordinal));
        Assert.Equal(5, Assert.Single(rows, row => row.Name == "finalizer Fixture.Other").LineNumber);
        var onlyLocal = Assert.Single(rows, row => row.Name.StartsWith("finalizer local ", StringComparison.Ordinal));
        Assert.Equal("finalizer local Fixture.Other.Exact", onlyLocal.Name);
        Assert.Equal(8, onlyLocal.LineNumber);
    }

    [Fact]
    public void Csharp_epoch_reobserves_finalizers_without_replacing_existing_ids_or_links()
    {
        var scratch = Directory.CreateTempSubdirectory("parux-finalizer-fixture-");
        try
        {
            string root = scratch.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string relative = "Resource.cs", query = "finalizer local First.Envelope<>.Resource.Release";
            File.WriteAllText(Path.Combine(root, relative), Fixture);
            File.WriteAllText(Path.Combine(root, "other.go"), "package fixture\nfunc Unrelated() {}");
            string state = scratch.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, projector);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"] };
            service.Sync(request);
            service.Sync(request);
            string legacy = graph.ListEntities("symbol").First(x => x.Name == "~Resource").Id;
            string file = Assert.Single(graph.ListEntities("file"), x => x.Name == relative).Id;
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Reviewed fixture", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = legacy, RelationType = "USES", Source = "owner" });
            foreach (var alias in graph.ListEntities("symbol").Where(x => x.Name.StartsWith("finalizer", StringComparison.Ordinal)))
                Assert.True(graph.DeleteEntity(alias.Id));
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=33 WHERE alias='fixture';";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var observed = new List<string>();
            projector.AfterFileProjectedForTest = observed.Add;
            var restarted = new SemanticIndexV2Service(state, projector);
            var result = Assert.Single(restarted.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            Assert.Equal(new[] { relative }, observed);
            Assert.Contains(graph.ListEntities("symbol"), item => item.Id == legacy);
            Assert.Contains(graph.ListEntities("file"), item => item.Id == file);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, item => item.Id == link.Id);
            var exact = SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
                SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, query, default, relative, filterFile: true);
            Assert.Equal(new SavedRepoSymbol(query, relative, 6), Assert.Single(exact.Symbols));

            observed.Clear();
            restarted.Sync(request);
            Assert.Empty(observed);
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(scratch.FullName, "state", "context-graph.db"));
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(scratch.FullName, "state", "semantic-index-v2.db"));
            scratch.Delete(recursive: true);
        }
    }
}
