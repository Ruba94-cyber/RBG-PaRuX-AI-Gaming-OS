using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JvmImportTopologyTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-jvm-imports-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" } };

    public JvmImportTopologyTests()
    {
        _root = _fixture.CreateSubdirectory(".parux-agents").CreateSubdirectory("fixture").FullName;
        Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(_root, out _));
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _projector = new RepoIndexService(_graph);
        _service = new SemanticIndexV2Service(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Theory]
    [InlineData(".java", ".kt")]
    [InlineData(".kt", ".java")]
    public void Same_language_competitor_withdraws_only_owned_edge_without_reprojecting_importer(
        string extension, string otherExtension)
    {
        string importer = "Caller" + extension, target = "a/Target" + extension, competitor = "b/Target" + extension;
        Write(importer, "import demo.Target;\nclass Caller {}\n");
        Write(target, "package demo;\nclass Target {}\n");
        _service.Sync(_request);
        ContextEntityDto caller = File(importer);
        string symbol = Declaration(importer, "Caller").Id;
        string original = File(target).Id;
        ContextRelationDto owner = AddOwnerLink(caller, original);
        Assert.Equal(original, Assert.Single(Imports(importer)).ToEntityId);

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        string foreign = "foreign/Target" + otherExtension;
        Write(foreign, "class Target {}\n");
        Assert.False(Sync().FullRebuild);
        Assert.Equal(original, Assert.Single(Imports(importer)).ToEntityId);
        Assert.Equal(new[] { foreign }, projected);
        projected.Clear();

        Write(competitor, "package other;\nclass Target {}\n");
        SemanticRepositorySyncResult changed = Sync();
        Assert.False(changed.FullRebuild);
        Assert.Equal(0, changed.ChangedFiles);
        Assert.Empty(Imports(importer));
        Assert.Equal(new[] { competitor }, projected);
        Assert.Equal(caller.Id, File(importer).Id);
        Assert.Equal(symbol, Declaration(importer, "Caller").Id);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);

        projected.Clear();
        System.IO.File.Delete(Path.Combine(_root, competitor));
        Assert.False(Sync().FullRebuild);
        Assert.Empty(projected);
        Assert.Equal(original, Assert.Single(Imports(importer)).ToEntityId);
    }

    [Theory]
    [InlineData(".java")]
    [InlineData(".kt")]
    public void Warm_upgrade_heals_legacy_stale_edge_preserving_files_symbols_and_owner_links(string extension)
    {
        string importer = "Caller" + extension, target = "a/Target" + extension, competitor = "b/Target" + extension;
        Write(importer, "import demo.Target;\nclass Caller {}\n");
        Write(target, "package demo;\nclass Target {}\n");
        Write(competitor, "package other;\nclass Target {}\n");
        _service.Sync(_request);
        Assert.Empty(Imports(importer));

        ContextEntityDto caller = File(importer);
        string currentTarget = File(target).Id;
        string symbol = Declaration(importer, "Caller").Id;
        string scope = caller.Source![..^importer.Length];
        ContextRelationDto owner = AddOwnerLink(caller, currentTarget);
        ContextRelationDto stale = _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = caller.Id, ToEntityId = currentTarget, Source = scope, RelationType = "DEPENDS_ON" });

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "DROP TABLE IF EXISTS semantic_jvm_import_topology;";
        sql.ExecuteNonQuery();

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(caller.Id, File(importer).Id);
        Assert.Equal(currentTarget, File(target).Id);
        Assert.Equal(symbol, Declaration(importer, "Caller").Id);
        Assert.DoesNotContain(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == stale.Id);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);

        sql.CommandText = "SELECT epoch FROM semantic_jvm_import_topology WHERE alias='fixture';";
        Assert.Equal(1L, sql.ExecuteScalar());
        Assert.Equal(0, Assert.Single(reopened.Sync(_request).Repositories).ChangedFiles);
        Assert.Empty(projected);
    }

    private SemanticRepositorySyncResult Sync() => Assert.Single(_service.Sync(_request).Repositories);
    private ContextEntityDto File(string name) => Assert.Single(_graph.ListEntities("file"), row => row.Name == name);
    private ContextEntityDto Declaration(string path, string name) =>
        Assert.Single(_graph.ListEntities("symbol"), row => row.Name == name && row.Source == File(path).Source);
    private IReadOnlyList<ContextRelationDto> Imports(string source) =>
        _graph.GetNeighborhood(File(source).Id)!.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON" && item.Source != "owner").ToArray();
    private ContextRelationDto AddOwnerLink(ContextEntityDto caller, string target) =>
        _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = caller.Id, ToEntityId = target, Source = "owner", RelationType = "DEPENDS_ON" });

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
