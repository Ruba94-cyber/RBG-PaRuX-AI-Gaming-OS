using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CppIncludeTopologyTests : IDisposable
{
    private const string Importer = "src/driver.cpp", Hidden = "src/example.h", Confirmed = "src/real.h";
    private const string IncludeExample = "#include \"example.h\"";
    private const string IncludeReal = "#include \"real.h\"";
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-cpp-includes-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" } };

    public CppIncludeTopologyTests()
    {
        _root = _fixture.CreateSubdirectory("source-data").FullName;
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _projector = new RepoIndexService(_graph);
        _service = new SemanticIndexV2Service(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Theory]
    [InlineData("/* example\n" + IncludeExample + "\n*/")]
    [InlineData("auto text = u8R\"cpp(\n" + IncludeExample + "\n)wrong\" not a terminator\n" + IncludeExample + "\n)cpp\";")]
    [InlineData("auto text = R\"(\n" + IncludeExample + "\n)\";")]
    [InlineData("// continued comment \\\n" + IncludeExample)]
    [InlineData("#define REPORT \\\n" + IncludeExample)]
    [InlineData("/\\\n* example\n" + IncludeExample + "\n*\\\n/")]
    [InlineData("int mapped = 0xA'B; auto text = LR\"n(\n" + IncludeExample + "\n)n\";")]
    [InlineData("// continued comment \\ \t \n" + IncludeExample)]
    [InlineData("#define REPORT \\\t \n" + IncludeExample)]
    public void Only_real_directives_create_edges_on_initial_and_incremental_sync(string hiddenFixture)
    {
        Write(Importer, hiddenFixture + "\n" + IncludeReal + "\nvoid perform() {}");
        Write(Hidden, "void shownInDocumentation();");
        Write(Confirmed, "void actual();");

        Sync();
        Assert.Equal(FileRow(Confirmed).Id, Assert.Single(Imports()).ToEntityId);
        Write(Importer, IncludeExample + "\n" + IncludeReal + "\nvoid perform() {}");
        Assert.False(Sync().FullRebuild);
        Assert.Equal(2, Imports().Count);
        Write(Importer, hiddenFixture + "\n" + IncludeReal + "\nvoid perform() {}");
        Assert.False(Sync().FullRebuild);
        Assert.Equal(FileRow(Confirmed).Id, Assert.Single(Imports()).ToEntityId);
    }

    [Fact]
    public void Missing_cpp_witness_repairs_an_unchanged_index_without_replacing_entities_or_manual_links()
    {
        Write(Importer, "/* example\n" + IncludeExample + "\n*/\n" + IncludeReal + "\nvoid perform() {}");
        Write(Hidden, "void shownInDocumentation();");
        Write(Confirmed, "void actual();");
        Write("src/probe.py", "def independent(): pass");
        Sync();
        // Some parser witnesses are written only on a successful incremental
        // pass. Seed them all first so no unrelated stale flag opens the gate.
        Assert.False(Sync().FullRebuild);

        var caller = FileRow(Importer);
        var hidden = FileRow(Hidden);
        var real = FileRow(Confirmed);
        var symbol = Assert.Single(_graph.ListEntities("symbol"), row => row.Name == "perform").Id;
        if (!Imports().Any(edge => edge.ToEntityId == hidden.Id))
            _graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = caller.Id, ToEntityId = hidden.Id, Source = RepoIndexService.RepoScope(_root), RelationType = "DEPENDS_ON" });
        var manual = _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = caller.Id, ToEntityId = hidden.Id, Source = "owner", RelationType = "DEPENDS_ON" });

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        AssertCurrentOtherTopologyWitnesses(sql);
        Assert.Contains(Imports(), edge => edge.ToEntityId == hidden.Id);
        sql.CommandText = "DELETE FROM semantic_cpp_include_topology WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());
        AssertCurrentOtherTopologyWitnesses(sql);

        using var graphDb = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "context-graph.db"), Pooling = false }.ToString());
        graphDb.Open();
        using var guard = graphDb.CreateCommand();
        guard.CommandText = """
            CREATE TRIGGER protect_fixture_python_imports BEFORE INSERT ON repo_topology_inputs
            WHEN substr(NEW.source, -9) = '/probe.py'
            BEGIN SELECT RAISE(ABORT, 'Unrelated Python import was refreshed.'); END;
            """;
        guard.ExecuteNonQuery();

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(real.Id, Assert.Single(Imports()).ToEntityId);
        Assert.Equal(caller.Id, FileRow(Importer).Id);
        Assert.Equal(hidden.Id, FileRow(Hidden).Id);
        Assert.Equal(symbol, Assert.Single(_graph.ListEntities("symbol"), row => row.Name == "perform").Id);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, item => item.Id == manual.Id);
        sql.CommandText = "SELECT epoch FROM semantic_cpp_include_topology WHERE alias='fixture';";
        Assert.Equal(1L, sql.ExecuteScalar());
        AssertCurrentOtherTopologyWitnesses(sql);
    }

    private static void AssertCurrentOtherTopologyWitnesses(SqliteCommand sql)
    {
        (string Table, int Epoch)[] witnesses =
        [
            ("semantic_javascript_topology", 6),
            ("semantic_typescript_topology", 1),
            ("semantic_python_topology", 3),
            ("semantic_jvm_import_topology", 8),
            ("semantic_rust_module_topology", 2),
        ];
        foreach ((string table, int epoch) in witnesses)
        {
            sql.CommandText = $"""
                SELECT w.epoch FROM {table} AS w
                JOIN semantic_repositories AS r ON r.alias = w.alias
                WHERE w.alias = 'fixture' AND w.repository_root = r.repository_root
                    AND w.synced_utc = r.last_synced_utc;
                """;
            Assert.Equal((long)epoch, sql.ExecuteScalar());
        }
    }

    private SemanticRepositorySyncResult Sync() => Assert.Single(_service.Sync(_request).Repositories);

    private ContextEntityDto FileRow(string path) =>
        Assert.Single(_graph.ListEntities("file"), file => file.Name == path);

    private List<ContextRelationDto> Imports() => _graph.GetNeighborhood(FileRow(Importer).Id)!.OutgoingRelations
        .Where(edge => edge.RelationType == "DEPENDS_ON" && edge.Source == RepoIndexService.RepoScope(_root)).ToList();

    private void Write(string path, string content)
    {
        string full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _fixture.Delete(recursive: true); }
}
