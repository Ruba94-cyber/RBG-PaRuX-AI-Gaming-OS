using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PythonStubSavedSymbolTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-python-stub-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" }, VerifyAllHashes = true };

    public PythonStubSavedSymbolTests()
    {
        _root = _fixture.CreateSubdirectory("project").FullName;
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _projector = new RepoIndexService(_graph);
        _service = new SemanticIndexV2Service(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Fact]
    public void SQLite_disambiguates_same_basename_and_retains_runtime_edges_through_stub_add_edit_remove()
    {
        Write("api.py", "# Implementation\ndef shared(): return 1\n");
        Write("main.py", "from .api import shared\nfrom .stub_only import External\nshared()\nExternal()\n");
        Write("test_api.pyi", "class StubTest: ...\n");
        _service.Sync(_request);
        var implementation = Assert.Single(Find("shared"));
        Assert.Equal("api.py", implementation.RelativePath);
        Assert.Equal(2, implementation.IndexedLine);
        var caller = FileRow("main.py");
        var oldEdges = RuntimeEdges(caller.Id);
        Assert.Contains(oldEdges, e => e.RelationType == "CALLS");
        Assert.Contains(oldEdges, e => e.RelationType == "DEPENDS_ON");

        Write("api.pyi", "# Public contract\ndef shared() -> int: ...\nclass StubOnly: ...\n");
        Write("stub_only.PYI", "class External: ...\n");
        var added = Sync();
        Assert.False(added.FullRebuild);
        Assert.Equal(0, added.ChangedFiles);
        Assert.Equal(2, Find("shared").Count);
        Assert.Equal(implementation, Assert.Single(Find("shared"), x => x.RelativePath == "api.py"));
        var stubSignature = Assert.Single(Find("shared"), x => x.RelativePath == "api.pyi");
        Assert.Equal(2, stubSignature.IndexedLine);
        Assert.Contains(_graph.ListEntities("symbol"), item => item.Name == "shared"
            && item.MetadataJson!.Contains("api.pyi", StringComparison.Ordinal)
            && item.MetadataJson.Contains("int: ...", StringComparison.Ordinal));
        Assert.NotEqual(FileRow("api.py").Id, FileRow("api.pyi").Id);
        Assert.Equal(oldEdges.Select(x => x.Id), RuntimeEdges(caller.Id).Select(x => x.Id));
        Assert.Empty(RuntimeEdges(FileRow("test_api.pyi").Id));
        Assert.Empty(RuntimeEdges(FileRow("api.pyi").Id));

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        Write("api.pyi", "# Public contract\n\ndef shared() -> str: ...\nclass RevisedStub: ...\n");
        Assert.Equal(1, Sync().ChangedFiles);
        Assert.Equal("api.pyi", Assert.Single(projected));
        Assert.Empty(Find("StubOnly"));
        Assert.Equal(4, Assert.Single(Find("RevisedStub")).IndexedLine);
        Assert.Equal(3, Assert.Single(Find("shared"), x => x.RelativePath == "api.pyi").IndexedLine);
        projected.Clear();
        Assert.Equal(0, Sync().ChangedFiles);
        Assert.Empty(projected);

        File.Delete(Path.Combine(_root, "api.pyi"));
        Assert.Equal(1, Sync().RemovedFiles);
        Assert.Equal(implementation, Assert.Single(Find("shared")));
        Assert.Equal(oldEdges.Select(x => x.Id), RuntimeEdges(caller.Id).Select(x => x.Id));
    }

    [Fact]
    public void Cold_graph_keeps_the_runtime_target_with_a_same_name_stub_already_present()
    {
        Write("api.pyi", "class StubApi: ...\ndef shared() -> int: ...\n");
        Write("api.py", "def shared(): return 1\n");
        Write("client.py", "from .api import shared\nshared()\n");
        Assert.True(Sync().FullRebuild);
        var edges = RuntimeEdges(FileRow("client.py").Id);
        Assert.Equal(FileRow("api.py").Id, Assert.Single(edges, x => x.RelationType == "DEPENDS_ON").ToEntityId);
        string callTarget = Assert.Single(edges, x => x.RelationType == "CALLS").ToEntityId;
        var called = Assert.Single(_graph.ListEntities("symbol"), item => item.Id == callTarget);
        Assert.EndsWith("::api.py", called.Source, StringComparison.Ordinal);
        Assert.Equal(2, Find("shared").Count);
    }

    [Fact]
    public void Managed_ast_entry_receives_only_the_captured_stub_and_optional_noop_does_not_start_it()
    {
        Write("api.PYI", "class PublicApi:\n    async def Kelvin(self) -> int: ...\n");
        Write("neighbor.go", "package fixture\nfunc GoOnly() {}\n");
        _service.Sync(_request);
        var original = Assert.Single(Find("PublicApi"));
        Assert.DoesNotContain(_graph.ListEntities("symbol"), item => item.Name == "Kelvin");

        int starts = 0;
        var parser = new FixtureParser();
        _service.PythonSourceForTests = _ => { starts++; return parser; };
        Assert.Equal(0, Sync().ChangedFiles);
        Assert.Equal(original, Assert.Single(Find("PublicApi")));
        Assert.Equal("class PublicApi:\n    async def Kelvin(self) -> int: ...\n", Assert.Single(parser.Reads));
        Assert.True(parser.Disposed);
        var exact = Assert.Single(Find("Kelvin"), x => x.Name == "Kelvin");
        Assert.Equal("api.PYI", exact.RelativePath);
        Assert.Equal(2, exact.IndexedLine);
        Assert.Contains(_graph.ListEntities("symbol"), item => item.Name == "Kelvin"
            && item.MetadataJson!.Contains("PublicApi.Kelvin", StringComparison.Ordinal));
        Assert.Contains(_graph.ListEntities("symbol"), item => item.Name == "Kelvin"
            && item.MetadataJson!.Contains("python-3.15.1", StringComparison.Ordinal));
        _service.Sync(_request);
        Assert.Equal(1, starts);
    }

    [Fact]
    public void Detached_projection_matches_live_stub_symbols_and_has_no_runtime_dependency_on_stub()
    {
        RepoIndexStageEvidence.InputFile[] input =
        [
            new("api.pyi", "class Exported:\n    def load(self) -> int: ...\n"u8.ToArray()),
            new("consumer.py", "from .api import Exported\nExported()\n"u8.ToArray()),
            new("client.js", "import './api.pyi';\nExported();\n"u8.ToArray())
        ];
        foreach (var file in input) Write(file.RelativePath, Encoding.UTF8.GetString(file.Content.Span));
        _service.Sync(_request);
        var evidence = RepoIndexStageEvidence.Build(_root, input, default);
        var stage = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(_root, input, evidence.SnapshotSha256, default);
        Assert.Equal(0, evidence.DependencyRelations);
        Assert.Equal(0, evidence.CallRelations);
        Assert.Empty(RuntimeEdges(FileRow("client.js").Id));
        Assert.Empty(RuntimeEdges(FileRow("consumer.py").Id));
        Assert.Empty(RuntimeEdges(FileRow("api.pyi").Id));
        var stored = _graph.ListEntities("symbol").Select(x => Project(x.Name, x.MetadataJson!)).OrderBy(x => x.Name).ToArray();
        var detached = stage.Entities.Where(x => x.Kind == RepoIndexStageEvidence.EntityKind.Symbol).Select(x => Project(x.Name, x.MetadataJson!))
            .OrderBy(x => x.Name).ToArray();
        Assert.Equal(stored, detached);
        Assert.Contains(("load", "api.pyi", 2), stored);
    }

    private static (string Name, string Path, int Line) Project(string name, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return (name, doc.RootElement.GetProperty("relativePath").GetString()!, doc.RootElement.GetProperty("line").GetInt32());
    }

    private SemanticRepositorySyncResult Sync() => Assert.Single(_service.Sync(_request).Repositories);
    private ContextEntityDto FileRow(string path) => Assert.Single(_graph.ListEntities("file"), row => row.Name == path);
    private ContextRelationDto[] RuntimeEdges(string id) => _graph.GetNeighborhood(id)!.OutgoingRelations
        .Where(x => x.RelationType is "CALLS" or "DEPENDS_ON" or "TESTS").OrderBy(x => x.Id).ToArray();
    private IReadOnlyList<SavedRepoSymbol> Find(string query) => SavedRepoSymbolReader.Read(Path.Combine(_state, "context-graph.db"),
        SavedRepoSymbolSearchPolicy.RepositoryKey(_root)!, query, default).Symbols;
    private void Write(string path, string body) => File.WriteAllText(Path.Combine(_root, path), body);
    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_state, "context-graph.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_state, "semantic-index-v2.db"));
        _fixture.Delete(recursive: true);
    }
    private sealed class FixtureParser : IPythonDeclarationSource
    {
        public bool IsAvailable => !Disposed;
        public bool Disposed { get; private set; }
        public List<string> Reads { get; } = [];
        public IReadOnlyList<PythonSyntaxProtocol.Declaration>? TryRead(byte[] bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Reads.Add(Encoding.UTF8.GetString(bytes));
            return [new("class", "PublicApi", "", 1, 2), new("async-function", "Kelvin", "PublicApi", 2, 2)];
        }
        public void Dispose() => Disposed = true;
    }
}
