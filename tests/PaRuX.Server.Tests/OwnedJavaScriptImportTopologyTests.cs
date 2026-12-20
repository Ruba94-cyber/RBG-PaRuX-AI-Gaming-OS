using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OwnedJavaScriptImportTopologyTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-owned-js-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" } };

    public OwnedJavaScriptImportTopologyTests()
    {
        _root = _fixture.CreateSubdirectory(".parux-agents").CreateSubdirectory("fixture").FullName;
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _projector = new RepoIndexService(_graph);
        _service = new SemanticIndexV2Service(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    private static readonly string[] Module =
    [
        "import { value } from './real.js';",
        "export { renamed } from './reexport.js';",
        "const fake = `import('./template.js')`;",
        "// import('./comment.js')",
        "const script = \"require('./string.js')\";",
        "async function nested() { return import('./dynamic.js'); }",
        "export const selected = await import('./awaited.js');"
    ];

    [Fact]
    public void Full_incremental_and_captured_stage_agree_on_exact_module_edges()
    {
        string[] targets = ["real.js", "reexport.js", "template.js", "comment.js", "string.js", "dynamic.js", "awaited.js"];
        Dictionary<string, string> source = targets.ToDictionary(path => path, _ => "export const value = 1;");
        source["main.mjs"] = string.Join('\n', Module);
        foreach (var (path, text) in source) Write(path, text);
        _service.Sync(_request);
        Assert.Equal(new[] { "awaited.js", "real.js", "reexport.js" }, Imports("main.mjs"));
        var importer = File("main.mjs");

        var captures = source.Select(pair => new RepoIndexStageEvidence.InputFile(pair.Key,
            Encoding.UTF8.GetBytes(pair.Value))).ToArray();
        // The detached projection must parse only the captured bytes, even
        // when the same live source would yield a different valid dependency.
        Write("main.mjs", "import './template.js';");
        string digest = RepoIndexStageEvidence.Build(_root, captures, default).SnapshotSha256;
        var staged = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(_root, captures, digest, default);
        var byId = staged.Entities.ToDictionary(row => row.StageId, StringComparer.Ordinal);
        var detached = staged.Edges.Where(edge => edge.Kind == RepoIndexStageEvidence.EdgeKind.DependsOn)
            .Select(edge => byId[edge.ToStageId].Name).OrderBy(value => value).ToArray();
        Assert.Equal(Imports("main.mjs"), detached);
        Write("main.mjs", source["main.mjs"]);

        _service.Sync(_request);
        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        System.IO.File.Delete(Path.Combine(_root, "reexport.js"));
        Assert.False(Assert.Single(_service.Sync(_request).Repositories).FullRebuild);
        Assert.Equal(new[] { "awaited.js", "real.js" }, Imports("main.mjs"));
        Assert.DoesNotContain("main.mjs", projected);
        Assert.Equal(importer.Id, File("main.mjs").Id);
        Write("reexport.js", source["reexport.js"]);
        _service.Sync(_request);
        Assert.Equal(detached, Imports("main.mjs"));
        Assert.DoesNotContain("main.mjs", projected);
    }

    [Fact]
    public void Warm_upgrade_only_withdraws_stale_owned_edges_for_selected_workspace_without_changing_symbols()
    {
        Write("main.cjs", "// require('./fake.js')\nfunction retained() {}");
        Write("fake.js", "export const value = 1;");
        Write("legacy.ts", "import value from './fake.js';");
        _service.Sync(_request);
        _service.Sync(_request);

        string other = _fixture.CreateSubdirectory(".parux-agents").CreateSubdirectory("another").FullName;
        System.IO.File.WriteAllText(Path.Combine(other, "another.mjs"), "export const visible = 1;");
        System.IO.File.WriteAllText(Path.Combine(other, "remote.js"), "export const existing = 1;");
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "another", RepositoryRoot = other });
        var otherRequest = new SemanticIndexSyncRequest { Aliases = new() { "another" } };
        _service.Sync(otherRequest);
        _service.Sync(otherRequest);

        var importer = File("main.cjs");
        var retained = Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "retained");
        Assert.Equal(new[] { "fake.js" }, Imports("legacy.ts"));
        AddEdge("main.cjs", "fake.js", RepoIndexService.RepoScope(_root));
        var manual = AddEdge("main.cjs", "fake.js", "owner");
        var unrelated = AddEdge("another.mjs", "remote.js", RepoIndexService.RepoScope(other));
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "CREATE TABLE IF NOT EXISTS semantic_owned_javascript_topology (alias TEXT PRIMARY KEY COLLATE NOCASE, repository_root TEXT NOT NULL, synced_utc TEXT NOT NULL, epoch INTEGER NOT NULL); DELETE FROM semantic_owned_javascript_topology WHERE alias='fixture';";
        sql.ExecuteNonQuery();

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Empty(Imports("main.cjs"));
        Assert.Equal(new[] { "fake.js" }, Imports("legacy.ts"));
        Assert.Equal(importer.Id, File("main.cjs").Id);
        Assert.Equal(retained.Id, Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "retained").Id);
        Assert.Contains(_graph.GetNeighborhood(importer.Id)!.OutgoingRelations, edge => edge.Id == manual.Id);
        Assert.Contains(_graph.GetNeighborhood(File("another.mjs").Id)!.OutgoingRelations, edge => edge.Id == unrelated.Id);
        Assert.Equal(0, Assert.Single(reopened.Sync(_request).Repositories).ChangedFiles);
        Assert.Empty(projected);
    }

    [Theory]
    [InlineData(".mjs", "import value from './fake.js';\nfunction incomplete(")]
    [InlineData(".mjs", "import './escape\\u0064.js';\nconst fake = \"require('./fake.js')\";")]
    [InlineData(".cjs", "const value=require('./fake.js');\nrequire = substitute;")]
    [InlineData(".cjs", "function nested(){return require('./fake.js');}")]
    [InlineData(".cjs", "import value from './fake.js';")]
    public void Owned_mode_does_not_replace_missing_or_ambiguous_ast_with_text_hints(string extension, string source) =>
        Assert.Empty(RepoIndexService.ExtractImportSpecs("source" + extension, source.Split('\n')));

    private ContextEntityDto File(string name) => Assert.Single(_graph.ListEntities("file"), row => row.Name == name);
    private ContextRelationDto AddEdge(string from, string to, string scope) =>
        _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = File(from).Id, ToEntityId = File(to).Id, Source = scope, RelationType = "DEPENDS_ON" });
    private string[] Imports(string source) =>
        _graph.GetNeighborhood(File(source).Id)!.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON" && item.Source != "owner")
            .Select(item => Assert.Single(_graph.ListEntities("file"), row => row.Id == item.ToEntityId).Name)
            .OrderBy(item => item).ToArray();
    private void Write(string relative, string source) =>
        System.IO.File.WriteAllText(Path.Combine(_root, relative), source);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _fixture.Delete(recursive: true);
    }
}
