using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TypeScriptExtensionlessTopologyTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-ts-extensionless-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" } };

    public TypeScriptExtensionlessTopologyTests()
    {
        _root = _fixture.CreateSubdirectory(".parux-agents").CreateSubdirectory("fixture").FullName;
        Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(_root, out _));
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _projector = new RepoIndexService(_graph);
        _service = new SemanticIndexV2Service(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Fact]
    public void Extensionless_import_cannot_link_unrelated_language_but_tracks_single_script_on_add_and_remove()
    {
        Write("main.ts", "import { value } from './helper';\nexport function start() { return value(); }");
        Write("helper.cs", "public class Helper { }");
        _service.Sync(_request);
        Assert.Empty(Imports("main.ts"));

        Write("helper.ts", "export function value() { return 7; }");
        Assert.Equal(0, Assert.Single(_service.Sync(_request).Repositories).ChangedFiles);
        Assert.Equal("helper.ts", FileById(Assert.Single(Imports("main.ts")).ToEntityId).Name);

        System.IO.File.Delete(Path.Combine(_root, "helper.ts"));
        _service.Sync(_request);
        Assert.Empty(Imports("main.ts"));
    }

    [Fact]
    public void A_second_script_or_index_clears_the_old_edge_without_rebuilding_the_importer()
    {
        Write("main.ts", "import { value } from './helper';\nexport function start() { return value(); }");
        Write("helper.ts", "export function value() { return 7; }");
        _service.Sync(_request);
        string importer = File("main.ts").Id;
        string original = Assert.Single(Imports("main.ts")).ToEntityId;
        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;

        Write("helper.tsx", "export function value() { return 9; }");
        Assert.False(Assert.Single(_service.Sync(_request).Repositories).FullRebuild);
        Assert.Empty(Imports("main.ts"));
        Assert.Equal(new[] { "helper.tsx" }, projected);
        Assert.Equal(importer, File("main.ts").Id);
        System.IO.File.Delete(Path.Combine(_root, "helper.tsx"));
        _service.Sync(_request);
        Assert.Equal(original, Assert.Single(Imports("main.ts")).ToEntityId);

        Write("helper/index.mts", "export function value() { return 11; }");
        _service.Sync(_request);
        Assert.Empty(Imports("main.ts"));
        System.IO.File.Delete(Path.Combine(_root, "helper.ts"));
        _service.Sync(_request);
        Assert.Equal("helper/index.mts", FileById(Assert.Single(Imports("main.ts")).ToEntityId).Name);
        Assert.Equal(importer, File("main.ts").Id);
    }

    [Fact]
    public void Warm_upgrade_removes_only_the_owned_stale_edge_and_preserves_existing_symbols_and_owner_links()
    {
        Write("main.ts", "import { value } from './helper';\nexport function start() { return value(); }");
        Write("helper.cs", "public class Helper { }");
        _service.Sync(_request);
        _service.Sync(_request);
        ContextEntityDto source = File("main.ts");
        string target = File("helper.cs").Id;
        string function = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "start").Id;
        string scope = source.Source![..^"main.ts".Length];
        var stale = _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = source.Id, ToEntityId = target, Source = scope, RelationType = "DEPENDS_ON" });
        var note = _graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Owner fixture", Source = "owner" });
        var owner = _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = source.Id, ToEntityId = note.Id, Source = "owner", RelationType = "DEPENDS_ON" });
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "DROP TABLE IF EXISTS semantic_typescript_topology;";
        sql.ExecuteNonQuery();

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(source.Id, File("main.ts").Id);
        Assert.Equal(target, File("helper.cs").Id);
        Assert.Equal(function, Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "start").Id);
        Assert.DoesNotContain(_graph.GetNeighborhood(source.Id)!.OutgoingRelations, edge => edge.Id == stale.Id);
        Assert.Contains(_graph.GetNeighborhood(source.Id)!.OutgoingRelations, edge => edge.Id == owner.Id);
        sql.CommandText = "SELECT epoch FROM semantic_typescript_topology WHERE alias='fixture';";
        Assert.Equal(1L, sql.ExecuteScalar());
        Assert.Equal(0, Assert.Single(reopened.Sync(_request).Repositories).ChangedFiles);
        Assert.Empty(projected);
    }

    [Fact]
    public void Resolver_keeps_explicit_emitted_priority_and_refuses_nonliteral_relative_signals()
    {
        var index = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "helper.ts", "helper.js", "helper/index.mts", "foreign.cs" };
        Assert.Equal("helper.js", Assert.Single(RepoIndexService.ResolveImportSpecs(_root, "main.ts", ["./helper.js"], index)));
        Assert.Empty(RepoIndexService.ResolveImportSpecs(_root, "main.ts", ["./helper"], index));
        Assert.Equal("helper/index.mts", Assert.Single(RepoIndexService.ResolveImportSpecs(_root, "main.ts", ["./helper/"], index)));
        Assert.Empty(RepoIndexService.ResolveImportSpecs(_root, "main.ts",
            ["helper", "./helper?x", "./helper#x", "./foreign", "../helper", "./."], index));
        Assert.Equal("helper.ts", Assert.Single(RepoIndexService.ResolveImportSpecs(_root, "main.ts",
            ["./helper.js"], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "helper.ts", "foreign.cs" })));
    }

    private ContextEntityDto File(string name) => Assert.Single(_graph.ListEntities("file"), row => row.Name == name);
    private ContextEntityDto FileById(string id) => Assert.Single(_graph.ListEntities("file"), row => row.Id == id);
    private IReadOnlyList<ContextRelationDto> Imports(string source) =>
        _graph.GetNeighborhood(File(source).Id)!.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON" && item.Source != "owner").ToArray();

    private void Write(string relative, string source)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, source);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _fixture.Delete(recursive: true);
    }
}
