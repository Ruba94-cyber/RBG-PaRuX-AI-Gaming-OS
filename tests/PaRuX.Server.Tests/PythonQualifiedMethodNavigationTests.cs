using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PythonQualifiedMethodNavigationTests
{
    [Fact]
    public void Same_method_name_in_independent_classes_gets_exact_qualified_lines()
    {
        string[] lines = [
            "class Board:", "    def read(self): pass", "    class Nested:",
            "        async def read[T](self): pass", "class Card:", "    def read(self): pass"];
        var syntax = Statements(lines, [
            new("class", "Board", "", 1, 4), new("function", "read", "Board", 2, 2),
            new("class", "Nested", "Board", 3, 4), new("async-function", "read", "Board.Nested", 4, 4),
            new("class", "Card", "", 5, 6), new("function", "read", "Card", 6, 6)]);
        var rows = RepoIndexService.ProjectPythonDeclarations(syntax, lines, int.MaxValue, default);
        Assert.Equal(new[]
        {
            ("Board.read", "def Board.read", 2),
            ("Board.Nested.read", "async def Board.Nested.read", 4),
            ("Card.read", "def Card.read", 6)
        }, rows.Skip(6));
        Assert.Equal(3, rows.Count(row => row.Name == "read"));
        var capped = RepoIndexService.ProjectPythonDeclarations(syntax, lines, 6, default);
        Assert.Equal(rows.Take(6), capped);
    }

    [Fact]
    public void A_repeated_owner_method_or_unwitnessed_physical_name_cannot_gain_an_alias()
    {
        string[] lines = [
            "class Board:", "    def read(self): pass", "class board:", "    def read(self): pass",
            "class Card:", "    def open(self): pass", "    def open(self): pass",
            "    def \\", "        continued(self): pass", "    def ready(self): pass",
            "    def Kelvin(self): pass", "def unrelated(): pass"];
        var syntax = Statements(lines, [
            new("class", "Board", "", 1, 2), new("function", "read", "Board", 2, 2),
            new("class", "board", "", 3, 4), new("function", "read", "board", 4, 4),
            new("class", "Card", "", 5, 11), new("function", "open", "Card", 6, 6),
            new("function", "open", "Card", 7, 7), new("function", "continued", "Card", 8, 9),
            new("function", "ready", "Card", 10, 10), new("function", "Kelvin", "Card", 11, 11),
            new("function", "unrelated", "Card", 12, 12)]);
        var rows = RepoIndexService.ProjectPythonDeclarations(syntax, lines, int.MaxValue, default);
        Assert.Equal(("Card.ready", "def Card.ready", 10), Assert.Single(rows.Where(row => row.Name.Contains('.'))));
        Assert.Equal(2, rows.Count(row => row.Name == "open"));
        Assert.Contains(rows, row => row.Name == "Kelvin");
    }

    [Fact]
    public void Reopened_python_epoch_appends_exact_saved_alias_without_replacing_prior_rows()
    {
        using var sandbox = new FixtureDirectory();
        string repo = Directory.CreateDirectory(Path.Combine(sandbox.Root, "repo")).FullName;
        string state = Directory.CreateDirectory(Path.Combine(sandbox.Root, "state")).FullName;
        const string relativePath = "board.py";
        const string source = "class Board:\n    def read(self): pass\n";
        File.WriteAllText(Path.Combine(repo, relativePath), source);
        File.WriteAllText(Path.Combine(repo, "untouched.cs"), "class Retained {}");

        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph);
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        int reads = 0;
        SemanticIndexV2Service Open() => new(state, index)
        {
            PythonSourceForTests = _ => new FixtureParser(source, () => reads++)
        };
        var service = Open();
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        service.Sync(request);
        service.Sync(request); // Create the prior projection witness.
        string fileId = Assert.Single(graph.ListEntities("file"), row => row.Name == relativePath).Id;
        string methodId = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "read").Id;
        string otherId = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id;
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Reviewed method", Source = "owner" });
        var link = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = methodId, RelationType = "USES", Source = "owner" });
        if (graph.ListEntities("symbol").SingleOrDefault(row => row.Name == "Board.read") is { } projected)
            Assert.True(graph.DeleteEntity(projected.Id));

        using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
        {
            sql.Open();
            using var command = sql.CreateCommand();
            command.CommandText = "UPDATE semantic_python_projection SET epoch=1 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        reads = 0;
        var reopened = Open();
        var result = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(result.FullRebuild);
        Assert.Equal(0, result.ChangedFiles);
        Assert.Equal(1, reads);
        Assert.Equal(fileId, Assert.Single(graph.ListEntities("file"), row => row.Name == relativePath).Id);
        Assert.Equal(methodId, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "read").Id);
        Assert.Equal(otherId, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);

        var hit = Assert.Single(SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
            SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!, "Board.read", default, relativePath, filterFile: true).Symbols);
        Assert.Equal("Board.read", hit.Name);
        Assert.Equal(relativePath, hit.RelativePath);
        Assert.Equal(2, hit.IndexedLine);
        reopened.Sync(request);
        Assert.Equal(1, reads);
    }

    private static IReadOnlyList<PythonSyntaxProtocol.Declaration> Statements(string[] lines,
        PythonSyntaxProtocol.Declaration[] rows)
    {
        byte[] frame = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = 1, status = "ok", pythonMinor = 15,
            rows = rows.Select(row => new { kind = row.Kind, name = row.Name, scope = row.Scope, line = row.Line, endLine = row.EndLine })
        });
        return PythonSyntaxProtocol.ReadReply(1, string.Join('\n', lines), frame, 15).Declarations!;
    }

    private sealed class FixtureParser(string expected, Action read) : IPythonDeclarationSource
    {
        public bool IsAvailable => true;
        public IReadOnlyList<PythonSyntaxProtocol.Declaration>? TryRead(byte[] content, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(expected, Encoding.UTF8.GetString(content));
            read();
            return Statements(expected.Split('\n'), [new("class", "Board", "", 1, 2), new("function", "read", "Board", 2, 2)]);
        }
        public void Dispose() { }
    }

    private sealed class FixtureDirectory : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("parux-python-qualified-").FullName;
        public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(Root, recursive: true); }
    }
}
