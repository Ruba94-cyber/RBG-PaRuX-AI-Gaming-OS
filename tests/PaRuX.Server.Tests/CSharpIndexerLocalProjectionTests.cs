using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpIndexerLocalProjectionTests
{
    private const string Fixture = """
        namespace Fixture;
        class Grid
        {
        #line 900
            public int this[int x]
            {
                get {
                    int @read() { int Nested() => x; return Nested(); }
                    System.Func<int> ignored = () => { int InLambda() => x; return InLambda(); };
                    return @read();
                }
                set { int read() => value; _ = read(); }
            }
            public int this[int x, int y] { get { int read() => x + y; return read(); } }
        }
        """;

    [Fact]
    public void Indexer_get_and_set_locals_use_exact_owner_arity_and_physical_token_line()
    {
        var rows = CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!;
        const string prefix = "indexer local Fixture.Grid.this[]/";
        var read = Assert.Single(rows, row => row.Name == prefix + "1.get.read");
        Assert.Equal(8, read.LineNumber);
        Assert.Equal(prefix + "1.get.@read", read.Signature);
        Assert.Equal(12, Assert.Single(rows, row => row.Name == prefix + "1.set.read").LineNumber);
        Assert.Equal(14, Assert.Single(rows, row => row.Name == prefix + "2.get.read").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name.Contains(".Nested") || row.Name.Contains(".InLambda"));
        Assert.Equal(2, rows.Count(row => row.Name == "this[]"));
    }

    [Fact]
    public void Indexer_same_arity_overloads_and_same_scope_duplicate_locals_do_not_get_locations()
    {
        const string code = """
            namespace Fixture;
            partial class Grid
            {
                int this[int x] { get { int Ambiguous() => x; return Ambiguous(); } }
                int this[int x, int y] { get {
                    { int Duplicate() => x; _ = Duplicate(); }
                    { int Duplicate() => y; _ = Duplicate(); }
                    int Exact() => 1; return Exact();
                } }
            }
            partial class Grid { int this[string x] => x.Length; }
            class Other { int this[int x] { get { int Exact() => x; return Exact(); } } }
            interface IGrid { int this[int x] { get; } }
            class ExplicitGrid : IGrid { int IGrid.this[int x] { get { int Excluded() => x; return Excluded(); } } }
            """;
        var rows = CSharpDeclarationIndex.TryRead(code.Split('\n'), default)!;
        var aliases = rows.Where(row => row.Name.StartsWith("indexer local ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new [] {
            "indexer local Fixture.Grid.this[]/2.get.Exact",
            "indexer local Fixture.Other.this[]/1.get.Exact" }, aliases.Select(row => row.Name).ToArray());
    }

    [Fact]
    public void Prior_indexer_projection_is_upgraded_without_rebuilding_or_replacing_legacy_rows()
    {
        var temp = Directory.CreateTempSubdirectory("parux-indexer-local-fixture-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string fileName = "Grid.cs";
            const string query = "indexer local Fixture.Grid.this[]/1.get.read";
            File.WriteAllText(Path.Combine(root, fileName), Fixture);
            File.WriteAllText(Path.Combine(root, "unrelated.js"), "export function unrelated() { return 7; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, projector);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "fixture" } };
            service.Sync(request);
            service.Sync(request);

            var file = Assert.Single(graph.ListEntities("file"), row => row.Name == fileName);
            var legacy = graph.ListEntities("symbol").First(row => row.Name == "this[]");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = legacy.Id, RelationType = "USES", Source = "owner" });
            var aliases = graph.ListEntities("symbol").Where(row => row.Name.StartsWith("indexer local ", StringComparison.Ordinal)).ToArray();
            Assert.Equal(3, aliases.Length);
            foreach (var alias in aliases) Assert.True(graph.DeleteEntity(alias.Id));

            // Recreate the previous C# projection while keeping the original
            // source, repository witness, legacy symbols and manual links.
            var settings = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false };
            using var connection = new SqliteConnection(settings.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=29 WHERE alias='fixture'";
            Assert.Equal(1, command.ExecuteNonQuery());
            string key = SavedRepoSymbolSearchPolicy.RepositoryKey(root)!;
            Assert.Empty(graph.BrowseSavedSymbols(key, query, default).Symbols);

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var restarted = new SemanticIndexV2Service(state, projector);
            var summary = Assert.Single(restarted.Sync(request).Repositories);
            Assert.False(summary.FullRebuild);
            Assert.Equal(0, summary.ChangedFiles);
            Assert.Equal(new [] { fileName }, projected);
            Assert.Contains(graph.ListEntities("file"), row => row.Id == file.Id);
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == legacy.Id);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, row => row.Id == link.Id);
            var saved = graph.BrowseSavedSymbols(key, query, default);
            var exact = Assert.Single(saved.Symbols);
            Assert.Equal("Grid.cs:8", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(saved, saved, exact));

            projected.Clear();
            restarted.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
