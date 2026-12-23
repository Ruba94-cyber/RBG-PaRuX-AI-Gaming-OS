using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedIndexerProjectionTests
{
    internal const string Fixture = """
        namespace Catalog;
        class Buckets<T> {
        #line 900 "Mapped.cs"
            int
                this[int height] => 0;
            int this[int height, int width] => 0;
        #line default
        }
        """;
    internal const string Name = "indexer Catalog.Buckets<>.this[]/1";

    [Fact]
    public void Supplement_is_appended_and_uses_the_physical_keyword_not_the_mapped_line()
    {
        var rows = Read(Fixture);
        var ordinary = rows.Where(row => row.Name == "this[]").ToArray();
        Assert.Equal(new[] { 5, 6 }, ordinary.Select(row => row.LineNumber));
        Assert.Equal(5, Assert.Single(rows, row => row.Name == Name).LineNumber);
        Assert.Equal(6, Assert.Single(rows, row => row.Name == "indexer Catalog.Buckets<>.this[]/2").LineNumber);
        Assert.True(rows.FindIndex(row => row.Name == Name) > rows.FindLastIndex(row => row.Name == "this[]"));
    }

    [Fact]
    public void Same_arity_ambiguity_cannot_choose_a_type_or_partial_spelling()
    {
        var rows = Read("""
            namespace Models;
            partial class @Sizes {
                int this[int x] => 0;
                int this[int x, int y] => 1;
            }
            partial class Sizes {
                int this[string x] => 0;
            }
            class Other { int this[int x] => 0; }
            """);
        Assert.DoesNotContain(rows, row => row.Name == "indexer Models.Sizes.this[]/1");
        Assert.Equal(4, Assert.Single(rows, row => row.Name == "indexer Models.Sizes.this[]/2").LineNumber);
        Assert.Equal(9, Assert.Single(rows, row => row.Name == "indexer Models.Other.this[]/1").LineNumber);
        Assert.Equal(4, rows.Count(row => row.Name == "this[]"));
    }

    [Fact]
    public void Explicit_interface_and_ordinary_indexers_keep_independent_identity()
    {
        var rows = Read("""
            namespace Models;
            interface IAxis { int this[int x] { get; } }
            class Board : IAxis {
                int IAxis.this[int x] => 0;
                int this[string x] => 0;
            }
            """);
        Assert.Equal(4, Assert.Single(rows, row => row.Name == "explicit interface Models.Board.IAxis.this[]").LineNumber);
        Assert.Equal(5, Assert.Single(rows, row => row.Name == "indexer Models.Board.this[]/1").LineNumber);
    }

    [Fact]
    public void Noop_epoch_refresh_adds_the_indexer_without_replacing_prior_rows_or_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-indexer-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            File.WriteAllText(Path.Combine(root, file), Fixture);
            File.WriteAllText(Path.Combine(root, "Sibling.cpp"), "int unrelated() { return 1; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            index.Sync(request);
            index.Sync(request);

            var existing = graph.ListEntities("file").Concat(graph.ListEntities("symbol"))
                .Where(row => !row.Name.StartsWith("indexer ", StringComparison.Ordinal))
                .Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var target = graph.ListEntities("symbol").First(row => row.Name == "this[]");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = target.Id, RelationType = "USES", Source = "owner" });
            foreach (var row in graph.ListEntities("symbol").Where(row => row.Name.StartsWith("indexer ", StringComparison.Ordinal)))
                Assert.True(graph.DeleteEntity(row.Id));

            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=25 WHERE alias='repo'";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, projector);
            var result = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            var current = graph.ListEntities("file").Concat(graph.ListEntities("symbol"))
                .Where(row => !row.Name.StartsWith("indexer ", StringComparison.Ordinal))
                .Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            Assert.True(existing.SetEquals(current));
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
            var saved = graph.BrowseSavedSymbols(SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, "Buckets<>.this[]/1", default);
            var match = Assert.Single(saved.Symbols);
            Assert.Equal(Name, match.Name);
            Assert.Equal(file + ":5", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(saved, saved, match));
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }

    private static List<(string Name, string Signature, int LineNumber)> Read(string source) =>
        Assert.IsType<List<(string Name, string Signature, int LineNumber)>>(
            CSharpDeclarationIndex.TryRead(source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')));
}
