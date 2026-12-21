using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpScriptSavedSymbolsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-script-symbol-fixture-");
    private string Repo => _root.CreateSubdirectory("repo").FullName;
    private string State => _root.CreateSubdirectory("state").FullName;
    private const string ScriptPath = "tools/Notes.CSX";

    private const string Script = """
        #load "./nonexistent-fixture.csx"
        #r "nonexistent-fixture.dll"
        #line 700 "virtual-fixture.cs"
        int FormatFixtureNote(int input) => input + 1;
        class ScriptNote
        {
            public int Topic() => 3;
        }
        // class CommentImpostor {}
        var example = "int StringImpostor() => 5;";
        """;

    [Fact]
    public void Script_syntax_has_literal_physical_declarations_without_resolving_references_or_falling_back()
    {
        var lines = Script.Split('\n');
        var indexed = RepoIndexService.ExtractSymbols(ScriptPath, lines);
        Assert.Equal(4, Assert.Single(indexed, row => row.Name == "FormatFixtureNote").LineNumber);
        Assert.Equal(5, Assert.Single(indexed, row => row.Name == "ScriptNote").LineNumber);
        Assert.Equal(7, Assert.Single(indexed, row => row.Name == "Topic").LineNumber);
        Assert.DoesNotContain(indexed, row => row.Name is "CommentImpostor" or "StringImpostor");
        Assert.Empty(RepoIndexService.ExtractSymbols("broken.csx", ["class LooksValid {}", "int Broken("]));
        Assert.Empty(RepoIndexService.ExtractSymbols("over-budget.csx", [new string(' ', 256 * 1024 + 1), "class Hidden {}"]));
        Assert.Throws<OperationCanceledException>(() => RepoIndexService.ExtractSymbols(ScriptPath, lines, new(canceled: true)));
    }

    [Fact]
    public void Registered_exact_navigation_tracks_a_changed_script_and_leaves_existing_cs_ids_and_scope_intact()
    {
        string repo = Repo, state = State;
        Write(repo, ScriptPath, Script);
        Write(repo, "Control.cs", "class StableFixture { public int StableRead() => 3; }");
        Write(repo, "Caller.cs", "class CallerFixture { public int CallerRead() => FormatFixtureNote(4); }");
        string other = _root.CreateSubdirectory("second").FullName;
        Write(other, ScriptPath, "\n\n" + Script);

        var graph = new ContextGraphStore(state);
        var projector = Projector(graph);
        var index = new SemanticIndexV2Service(state, projector);
        index.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        index.Register(new RegisterSemanticRepositoryRequest { Alias = "other", RepositoryRoot = other });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        Assert.True(Assert.Single(index.Sync(request).Repositories).FullRebuild);
        index.Sync(request); // Existing ordinary C# projection epoch is independent.
        index.Sync(new SemanticIndexSyncRequest { Aliases = ["other"], VerifyAllHashes = true });

        string key = SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!;
        string secondKey = SavedRepoSymbolSearchPolicy.RepositoryKey(other)!;
        string db = Path.Combine(state, "context-graph.db");
        const string query = "FormatFixtureNote";
        SavedRepoSymbolSearchResult Matches(string exactKey) => SavedRepoSymbolReader.Read(db, exactKey, query, default);
        SavedRepoSymbolSearchResult Jump(string exactKey, int start) =>
            SavedRepoSymbolReader.Read(db, exactKey, "", default, ScriptPath, startLine: start);
        var captured = Matches(key);
        var old = Assert.Single(captured.Symbols);
        Assert.Equal(new SavedRepoSymbol(query, ScriptPath, 4), old);
        Assert.Equal(4, SavedRepoSymbolSearchPolicy.LineWindowForMatch(captured, captured, old, key, query)!.StartLine);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(Jump(key, 4), key, old));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(Jump(secondKey, 4), key, old));
        Assert.Null(SavedRepoSymbolSearchPolicy.LineWindowForMatch(captured with { }, captured, old, key, query));

        var ordinarySource = RepoIndexService.RepoScope(repo) + "Control.cs";
        string beforeFile = graph.GetEntityBySource("file", ordinarySource)!.Id;
        string beforeSymbol = Assert.Single(graph.ListEntitiesBySource("symbol", ordinarySource),
            row => row.Name == "StableFixture").Id;
        var manual = graph.CreateRelation(new()
        {
            FromEntityId = beforeFile, ToEntityId = beforeSymbol, RelationType = "MANUAL_WITNESS", Source = "manual"
        });
        string scriptSource = RepoIndexService.RepoScope(repo) + ScriptPath;
        string beforeScriptFile = graph.GetEntityBySource("file", scriptSource)!.Id;

        var touched = new List<string>();
        projector.AfterFileProjectedForTest = touched.Add;
        Assert.Equal(0, Assert.Single(index.Sync(request).Repositories).ChangedFiles);
        Assert.Empty(touched);
        // Same physical file scope, new declaration line: no cross-alias repair or fresh execution.
        Write(repo, ScriptPath, "\n" + Script);
        var delta = Assert.Single(index.Sync(request).Repositories);
        Assert.False(delta.FullRebuild);
        Assert.Equal(1, delta.ChangedFiles);
        Assert.Equal(new[] { ScriptPath }, touched);

        var moved = Matches(key);
        var current = Assert.Single(moved.Symbols);
        Assert.Equal(new SavedRepoSymbol(query, ScriptPath, 5), current);
        Assert.Null(SavedRepoSymbolSearchPolicy.LineWindowForMatch(moved, captured, old, key, query));
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(Jump(key, 5), key, current));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsLineWindowAnchor(Jump(key, 4), key, old));
        Assert.Equal(6, Assert.Single(Matches(secondKey).Symbols).IndexedLine);
        Assert.Equal(beforeFile, graph.GetEntityBySource("file", ordinarySource)!.Id);
        Assert.Equal(beforeSymbol, Assert.Single(graph.ListEntitiesBySource("symbol", ordinarySource),
            row => row.Name == "StableFixture").Id);
        Assert.NotEqual(beforeScriptFile, graph.GetEntityBySource("file", scriptSource)!.Id);
        Assert.Contains(graph.ExportSnapshot().Relations, relation => relation.Id == manual.Id
            && relation.FromEntityId == beforeFile && relation.ToEntityId == beforeSymbol);
        Assert.DoesNotContain(graph.ListCallCandidatesBySourcePrefix(RepoIndexService.RepoScope(repo)),
            row => row.Source == scriptSource);
        Assert.Equal(("[]", "[]"), ExactTopology(graph, repo, scriptSource));
        Assert.DoesNotContain(graph.ExportSnapshot().Relations, row => row.RelationType is "CALLS" or "DEPENDS_ON" or "TESTS");
    }

    [Fact]
    public void Ordinary_and_detached_exact_projection_include_the_same_script_symbols_but_no_script_topology()
    {
        string repo = Repo;
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ScriptPath] = Script.Replace("./nonexistent-fixture.csx", "./stable.cs", StringComparison.Ordinal),
            ["tools/Notes.test.js"] = "import './Notes.CSX';\nexport function readFixture() { return FormatFixtureNote(3); }",
            ["tools/stable.cs"] = "class StableClass {}"
        };
        var files = inputs.Select(pair =>
            new RepoIndexStageEvidence.InputFile(pair.Key, Encoding.UTF8.GetBytes(pair.Value))).ToArray();
        foreach (var pair in inputs) Write(repo, pair.Key, pair.Value);
        var graph = new ContextGraphStore(State);
        var live = Projector(graph);
        live.ReindexFiles(repo, inputs.Keys);
        var dto = RepoIndexStageEvidence.Build(repo, files, default);
        var staged = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(repo, files, dto.SnapshotSha256, default);
        string scriptSource = RepoIndexService.RepoScope(repo) + ScriptPath;

        var actual = graph.ListEntitiesBySource("symbol", scriptSource)
            .Select(row => (row.Name, row.MetadataJson)).OrderBy(row => row.Name, StringComparer.Ordinal).ToArray();
        Assert.Contains(actual, row => row.Name == "FormatFixtureNote");
        string fileStage = Assert.Single(staged.Entities, row => row.Source == scriptSource
            && row.Kind == RepoIndexStageEvidence.EntityKind.File).StageId;
        Assert.Equal(actual, staged.Entities.Where(row => row.Source == scriptSource &&
                row.Kind == RepoIndexStageEvidence.EntityKind.Symbol)
            .Select(row => (row.Name, row.MetadataJson)).OrderBy(row => row.Name, StringComparer.Ordinal).ToArray());
        var topology = Assert.Single(staged.Topology, row => row.FileStageId == fileStage);
        Assert.Equal(("[]", "[]"), (topology.ImportsJson, topology.CallsJson));
        Assert.Equal(("[]", "[]"), ExactTopology(graph, repo, scriptSource));
        Assert.DoesNotContain(staged.Edges, row => row.Kind is RepoIndexStageEvidence.EdgeKind.Calls
            or RepoIndexStageEvidence.EdgeKind.DependsOn or RepoIndexStageEvidence.EdgeKind.Tests);
        Assert.DoesNotContain(graph.ExportSnapshot().Relations, row => row.RelationType is "CALLS" or "DEPENDS_ON" or "TESTS");
    }

    private static RepoIndexService Projector(ContextGraphStore graph) => new(graph)
    {
        GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int, long)>()
    };

    private static (string Imports, string Calls) ExactTopology(ContextGraphStore graph, string repo, string source)
    {
        var row = Assert.Single(graph.EnumerateTopologyInputs(RepoIndexService.RepoScope(repo)), row => row.Source == source);
        return (row.ImportsJson, row.CallsJson);
    }

    private static void Write(string root, string relative, string body)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
    }

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(State, "*.db"))
            SqlitePoolIsolation.ClearDatabasePools(file);
        _root.Delete(recursive: true);
    }
}
