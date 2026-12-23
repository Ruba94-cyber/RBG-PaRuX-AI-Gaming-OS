using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JavaScriptTopLevelBindingNavigationTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "parux-js-bindings-" + Guid.NewGuid().ToString("N"));
    private string Repo => Path.Combine(_base, "repo");
    private string State => Path.Combine(_base, "state");
    private static SemanticIndexSyncRequest FullScope => new() { Aliases = ["fixture"], VerifyAllHashes = true };

    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Real_top_level_binding_locations_are_saved_without_reading_values_or_nested_names(string extension)
    {
        string file = "bindings" + extension;
        Write(file, string.Join("\n", new[]
        {
            "const LIMIT = 9;",
            "let { alias: current,",
            "  inner: [ first, , second = ignoredDefault, ...others ],",
            "  ...remaining } = object;",
            "var unassigned;",
            "const tools = { run() {} };",
            "const real = () => 1;",
            "const typed = class Hidden { method() {} };",
            "function wrap() { const counter = 9; }",
            "const quoted = 'const decoy = 2';",
            "var CaseName;",
            "var casename;",
            "// const commentOnly = 2;",
            """var \u0061lias;"""
        }));
        var (graph, service) = Open();
        service.Sync(FullScope);
        AssertSaved(file, ("LIMIT",1), ("current",2), ("first",3), ("second",3), ("others",3),
            ("remaining",4), ("unassigned",5), ("tools",6), ("quoted",10));
        var symbols = graph.ListEntities("symbol");
        foreach (string absent in new[] {"alias","inner","ignoredDefault","counter","decoy","CaseName","casename","commentOnly","Hidden"})
            Assert.DoesNotContain(symbols, row => row.Name == absent);
        Assert.Single(symbols, row => row.Name == "real");
        Assert.Single(symbols, row => row.Name == "typed");
        Assert.Contains(symbols, row => row.Name == "tools.run");
        Assert.All(symbols.Where(symbol => symbol.Name is "LIMIT" or "current" or "quoted"),
            row => Assert.DoesNotContain("embeddingBase64", row.MetadataJson!));
    }

    [Fact]
    public void Incremental_binding_edits_do_not_create_or_shadow_call_edges_and_keep_untouched_ids()
    {
        Write("bindings.js", "const dispatch = 2;\nconst settingsReady = 1;");
        Write("second.mjs", "export let dispatch;");
        Write("command.js", "function dispatch() {}");
        Write("caller.js", "dispatch();\nsettingsReady();");
        Write("untouched.cs", "class Retained {}");
        var (graph, service) = Open();
        service.Sync(FullScope);

        string target = Symbol(graph, "command.js", "dispatch").Id;
        string retained = Symbol(graph, "untouched.cs", "Retained").Id;
        string replaced = Symbol(graph, "bindings.js", "settingsReady").Id;
        AssertCallsExactly(graph, target);
        Assert.Equal(target, Assert.Single(graph.ListSymbolCandidatesByName(RepoIndexService.RepoScope(Repo), "dispatch")).Id);
        Assert.Empty(graph.ListSymbolCandidatesByName(RepoIndexService.RepoScope(Repo), "settingsReady"));
        var scoped = new HashSet<string>();
        Assert.Contains("dispatch", graph.FilterNamesStillResolvable(RepoIndexService.RepoScope(Repo), ["dispatch"], scoped));
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Retain exact function link", Source = "owner" });
        var link = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = target, RelationType = "USES", Source = "owner" });

        service.Sync(FullScope);
        Assert.Equal(replaced, Symbol(graph, "bindings.js", "settingsReady").Id);
        Write("bindings.js", "\n\nconst dispatch = 3;\nconst settingsFresh = 4;");
        service.Sync(FullScope);
        AssertSaved("bindings.js", ("dispatch",3), ("settingsFresh",4));
        Assert.DoesNotContain(graph.ListEntities("symbol"), symbol => symbol.Id == replaced);
        Assert.Equal(target, Symbol(graph, "command.js", "dispatch").Id);
        Assert.Equal(retained, Symbol(graph, "untouched.cs", "Retained").Id);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, row => row.Id == link.Id);
        AssertCallsExactly(graph, target);

        // Both marked bindings remain when the only real declaration
        // is removed. Reintroducing that declaration must restore the
        // unchanged caller's old eligible edge, not any binding edge.
        Write("command.js", "function unrelated() {}");
        service.Sync(FullScope);
        string caller = Assert.Single(graph.ListEntities("file"), row => row.Name == "caller.js").Id;
        Assert.DoesNotContain(graph.GetNeighborhood(caller)!.OutgoingRelations, row => row.RelationType == "CALLS");
        Assert.Empty(graph.ListSymbolCandidatesByName(RepoIndexService.RepoScope(Repo), "dispatch"));
        Write("command.js", "function dispatch() {}");
        service.Sync(FullScope);
        AssertCallsExactly(graph, Symbol(graph, "command.js", "dispatch").Id);
        AssertSaved("bindings.js", ("dispatch",3), ("settingsFresh",4));
    }

    [Fact]
    public void Previous_JS_only_epoch_backfills_navigation_without_replacing_existing_declarations()
    {
        Write("bindings.mjs", "export const fallback = 7;\nexport function execute() {}");
        Write("not-js.cs", "class Retained {}");
        var (graph, service) = Open();
        service.Sync(FullScope);
        service.Sync(FullScope); // The explicit warm pass records the previous projection epoch.
        string previousFunction = Symbol(graph, "bindings.mjs", "execute").Id;
        string previousOther = Symbol(graph, "not-js.cs", "Retained").Id;
        if (graph.ListEntities("symbol").SingleOrDefault(row => row.Name == "fallback") is { } known)
            Assert.True(graph.DeleteEntity(known.Id));
        using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(State, "semantic-index-v2.db"), Pooling = false }.ToString()))
        {
            sql.Open();
            using var command = sql.CreateCommand();
            command.CommandText = "UPDATE semantic_javascript_projection SET epoch=11 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var reopened = new SemanticIndexV2Service(State, new RepoIndexService(graph));
        Assert.False(Assert.Single(reopened.Sync(FullScope).Repositories).FullRebuild);
        AssertSaved("bindings.mjs", ("fallback",1));
        Assert.Equal(previousFunction, Symbol(graph, "bindings.mjs", "execute").Id);
        Assert.Equal(previousOther, Symbol(graph, "not-js.cs", "Retained").Id);
        string added = Symbol(graph, "bindings.mjs", "fallback").Id;
        reopened.Sync(FullScope);
        Assert.Equal(added, Symbol(graph, "bindings.mjs", "fallback").Id);
    }

    private void AssertSaved(string file, params (string Name,int Line)[] expected)
    {
        string key = SavedRepoSymbolSearchPolicy.RepositoryKey(Repo)!;
        foreach (var (name,line) in expected)
        {
            var result = SavedRepoSymbolReader.Read(Path.Combine(State, "context-graph.db"), key, name,
                CancellationToken.None, exactRelativePath: file, filterFile: true);
            Assert.Contains(result.Symbols, row => row.Name == name && row.RelativePath == file && row.IndexedLine == line);
        }
    }

    private static void AssertCallsExactly(ContextGraphStore graph, string target)
    {
        string caller = Assert.Single(graph.ListEntities("file"), row => row.Name == "caller.js").Id;
        var edge = Assert.Single(graph.GetNeighborhood(caller)!.OutgoingRelations, row => row.RelationType == "CALLS");
        Assert.Equal(target, edge.ToEntityId);
    }

    private static ContextEntityDto Symbol(ContextGraphStore graph, string file, string name) =>
        Assert.Single(graph.ListEntities("symbol"), row => row.Name == name && row.Source!.EndsWith("::"+file, StringComparison.Ordinal));

    private (ContextGraphStore, SemanticIndexV2Service) Open()
    {
        Directory.CreateDirectory(State);
        var graph = new ContextGraphStore(State);
        var service = new SemanticIndexV2Service(State, new RepoIndexService(graph));
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = Repo });
        return (graph, service);
    }

    private void Write(string file, string contents)
    {
        Directory.CreateDirectory(Repo);
        File.WriteAllText(Path.Combine(Repo, file), contents);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(_base)) Directory.Delete(_base, true);
    }
}
