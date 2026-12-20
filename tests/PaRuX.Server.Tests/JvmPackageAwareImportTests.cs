using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JvmPackageAwareImportTests : IDisposable
{
    private readonly DirectoryInfo _tmp = Directory.CreateTempSubdirectory("parux-jvm-package-imports-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;

    public JvmPackageAwareImportTests()
    {
        _root = _tmp.CreateSubdirectory("workspace").FullName;
        _state = _tmp.CreateSubdirectory("state").FullName;
        _graph = new(_state);
        _projector = new(_graph);
        _service = new(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Theory]
    [InlineData(".java", ";", "public class Engine {}")]
    [InlineData(".kt", "", "internal class Engine")]
    public void Full_incremental_and_detached_imports_choose_the_explicit_package_not_a_leaf_guess(
        string extension, string delimiter, string declaration)
    {
        string importer = "a/User" + extension, wrong = "other/Engine" + extension, exact = "actual/Engine" + extension;
        string duplicate = "duplicate/Engine" + extension;
        Write(importer, $"import vehicle.target.Engine{delimiter}\nclass User {{}}");
        Write(wrong, $"package vehicle.other{delimiter}\n{declaration}");
        Assert.True(Sync().FullRebuild);
        string importerId = File(importer).Id;
        Assert.Empty(Imports(importer));

        // A same-source owner-created symbol and containment edge is not package proof.
        var existing = File(wrong);
        var impostor = _graph.CreateEntity(new CreateContextEntityRequest
        {
            EntityType = "symbol", Name = "vehicle.target.Engine", Source = existing.Source,
            MetadataJson = "{\"relativePath\":\"" + wrong + "\",\"line\":2,\"jvmQualifiedDeclarationVersion\":1}"
        });
        _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = existing.Id, ToEntityId = impostor.Id, RelationType = "CONTAINS", Source = existing.Source });

        Write(exact, $"package vehicle.target{delimiter}\n{declaration}");
        var changed = new List<string>();
        _projector.AfterFileProjectedForTest = changed.Add;
        Assert.False(Sync().FullRebuild);
        Assert.Equal(new[] { exact }, changed);
        Assert.Equal(importerId, File(importer).Id);
        Assert.Equal(new[] { exact }, Imports(importer));

        Assert.Equal(exact, DetachedImport(importer, wrong, exact));
        Assert.DoesNotContain("vehicle.target", File(importer).MetadataJson);
        Assert.DoesNotContain("vehicle.target", File(exact).MetadataJson);
        Assert.DoesNotContain(_graph.ExportSnapshot().Entities, row => row.EntityType == "file"
            && row.MetadataJson?.Contains("direct_imports", StringComparison.Ordinal) == true);

        Write(duplicate, $"package vehicle.target{delimiter}\n{declaration}");
        Assert.False(Sync().FullRebuild);
        Assert.Empty(Imports(importer));
        // A real competing file with unproven package information must not be silently ignored.
        Write(duplicate, declaration);
        Assert.False(Sync().FullRebuild);
        Assert.Empty(Imports(importer));
        Write(duplicate, $"package vehicle.another{delimiter}\n{declaration}");
        Assert.False(Sync().FullRebuild);
        Assert.Equal(new[] { exact }, Imports(importer));

        string old = Path.Combine(_root, exact);
        DateTime sameTimestamp = System.IO.File.GetLastWriteTimeUtc(old);
        long sameLength = new FileInfo(old).Length;
        Write(exact, $"package vehicle.moving{delimiter}\n{declaration}");
        Assert.Equal(sameLength, new FileInfo(old).Length);
        System.IO.File.SetLastWriteTimeUtc(old, sameTimestamp);
        Assert.False(Sync(verify: true).FullRebuild);
        Assert.Empty(Imports(importer));
        Assert.Equal(importerId, File(importer).Id);
    }

    [Fact]
    public void Incremental_lookup_checks_every_exact_leaf_candidate_not_just_the_first_two()
    {
        const string importer = "src/User.java", exact = "z/Engine.java";
        Write(importer, "import fleet.target.Engine;\nclass User {}");
        Write("a/Engine.java", "package fleet.a;\nclass Engine {}");
        Write("b/Engine.java", "package fleet.b;\nclass Engine {}");
        Write("c/engine.java", "package fleet.target;\nclass engine {}");
        Sync();
        Assert.Empty(Imports(importer));

        Write(exact, "package fleet.target;\nclass Engine {}");
        Assert.False(Sync().FullRebuild);
        Assert.Equal(new[] { exact }, Imports(importer));
        Assert.Equal(exact, DetachedImport(importer, "a/Engine.java", "b/Engine.java", "c/engine.java", exact));
        Write("third/Engine.java", "package fleet.target;\nclass Engine {}");
        Assert.False(Sync().FullRebuild);
        Assert.Empty(Imports(importer));
    }

    [Fact]
    public void Detached_projection_uses_captured_bytes_even_after_the_workspace_package_changes()
    {
        const string importer = "src/User.java", exact = "Engine.java";
        Write(importer, "import fleet.good.Engine;\nclass User {}");
        Write(exact, "package fleet.good;\nclass Engine {}");
        var inputs = new[] { importer, exact }.Select(relative =>
            new RepoIndexStageEvidence.InputFile(relative, System.IO.File.ReadAllBytes(Path.Combine(_root, relative)))).ToArray();
        string digest = RepoIndexStageEvidence.Build(_root, inputs, default).SnapshotSha256;
        Write(exact, "package fleet.move;\nclass Engine {}");
        var stage = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(_root, inputs, digest, default);
        Assert.Equal(exact, ImportFrom(stage, importer));
        Sync();
        Assert.Empty(Imports(importer));
    }

    [Fact]
    public void Unobservable_target_cannot_spend_the_legacy_unknown_path()
    {
        const string importer = "src/User.java", target = "Engine.java";
        Write(importer, "import fleet.target.Engine;\nclass User {}");
        Write(target, "package fleet.other;\nclass Engine {}\n//" + new string('x', 240_001));
        Sync();
        Assert.NotEmpty(File(target).Id); // Ordinary file inventory still succeeds.
        Assert.Empty(Imports(importer));
    }

    [Fact]
    public void Candidate_bound_cannot_turn_a_truncated_inventory_into_a_single_exact_match()
    {
        const string importer = "src/User.java", target = "a/Engine.java";
        Write(importer, "import fleet.target.Engine;\nclass User {}");
        Write(target, "package fleet.target;\nclass Engine {}");
        for (int i = 0; i < 127; i++)
            Write($"other{i:D3}/Engine.java", $"package fleet.other{i:D3};\nclass Engine {{}}");
        Assert.True(Sync().FullRebuild);
        Assert.Equal(new[] { target }, Imports(importer));

        Write("zExtra/Engine.java", "package fleet.target;\nclass Engine {}");
        Assert.False(Sync().FullRebuild);
        Assert.Empty(Imports(importer));
    }

    [Fact]
    public void Oversized_direct_import_evidence_refuses_instead_of_truncating_or_falling_back()
    {
        const string importer = "src/User.java", target = "Engine.java";
        string imports = string.Concat(Enumerable.Range(0, 100).Select(i =>
            $"import dramatically.long.package{i}.Unused{i:D3};\n"));
        Write(importer, imports + "import fleet.mismatched.Engine;\nclass User {}");
        Write(target, "package fleet.real;\nclass Engine {}");
        Sync();
        Assert.Empty(Imports(importer));
        Assert.DoesNotContain("fleet.mismatched", File(importer).MetadataJson);
        using var graph = Open("context-graph.db");
        using var sql = graph.CreateCommand();
        sql.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%jvm%';";
        Assert.Equal(0L, sql.ExecuteScalar());
    }

    [Theory]
    [InlineData("Product.java", "import static fleet.other.Engine.calculate;\nclass Product {}",
        "Engine.java", "package fleet.real;\npublic class Engine {}")]
    [InlineData("Product.java", "import static fleet.other.Engine.*;\nclass Product {}",
        "Engine.java", "package fleet.real;\npublic class Engine {}")]
    [InlineData("Product.kt", "import fleet.other.Engine as Builder\nclass Product",
        "Engine.kt", "package fleet.real\nclass Engine")]
    [InlineData("Product.java", "import fleet.other.Engine;\nclass Product {}",
        "Engine.java", "public class Engine {}")]
    public void Static_aliased_and_unwitnessed_modes_keep_legacy_behavior(string importer, string source, string target, string contents)
    {
        Write(importer, source);
        Write(target, contents);
        Sync();
        Assert.Equal(new[] { target }, Imports(importer));
    }

    [Fact]
    public void Upgrade_uses_all_exact_target_bytes_before_resolving_unchanged_importers()
    {
        const string importer = "a/User.java", exact = "z/Engine.java", fallback = "q/Engine.java";
        Write(importer, "import fleet.correct.Engine;\nclass User {}");
        Write(exact, "package fleet.correct;\nclass Engine {}");
        Write(fallback, "package fleet.wrong;\nclass Engine {}");
        Sync();
        Sync();
        var user = File(importer);
        var target = File(exact);
        Assert.Equal(new[] { exact }, Imports(importer));

        using (var graph = Open("context-graph.db"))
        using (var command = graph.CreateCommand())
        {
            command.CommandText = "DELETE FROM context_relations WHERE relation_type='DEPENDS_ON' AND from_entity_id=$from;";
            command.Parameters.AddWithValue("$from", user.Id);
            command.ExecuteNonQuery();
        }
        var owner = _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = user.Id, ToEntityId = File(fallback).Id, RelationType = "DEPENDS_ON", Source = "owner" });
        using (var db = Open("semantic-index-v2.db"))
        using (var sql = db.CreateCommand())
        {
            sql.CommandText = "UPDATE semantic_jvm_import_topology SET epoch=7 WHERE alias='fixture';";
            Assert.Equal(1, sql.ExecuteNonQuery());
        }

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        Assert.False(Sync().FullRebuild);
        Assert.Empty(projected);
        Assert.Equal(user.Id, File(importer).Id);
        Assert.Equal(target.Id, File(exact).Id);
        Assert.Equal(new[] { exact }, Imports(importer));
        Assert.Contains(_graph.GetNeighborhood(user.Id)!.OutgoingRelations, row => row.Id == owner.Id);

        using var check = Open("semantic-index-v2.db");
        using var observed = check.CreateCommand();
        observed.CommandText = "SELECT epoch FROM semantic_jvm_import_topology WHERE alias='fixture';";
        Assert.Equal(8L, observed.ExecuteScalar());
    }

    [Fact]
    public void Restored_graph_contains_no_JVM_witness_data_and_cold_sync_reobserves_exact_bytes()
    {
        const string importer = "src/User.java", target = "Engine.java";
        Write(importer, "import fleet.good.Engine;\nclass User {}");
        Write(target, "package fleet.good;\nclass Engine {}");
        Sync();
        Assert.Equal(new[] { target }, Imports(importer));
        string restored = _tmp.CreateSubdirectory("restored").FullName;
        _graph.BackupDatabaseTo(Path.Combine(restored, "context-graph.db"));
        using (var graph = OpenAt(restored, "context-graph.db"))
        using (var command = graph.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%jvm%';";
            Assert.Equal(0L, command.ExecuteScalar());
            command.CommandText = "SELECT metadata_json FROM context_entities WHERE entity_type='file' AND name='src/User.java';";
            Assert.DoesNotContain("fleet.good", (string)command.ExecuteScalar()!);
        }
        using (var source = Open("semantic-index-v2.db"))
        using (var copy = OpenAt(restored, "semantic-index-v2.db")) source.BackupDatabase(copy);

        var restoredGraph = new ContextGraphStore(restored);
        var restoredService = new SemanticIndexV2Service(restored, new RepoIndexService(restoredGraph));
        Write(target, "package fleet.move;\nclass Engine {}");
        Assert.False(Assert.Single(restoredService.Sync(new SemanticIndexSyncRequest
            { Aliases = new() { "fixture" }, VerifyAllHashes = true }).Repositories).FullRebuild);
        string entity = Assert.Single(restoredGraph.ListEntities("file"), row => row.Name == importer).Id;
        Assert.DoesNotContain(restoredGraph.GetNeighborhood(entity)!.OutgoingRelations, row => row.RelationType == "DEPENDS_ON");
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(restored, "context-graph.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(restored, "semantic-index-v2.db"));
    }

    private string DetachedImport(string source, params string[] otherPaths)
    {
        var inputs = otherPaths.Prepend(source).Select(relative =>
            new RepoIndexStageEvidence.InputFile(relative, System.IO.File.ReadAllBytes(Path.Combine(_root, relative)))).ToArray();
        string digest = RepoIndexStageEvidence.Build(_root, inputs, default).SnapshotSha256;
        var stage = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(_root, inputs, digest, default);
        return ImportFrom(stage, source);
    }

    private static string ImportFrom(RepoIndexStageEvidence.PreparedRepoProjection stage, string source)
    {
        var stageFrom = Assert.Single(stage.Entities, row => row.Kind == RepoIndexStageEvidence.EntityKind.File && row.Name == source);
        var stageEdge = Assert.Single(stage.Edges, edge => edge.Kind == RepoIndexStageEvidence.EdgeKind.DependsOn
            && edge.FromStageId == stageFrom.StageId);
        return Assert.Single(stage.Entities, row => row.StageId == stageEdge.ToStageId).Name;
    }

    private string[] Imports(string importer)
    {
        var ids = _graph.ListEntities("file").ToDictionary(row => row.Id, row => row.Name);
        return _graph.GetNeighborhood(File(importer).Id)!.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON" && item.Source == RepoIndexService.RepoScope(_root))
            .Select(item => ids[item.ToEntityId]).Order(StringComparer.Ordinal).ToArray();
    }

    private ContextEntityDto File(string relative) => Assert.Single(_graph.ListEntities("file"), row => row.Name == relative);

    private SqliteConnection Open(string name) => OpenAt(_state, name);

    private static SqliteConnection OpenAt(string state, string name)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(state, name), Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private SemanticRepositorySyncResult Sync(bool verify = false) => Assert.Single(_service.Sync(new SemanticIndexSyncRequest
        { Aliases = new() { "fixture" }, VerifyAllHashes = verify }).Repositories);

    private void Write(string relative, string source)
    {
        string full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, source);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_state, "context-graph.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_state, "semantic-index-v2.db"));
        _tmp.Delete(recursive: true);
    }
}
