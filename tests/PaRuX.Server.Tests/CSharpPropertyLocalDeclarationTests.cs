using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpPropertyLocalDeclarationTests
{
    internal const string Fixture = """
        namespace Catalog;
        class Buckets<T> {
            public int Size {
                get {
        #line 900 "Mapped.cs"
                    int Compute() => 5;
                    System.Action callback = () => { void Hidden() { } };
                    return Compute();
        #line default
                }
                set { void Compute() { } }
            }
            public int InitialSize { get => 1; init { void Check() { } } }
        }
        """;
    internal const string Name = "property local Catalog.Buckets<>.Size.get.Compute";

    [Fact]
    public void Property_locals_use_physical_tokens_and_exact_accessor_scopes()
    {
        var rows = Read(Fixture);
        Assert.Equal(6, Assert.Single(rows, row => row.Name == Name).LineNumber);
        Assert.Equal(11, Assert.Single(rows, row => row.Name == "property local Catalog.Buckets<>.Size.set.Compute").LineNumber);
        Assert.Equal(13, Assert.Single(rows, row => row.Name == "property local Catalog.Buckets<>.InitialSize.init.Check").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name.EndsWith(".Hidden", StringComparison.Ordinal));
        Assert.True(rows.FindIndex(row => row.Name == Name) > rows.FindLastIndex(row =>
            row.Name.StartsWith("property ", StringComparison.Ordinal) && !row.Name.StartsWith("property local ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Duplicate_accessor_property_and_local_scopes_are_never_guessed()
    {
        var rows = Read("""
            namespace Catalog;
            partial class @Board { public int @Size { get { int Wrong() => 0; return 0; } } }
            partial class Board {
                public int Size { get => 1; }
                public int WrongAccess { get { int A() => 0; return 0; } get => 1; }
                public int Both { get => 1; init { void BothWrong() { } } set { } }
                public int Safe {
                    get {
                        if (true) { void @Read() {} } else { void Read() {} }
                        void Keep() {}
                        return 1;
                    }
                }
                int Runnable.Indexed { get { void HiddenInterface() {} return 0; } }
                int this[int index] { get { void HiddenIndexer() {} return 0; } }
            }
            """);
        var locals = rows.Where(row => row.Name.StartsWith("property local ", StringComparison.Ordinal));
        Assert.Equal("property local Catalog.Board.Safe.get.Keep", Assert.Single(locals).Name);
    }

    [Fact]
    public void An_unchanged_epoch_refresh_preserves_existing_symbols_and_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-property-local-");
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

            bool PropertyLocal(ContextEntityDto row) => row.Name.StartsWith("property local ", StringComparison.Ordinal);
            var existing = graph.ListEntities("file").Concat(graph.ListEntities("symbol"))
                .Where(row => !PropertyLocal(row)).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var target = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Size");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = target.Id, RelationType = "USES", Source = "owner" });
            foreach (var row in graph.ListEntities("symbol").Where(PropertyLocal))
                Assert.True(graph.DeleteEntity(row.Id));

            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=27 WHERE alias='repo'";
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
                .Where(row => !PropertyLocal(row)).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            Assert.True(existing.SetEquals(current));
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
            var saved = graph.BrowseSavedSymbols(SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, "Buckets<>.Size.get.Compute", default);
            var match = Assert.Single(saved.Symbols);
            Assert.Equal(Name, match.Name);
            Assert.Equal(file + ":6", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(saved, saved, match));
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
