using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RubyRequireRelativeTopologyTests : IDisposable
{
    private const string Importer = "src/main.rb";
    private const string RubyModule = "src/config.rb";
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-ruby-topology-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" } };

    public RubyRequireRelativeTopologyTests()
    {
        _root = _fixture.CreateSubdirectory("source-data").FullName;
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _projector = new RepoIndexService(_graph);
        _service = new SemanticIndexV2Service(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Theory]
    [InlineData("require_relative 'config'")]
    [InlineData("require_relative \"./config.rb\"")]
    [InlineData("require_relative('config')")]
    [InlineData("require_relative ( \"./config.rb\" );  # annotated")]
    public void Ruby_source_wins_and_cross_language_or_index_fallback_cannot_return_after_deletion(string source)
    {
        Write(Importer, source + "\ndef drive\nend");
        Write("src/config.py", "def misleading(): pass");
        Write("src/config/index.rb", "def nested\nend");
        Write("config.rb", "def wrong_root\nend");
        Sync();
        Assert.Empty(Imports());

        Write(RubyModule, "def exact\nend");
        Assert.False(Sync().FullRebuild);
        string expected = FileRow(RubyModule).Id;
        Assert.Equal(expected, Assert.Single(Imports()).ToEntityId);

        File.Delete(Path.Combine(_root, RubyModule));
        Assert.False(Sync().FullRebuild);
        Assert.Empty(Imports());
    }

    [Theory]
    [InlineData("require_relative 'module.cs'")]
    [InlineData("require_relative 'module.so'")]
    [InlineData("require_relative '/module'")]
    [InlineData("require_relative '../module'")]
    [InlineData("require_relative 'module/'")]
    [InlineData("require_relative 'module\\name'")]
    public void Other_formats_and_nonadmitted_paths_do_not_get_evidence(string source)
    {
        var scope = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "module.rb", "module.cs", "module.so", "module/index.rb", "module/name.rb" };
        Assert.Empty(RepoIndexService.ExtractLocalDependencies(_root, "main.rb", [source], scope));
    }

    [Theory]
    [InlineData("require_relative 'config' + suffix")]
    [InlineData("require_relative 'config\"")]
    [InlineData("require_relative 'con' 'fig'")]
    [InlineData("require_relative \"#{name}\"")]
    [InlineData("require_relative('config' + suffix)")]
    [InlineData("require_relative('config', 'con')")]
    [InlineData("require_relative('config'")]
    [InlineData("require_relative 'config')")]
    [InlineData("require_relative('config').to_s")]
    [InlineData("require_relative('config'); call")]
    [InlineData("require_relative(('config'))")]
    [InlineData("require_relative(\"#{name}\")")]
    public void Whole_static_literal_is_required_without_expressions_or_quote_mismatch(string source)
    {
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "config.rb", "con.rb", "#{name}.rb" };
        Assert.Empty(RepoIndexService.ExtractLocalDependencies(_root, "main.rb", [source], available));
    }

    [Fact]
    public void Supported_parent_path_is_relative_to_the_importer_not_repository_root()
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "lib/config.rb", "src/lib/config.rb" };
        var scoped = RepoIndexService.ExtractLocalDependencies(_root, "src/tasks/main.rb",
            ["require_relative '../lib/config'"], candidates);
        Assert.Equal("src/lib/config.rb", Assert.Single(scoped));
    }

    [Fact]
    public void Unchanged_ruby_epoch_withdraws_wrong_owned_edge_without_replacing_entities_or_manual_links()
    {
        Write(Importer, "require_relative 'config'\ndef drive\nend");
        Write("src/config.py", "def substitute(): pass");
        Write("neighbor.cs", "public class Neighbor {}");
        Sync();
        Assert.False(Sync().FullRebuild);

        var caller = FileRow(Importer);
        var target = FileRow("src/config.py");
        var symbol = Assert.Single(_graph.ListEntities("symbol"), row => row.Name == "drive");
        if (Imports().Count == 0)
            _graph.CreateRelation(new CreateContextRelationRequest
            {
                FromEntityId = caller.Id, ToEntityId = target.Id, RelationType = "DEPENDS_ON",
                Source = RepoIndexService.RepoScope(_root)
            });
        var manual = _graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = caller.Id, ToEntityId = target.Id, RelationType = "DEPENDS_ON", Source = "owner"
        });
        Assert.Equal(target.Id, Assert.Single(Imports()).ToEntityId);
        using var db = Open("semantic-index-v2.db");
        using var sql = db.CreateCommand();
        sql.CommandText = """
            CREATE TABLE IF NOT EXISTS semantic_ruby_import_topology (
                alias TEXT PRIMARY KEY, repository_root TEXT NOT NULL, epoch INTEGER NOT NULL, synced_utc TEXT NOT NULL
            );
            DELETE FROM semantic_ruby_import_topology WHERE alias='fixture';
            """;
        sql.ExecuteNonQuery();

        using var graphDb = Open("context-graph.db");
        using var trigger = graphDb.CreateCommand();
        trigger.CommandText = """
            CREATE TRIGGER protect_unrelated_dependencies BEFORE INSERT ON repo_topology_inputs
            WHEN NEW.source LIKE '%/neighbor.cs' OR NEW.source LIKE '%/config.py'
            BEGIN SELECT RAISE(ABORT, 'Unrelated import snapshot was rewritten.'); END;
            """;
        trigger.ExecuteNonQuery();

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Empty(Imports());
        Assert.Equal(caller.Id, FileRow(Importer).Id);
        Assert.Equal(target.Id, FileRow("src/config.py").Id);
        Assert.Equal(symbol.Id, Assert.Single(_graph.ListEntities("symbol"), row => row.Name == "drive").Id);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, item => item.Id == manual.Id);
        sql.CommandText = """
            SELECT w.epoch FROM semantic_ruby_import_topology w
            JOIN semantic_repositories r ON r.alias=w.alias AND r.repository_root=w.repository_root
            WHERE r.alias='fixture' AND w.synced_utc=r.last_synced_utc;
            """;
        Assert.Equal(2L, sql.ExecuteScalar());
    }

    [Fact]
    public void Epoch_one_warm_sync_backfills_parenthesized_dependency_without_replacing_symbols()
    {
        Write(Importer, "require_relative('config')\ndef drive\nend");
        Write(RubyModule, "def exact\nend");
        Write("neighbor.cs", "public class Neighbor {}");
        Sync();
        Assert.False(Sync().FullRebuild);
        var caller = FileRow(Importer);
        var target = FileRow(RubyModule);
        var symbol = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "drive");
        // Remove the stored spec and owned edge as in a v1 projection before
        // synchronizing the unchanged bytes under the new Ruby-only witness.
        using (var graphDb = Open("context-graph.db"))
        using (var graphSql = graphDb.CreateCommand())
        {
            graphSql.CommandText = """
                DELETE FROM context_relations WHERE from_entity_id=$id AND source=$scope
                    AND relation_type='DEPENDS_ON';
                UPDATE repo_topology_inputs SET imports_json='[]' WHERE entity_id=$id;
                DELETE FROM repo_topology_import_refs WHERE entity_id=$id;
                """;
            graphSql.Parameters.AddWithValue("$id", caller.Id);
            graphSql.Parameters.AddWithValue("$scope", RepoIndexService.RepoScope(_root));
            graphSql.ExecuteNonQuery();
        }
        using (var db = Open("semantic-index-v2.db"))
        using (var sql = db.CreateCommand())
        {
            sql.CommandText = "UPDATE semantic_ruby_import_topology SET epoch = 1 WHERE alias = 'fixture';";
            Assert.Equal(1, sql.ExecuteNonQuery());
        }

        Assert.Empty(Imports());
        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var report = Sync();
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(caller.Id, FileRow(Importer).Id);
        Assert.Equal(symbol.Id, Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "drive").Id);
        Assert.Equal(target.Id, Assert.Single(Imports()).ToEntityId);
    }

    private SqliteConnection Open(string file)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_state, file), Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private SemanticRepositorySyncResult Sync() => Assert.Single(_service.Sync(_request).Repositories);
    private ContextEntityDto FileRow(string path) => Assert.Single(_graph.ListEntities("file"), row => row.Name == path);

    private IReadOnlyList<ContextRelationDto> Imports() => _graph.GetNeighborhood(FileRow(Importer).Id)!.OutgoingRelations
        .Where(item => item.RelationType == "DEPENDS_ON" && item.Source == RepoIndexService.RepoScope(_root)).ToArray();

    private void Write(string relative, string value)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _fixture.Delete(recursive: true);
    }
}
