using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpConstructorLocalDeclarationTests
{
    internal const string Fixture = """
        namespace Catalog;
        class Buckets<T> {
            public Buckets(int size) {
        #line 900 "Mapped.cs"
                void Prepare() { }
                void Helper() { void Nested() { } }
                System.Action callback = () => { void Hidden() { } };
        #line default
            }
            public Buckets(int size, int width) { void Prepare() { } }
            static Buckets() { void StaticOnly() { } }
        }
        """;
    internal const string Name = "constructor local Catalog.Buckets<>/1.Prepare";

    [Fact]
    public void Constructor_local_symbols_append_at_physical_tokens_and_skip_other_callable_scopes()
    {
        var rows = Read(Fixture);
        var main = Assert.Single(rows, row => row.Name == Name);
        Assert.Equal(5, main.LineNumber);
        Assert.Equal(10, Assert.Single(rows, row => row.Name == "constructor local Catalog.Buckets<>/2.Prepare").LineNumber);
        Assert.Equal(6, Assert.Single(rows, row => row.Name == "constructor local Catalog.Buckets<>/1.Helper").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name.StartsWith("constructor local ", StringComparison.Ordinal)
            && (row.Name.EndsWith(".Nested", StringComparison.Ordinal) || row.Name.EndsWith(".Hidden", StringComparison.Ordinal)
                || row.Name.EndsWith(".StaticOnly", StringComparison.Ordinal)));
        Assert.True(rows.FindIndex(row => row.Name == Name) > rows.FindLastIndex(row => row.Name.StartsWith("constructor ", StringComparison.Ordinal)
            && !row.Name.StartsWith("constructor local ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Ambiguous_ordinary_or_primary_constructor_scope_and_duplicate_local_names_are_not_guessed()
    {
        var rows = Read("""
            namespace Catalog;
            partial class @Board {
                Board(int width) { void OnlyInThisBody() { } }
            }
            partial class Board {
                Board(string title) { }
                Board(int width, int height) {
                    if (width > 0) { void @Read() {} }
                    else { void Read() {} }
                    void Show() {}
                }
            }
            class Widget(int width) {
                Widget(string label) : this(label.Length) { void PrimaryOverlap() {} }
                Widget(int width, int height) : this(width) { void Independent() {} }
            }
            """);
        Assert.DoesNotContain(rows, row => row.Name == "constructor local Catalog.Board/1.OnlyInThisBody");
        Assert.DoesNotContain(rows, row => row.Name == "constructor local Catalog.Board/2.Read");
        Assert.DoesNotContain(rows, row => row.Name == "constructor local Catalog.Widget/1.PrimaryOverlap");
        Assert.Equal(10, Assert.Single(rows, row => row.Name == "constructor local Catalog.Board/2.Show").LineNumber);
        Assert.Equal(15, Assert.Single(rows, row => row.Name == "constructor local Catalog.Widget/2.Independent").LineNumber);
    }

    [Fact]
    public void An_unchanged_epoch_refresh_preserves_existing_symbols_and_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-constructor-local-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            File.WriteAllText(Path.Combine(root, file), Fixture);
            File.WriteAllText(Path.Combine(root, "Sibling.cpp"), "int other() { return 1; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            index.Sync(request);
            index.Sync(request);

            bool ConstructorLocal(ContextEntityDto row) => row.Name.StartsWith("constructor local ", StringComparison.Ordinal);
            var existing = graph.ListEntities("file").Concat(graph.ListEntities("symbol"))
                .Where(row => !ConstructorLocal(row)).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var target = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "constructor Catalog.Buckets<>/1");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = target.Id, RelationType = "USES", Source = "owner" });
            foreach (var row in graph.ListEntities("symbol").Where(ConstructorLocal))
                Assert.True(graph.DeleteEntity(row.Id));

            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=26 WHERE alias='repo'";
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
                .Where(row => !ConstructorLocal(row)).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            Assert.True(existing.SetEquals(current));
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
            var saved = graph.BrowseSavedSymbols(SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, "Buckets<>/1.Prepare", default);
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
