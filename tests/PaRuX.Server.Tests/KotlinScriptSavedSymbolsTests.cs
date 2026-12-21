using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KotlinScriptSavedSymbolsTests
{
    [Fact]
    public void Kotlin_script_locations_require_a_bounded_literal_standalone_named_declaration()
    {
        string[] lines =
        [
            "fun suffix(value: String): String = value",
            "/* outer",
            "  /* nested */ fun HiddenComment() = 0",
            "*/",
            "val fixture = \"\"\"",
            "fun HiddenRaw() = 0",
            "\"\"\"",
            "plugins {",
            "    fun NotTopLevel() = 0",
            "}",
            "class BuildOptions {",
            "    fun HiddenMember() = 0",
            "}",
            "fun Multi(",
            "    input: String",
            ") = input",
            "run( namer(",
            "fun HiddenContinuation() = 0",
            "))",
            "interface TaskMarker",
            "fun Dup(value: Int) = value",
            "fun dup(value: String) = value",
            "fun Escaped`not a name`() = 0",
            "NotADeclaration()",
            "val uncertain = \"${ nested(\"fake\") }\"",
            "fun UnknownScope() = 0"
        ];
        Assert.Equal(new[]
        {
            ("suffix", "fun suffix", 1), ("BuildOptions", "class BuildOptions", 11), ("TaskMarker", "interface TaskMarker", 20)
        }, RepoIndexService.ExtractSymbols("build.gradle.kts", lines));
        Assert.Empty(RepoIndexService.ExtractSymbols("build.gradle", ["fun suffix(value: String) = value"]));
        Assert.Empty(RepoIndexService.ExtractSymbols("wrong.kts", ["run(]", "fun NotConfirmed() = 0"]));
        Assert.Empty(RepoIndexService.ExtractSymbols("lookalikes.kts",
            ["fun Malformed(7) = 0", "fun Comparison() == 0", "fun Arrow() => 0", "callOnly()"]));
        Assert.Throws<OperationCanceledException>(() =>
            RepoIndexService.ExtractSymbols("build.gradle.kts", lines, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void V2_cold_and_changed_sync_navigate_exact_script_locations_without_touching_other_saved_ids()
    {
        using var sandbox = new DisposableProject();
        string repo = sandbox.Repo, state = sandbox.State;
        const string relative = "build.gradle.kts", control = "stable.cs";
        File.WriteAllText(Path.Combine(repo, relative), "fun pinnedBuild(value: String): String = value\ninterface FirstShape\n");
        File.WriteAllText(Path.Combine(repo, control), "class Retained {}\n");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph)
        {
            GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int, long)>()
        };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        Assert.True(Assert.Single(service.Sync(request).Repositories).FullRebuild);
        service.Sync(request); // Settle the existing C# declaration epoch before comparing the script-only delta.
        string key = SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!;
        string db = Path.Combine(state, "context-graph.db");
        SavedRepoSymbolSearchResult Read(string query, string file) =>
            SavedRepoSymbolReader.Read(db, key, query, default, file, filterFile: true);
        string FindId(string kind, string name) =>
            Assert.Single(graph.ListEntities(kind), entity => entity.Name == name).Id;

        Assert.Equal(new SavedRepoSymbol("pinnedBuild", relative, 1),
            Assert.Single(Read("pinnedBuild", relative).Symbols));
        Assert.Equal(new SavedRepoSymbol("FirstShape", relative, 2),
            Assert.Single(Read("FirstShape", relative).Symbols));
        string siblingFile = FindId("file", control), siblingSymbol = FindId("symbol", "Retained");
        var touched = new List<string>();
        index.AfterFileProjectedForTest = touched.Add;
        Assert.Equal(0, Assert.Single(service.Sync(request).Repositories).ChangedFiles);
        Assert.Empty(touched);

        File.WriteAllText(Path.Combine(repo, relative), "// current\nfun pinnedBuild(value: String): String = value\ninterface NewShape\n");
        var report = Assert.Single(service.Sync(request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(1, report.ChangedFiles);
        Assert.Equal(new[] { relative }, touched);
        Assert.Equal(new SavedRepoSymbol("pinnedBuild", relative, 2),
            Assert.Single(Read("pinnedBuild", relative).Symbols));
        Assert.Empty(Read("FirstShape", relative).Symbols);
        Assert.Equal(new SavedRepoSymbol("NewShape", relative, 3),
            Assert.Single(Read("NewShape", relative).Symbols));
        Assert.Equal(siblingFile, FindId("file", control));
        Assert.Equal(siblingSymbol, FindId("symbol", "Retained"));
        Assert.Equal(new SavedRepoSymbol("Retained", control, 1),
            Assert.Single(Read("Retained", control).Symbols));
    }

    private sealed class DisposableProject : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-kotlin-locations-");
        public string Repo => _root.CreateSubdirectory("repo").FullName;
        public string State => _root.CreateSubdirectory("state").FullName;
        public void Dispose()
        {
            foreach (string file in Directory.EnumerateFiles(State, "*.db"))
                SqlitePoolIsolation.ClearDatabasePools(file);
            _root.Delete(recursive: true);
        }
    }
}
