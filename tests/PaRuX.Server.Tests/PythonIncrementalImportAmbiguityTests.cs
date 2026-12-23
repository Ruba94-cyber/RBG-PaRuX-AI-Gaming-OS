using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PythonIncrementalImportAmbiguityTests : IDisposable
{
    private const string Importer = "pkg/consumer.py";
    private const string Module = "pkg/helper.py";
    private const string Package = "pkg/helper/__init__.py";

    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-python-import-");
    private readonly string _root;
    private readonly string _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _index;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" }, VerifyAllHashes = true };

    public PythonIncrementalImportAmbiguityTests()
    {
        _root = _fixture.CreateSubdirectory(".parux-agents").CreateSubdirectory("project").FullName;
        Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(_root, out _));
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _projector = new RepoIndexService(_graph);
        _index = NewIndex();
        _index.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
        Write(Importer, "from .helper import exported\ndef local(): pass");
    }

    [Theory]
    [InlineData(Module, Package)]
    [InlineData(Package, Module)]
    public void Adding_exact_alternate_removes_stale_dependency_and_deletion_restores_it(string first, string alternate)
    {
        Write(first, "value = 1");
        _index.Sync(_request);
        Assert.Equal(first, Assert.Single(Dependencies()));
        string importerId = ImporterEntity().Id;
        string localId = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "local").Id;
        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;

        Write(alternate, "value = 2");
        var added = Assert.Single(_index.Sync(_request).Repositories);
        Assert.False(added.FullRebuild);
        Assert.Equal(0, added.ChangedFiles);
        Assert.Equal(alternate, Assert.Single(projected));
        Assert.Empty(Dependencies());

        File.Delete(Path.Combine(_root, first));
        projected.Clear();
        var removed = Assert.Single(_index.Sync(_request).Repositories);
        Assert.False(removed.FullRebuild);
        Assert.Equal(1, removed.RemovedFiles);
        Assert.Empty(projected);
        Assert.Equal(alternate, Assert.Single(Dependencies()));
        Assert.Equal(importerId, ImporterEntity().Id);
        Assert.Equal(localId, Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "local").Id);
    }

    [Fact]
    public void Stale_python_topology_epoch_repairs_ambiguity_without_replacing_symbols_or_owner_links()
    {
        Write(Module, "value = 1");
        Write(Package, "value = 2");
        _index.Sync(_request);
        Assert.Empty(Dependencies());
        var importer = ImporterEntity();
        var module = Assert.Single(_graph.ListEntities("file"), item => item.Name == Module);
        string symbolId = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "local").Id;
        _graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = importer.Id, ToEntityId = module.Id, RelationType = "DEPENDS_ON",
            Source = importer.Source![..^Importer.Length]
        });
        var owner = _graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = importer.Id, ToEntityId = module.Id, RelationType = "DEPENDS_ON", Source = "owner"
        });
        Assert.Equal(Module, Assert.Single(Dependencies()));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE semantic_python_topology SET epoch=1 WHERE alias='fixture';";
        Assert.Equal(1, command.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var refresh = Assert.Single(NewIndex().Sync(_request).Repositories);
        Assert.False(refresh.FullRebuild);
        Assert.Equal(0, refresh.ChangedFiles);
        Assert.Empty(projected);
        Assert.Empty(Dependencies());
        Assert.Contains(_graph.GetNeighborhood(importer.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);
        Assert.Equal(symbolId, Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "local").Id);
        command.CommandText = "SELECT epoch FROM semantic_python_topology WHERE alias='fixture';";
        Assert.Equal(3L, command.ExecuteScalar());
    }

    [Fact]
    public void Python_imports_inside_literals_are_masked_without_losing_the_real_import()
    {
        string[] source =
        [
            "# a comment does not open a string: \"\"\"",
            "from .first import exported",
            "DOCUMENT = r\"\"\"Example",
            "from .raw_sample import exported",
            "\\\"\"\" still in the raw string",
            "from .escaped_sample import exported",
            "\"\"\"",
            "EXAMPLE = '''",
            "from .single_sample import exported",
            "'''",
            "TEMPLATE = rf\"\"\"{{escaped}} {",
            "    \"\"\"nested string in the format expression",
            "from .nested_sample import exported",
            "\"\"\"",
            "}",
            "from .format_sample import exported",
            "\"\"\"",
            "CONTINUED = 'line ends with a continuation\\",
            "from .continued_sample import exported'",
            "from .real import exported",
            "INCOMPLETE = b\"\"\"",
            "from .incomplete_sample import exported"
        ];

        Assert.Equal(new[] { ".first", ".real" }, RepoIndexService.ExtractImportSpecs(Importer, source));
    }

    [Fact]
    public void Stale_python_literal_topology_reobserves_unchanged_bytes_and_removes_only_the_wrong_owned_edge()
    {
        const string sample = "pkg/syntax_sample.py";
        Write(Importer, "\"\"\"\nfrom .syntax_sample import example\n\"\"\"\nfrom .helper import exported\ndef local(): pass");
        Write(Module, "exported = 1");
        Write(sample, "example = 2");
        _index.Sync(_request);

        Assert.Equal(Module, Assert.Single(Dependencies()));
        var importer = ImporterEntity();
        var sampleFile = Assert.Single(_graph.ListEntities("file"), row => row.Name == sample);
        string localSymbol = Assert.Single(_graph.ListEntities("symbol"), row => row.Name == "local").Id;
        var stale = _graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = importer.Id, ToEntityId = sampleFile.Id, RelationType = "DEPENDS_ON",
            Source = importer.Source![..^Importer.Length]
        });
        var owner = _graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = importer.Id, ToEntityId = sampleFile.Id, RelationType = "DEPENDS_ON", Source = "owner"
        });
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE semantic_python_topology SET epoch=2 WHERE alias='fixture';";
        Assert.Equal(1, command.ExecuteNonQuery());

        using (var graphDb = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_state, "context-graph.db"), Pooling = false
        }.ToString()))
        {
            graphDb.Open();
            using var inputs = graphDb.CreateCommand();
            inputs.CommandText = "UPDATE repo_topology_inputs SET imports_json=$imports WHERE source=$source;";
            inputs.Parameters.AddWithValue("$imports", "[\".syntax_sample\",\".helper\"]");
            inputs.Parameters.AddWithValue("$source", importer.Source);
            Assert.Equal(1, inputs.ExecuteNonQuery());
        }
        Assert.Equal(2, Dependencies().Length);

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        SemanticRepositorySyncResult refresh = Assert.Single(NewIndex().Sync(_request).Repositories);

        Assert.False(refresh.FullRebuild);
        Assert.Equal(0, refresh.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(importer.Id, ImporterEntity().Id);
        Assert.Equal(localSymbol, Assert.Single(_graph.ListEntities("symbol"), row => row.Name == "local").Id);
        Assert.Equal(Module, Assert.Single(Dependencies()));
        var edges = _graph.GetNeighborhood(importer.Id)!.OutgoingRelations;
        Assert.DoesNotContain(edges, edge => edge.Id == stale.Id);
        Assert.Contains(edges, edge => edge.Id == owner.Id);
        command.CommandText = "SELECT epoch FROM semantic_python_topology WHERE alias='fixture';";
        Assert.Equal(3L, command.ExecuteScalar());
    }

    private SemanticIndexV2Service NewIndex() =>
        new(_state, _projector) { PythonSourceForTests = _ => null };

    private ContextEntityDto ImporterEntity() => Assert.Single(_graph.ListEntities("file"), row => row.Name == Importer);

    private string[] Dependencies()
    {
        var files = _graph.ListEntities("file");
        var importer = ImporterEntity();
        return _graph.GetNeighborhood(importer.Id)!.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON" && item.Source == importer.Source![..^Importer.Length])
            .Select(edge => files.Single(row => row.Id == edge.ToEntityId).Name).ToArray();
    }

    private void Write(string relative, string body)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _fixture.Delete(true); }
}
