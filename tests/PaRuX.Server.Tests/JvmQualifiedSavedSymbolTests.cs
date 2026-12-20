using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JvmQualifiedSavedSymbolTests : IDisposable
{
    private readonly DirectoryInfo _tmp = Directory.CreateTempSubdirectory("parux-jvm-qualified-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;

    public JvmQualifiedSavedSymbolTests()
    {
        _root = _tmp.CreateSubdirectory("workspace").FullName;
        _state = _tmp.CreateSubdirectory("state").FullName;
        _graph = new(_state);
        _projector = new(_graph);
        _service = new(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Fact]
    public void Normal_saved_symbol_search_distinguishes_same_type_from_explicit_different_packages()
    {
        Write("left/Engine.java", "/* introductory comment */\npackage fleet . alpha;\npublic class Engine {}");
        Write("right/Engine.java", "package fleet.beta;\npublic record Engine(int value) {}");
        Write("service/Engine.kt", "// test fixture\npackage fleet.gamma\ninternal data class Engine(val value: Int)");
        Assert.True(Sync().FullRebuild);
        Assert.Equal(new SavedRepoSymbol("fleet.alpha.Engine", "left/Engine.java", 3), Assert.Single(Find("fleet.alpha.Engine")));
        Assert.Equal(new SavedRepoSymbol("fleet.beta.Engine", "right/Engine.java", 2), Assert.Single(Find("fleet.beta.Engine")));
        Assert.Equal(new SavedRepoSymbol("fleet.gamma.Engine", "service/Engine.kt", 3), Assert.Single(Find("fleet.gamma.Engine")));
        Assert.Contains(_graph.ListEntities("symbol"), item => item.Name == "Engine");
        Assert.All(_graph.ListEntities("symbol").Where(item => item.Name.StartsWith("fleet.", StringComparison.Ordinal)),
            item => Assert.Contains("\"jvmQualifiedDeclarationVersion\":1", item.MetadataJson));
        var kotlin = Assert.Single(_graph.ListEntities("file"), row => row.Name == "service/Engine.kt");
        Assert.DoesNotContain(_graph.GetNeighborhood(kotlin.Id)!.OutgoingRelations, relation => relation.RelationType == "DEPENDS_ON");

        Write("right/Engine.java", "package fleet.delta;\n\npublic record Engine(int value) {}");
        Assert.False(Sync().FullRebuild);
        Assert.Empty(Find("fleet.beta.Engine"));
        Assert.Equal(new SavedRepoSymbol("fleet.delta.Engine", "right/Engine.java", 3), Assert.Single(Find("fleet.delta.Engine")));
    }

    [Fact]
    public void Detached_projection_keeps_the_same_typed_alias_and_containment_as_the_live_graph()
    {
        const string relative = "src/Reveal.kt", source = "package vehicle.local\nobject Reveal";
        Write(relative, source);
        Sync();

        RepoIndexStageEvidence.InputFile[] files =
            [new(relative, System.Text.Encoding.UTF8.GetBytes(source))];
        string digest = RepoIndexStageEvidence.Build(_root, files, default).SnapshotSha256;
        var stage = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(_root, files, digest, default);
        var alias = Assert.Single(stage.Entities, row => row.Name == "vehicle.local.Reveal");
        var liveAlias = Assert.Single(_graph.ListEntities("symbol"), row => row.Name == alias.Name);
        var file = Assert.Single(stage.Entities, row => row.Kind == RepoIndexStageEvidence.EntityKind.File);
        Assert.Equal(liveAlias.MetadataJson, alias.MetadataJson);
        Assert.Equal(liveAlias.Source, alias.Source);
        Assert.Contains(stage.Edges, edge => edge.Kind == RepoIndexStageEvidence.EdgeKind.Contains
            && edge.FromStageId == file.StageId && edge.ToStageId == alias.StageId);
    }

    [Theory]
    [InlineData(".java", "// package fleet.test;\npublic class Engine {}")]
    [InlineData(".java", "/*\npackage fleet.test;\n*/\npublic class Engine {}")]
    [InlineData(".java", "package fleet.test;\nclass Owner {\nclass Engine {}\n}")]
    [InlineData(".java", "package fleet.test;\nclass Other {}")]
    [InlineData(".java", "package fleet.test;\nclass Engine {}\nclass Engine {}")]
    [InlineData(".java", "package fleet.test;\npackage fleet.second;\nclass Engine {}")]
    [InlineData(".java", "package fleet.test;\nclass Engine {")]
    [InlineData(".java", "package fleet.test;\nclass Engine")]
    [InlineData(".java", "package fleet.test;\nclass Engine /* not a body: { */")]
    [InlineData(".java", "package fleet.test;\nclass Engine // not a body: {")]
    [InlineData(".java", "package fleet.test;\nclass Engine {}\n\\u007d")]
    [InlineData(".kt", "package fleet.test\nval text = \"\"\"\nclass Engine\n\"\"\"")]
    [InlineData(".kt", "package fleet.test\n/* comment /* embedded */\nclass Engine\n*/")]
    [InlineData(".kt", "package `fleet`.test\nclass Engine")]
    [InlineData(".kt", "package fleet.test\nfun Engine() = 0")]
    public void Does_not_promote_unwitnessed_or_nested_types(string extension, string source)
    {
        Write("fleet/test/Engine" + extension, source);
        Sync();
        Assert.Empty(Find("fleet.test.Engine"));
        Assert.DoesNotContain(_graph.ListEntities("symbol"), row =>
            row.MetadataJson?.Contains("jvmQualifiedDeclarationVersion", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Missing_JVM_witness_appends_from_same_bytes_without_replacing_existing_IDs_or_links()
    {
        const string relative = "vehicle/Engine.kt";
        Write(relative, "package vehicle.local\nclass Engine");
        Write("fixture.cs", "public class Unrelated {}");
        Sync();
        Sync(); // Establish unrelated declaration witnesses before the isolated upgrade.
        var engine = Assert.Single(_graph.ListEntities("symbol"), row => row.Name == "Engine");
        var alias = Assert.Single(_graph.ListEntities("symbol"), row => row.Name == "vehicle.local.Engine");
        var file = Assert.Single(_graph.ListEntities("file"), row => row.Name == relative);
        var note = _graph.CreateEntity(new CreateContextEntityRequest { EntityType = "note", Name = "Owner note", Source = "owner" });
        var link = _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = engine.Id, RelationType = "documents", Source = "owner" });

        using (var graph = Open("context-graph.db"))
        using (var command = graph.CreateCommand())
        {
            command.Parameters.AddWithValue("$id", alias.Id);
            command.CommandText = "DELETE FROM context_relations WHERE to_entity_id=$id; DELETE FROM context_entities WHERE id=$id;";
            Assert.Equal(2, command.ExecuteNonQuery());
        }
        using (var state = Open("semantic-index-v2.db"))
        using (var command = state.CreateCommand())
        {
            command.CommandText = "DELETE FROM semantic_jvm_qualified_projection WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        Assert.False(Sync().FullRebuild);
        Assert.Equal(new[] { relative }, projected);
        Assert.Equal(new SavedRepoSymbol("vehicle.local.Engine", relative, 2),
            Assert.Single(Find("vehicle.local.Engine")));
        Assert.Contains(_graph.ListEntities("file"), row => row.Id == file.Id);
        Assert.Contains(_graph.ListEntities("symbol"), row => row.Id == engine.Id);
        Assert.Contains(_graph.GetNeighborhood(note.Id)!.OutgoingRelations, item => item.Id == link.Id);

        projected.Clear();
        Sync();
        Assert.Empty(projected);
    }

    private SqliteConnection Open(string name)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, name), Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private IReadOnlyList<SavedRepoSymbol> Find(string query) => SavedRepoSymbolReader.Read(Path.Combine(_state, "context-graph.db"),
        SavedRepoSymbolSearchPolicy.RepositoryKey(_root)!, query, default).Symbols;

    private SemanticRepositorySyncResult Sync() => Assert.Single(_service.Sync(new SemanticIndexSyncRequest
        { Aliases = new() { "fixture" } }).Repositories);

    private void Write(string relative, string source)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_state, "context-graph.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_state, "semantic-index-v2.db"));
        _tmp.Delete(recursive: true);
    }
}
