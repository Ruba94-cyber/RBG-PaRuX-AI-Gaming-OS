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
        Assert.Equal(7L, sql.ExecuteScalar());
        Assert.Equal(0, Assert.Single(reopened.Sync(_request).Repositories).ChangedFiles);
        Assert.Empty(projected);
    }

    [Theory]
    [InlineData(".java", "import demo.Wanted; // keep")]
    [InlineData(".kt", "import demo.Wanted as Alias // keep")]
    public void Full_projection_links_only_complete_explicit_case_exact_imports(string extension, string wantedImport)
    {
        string importer = "Caller" + extension;
        Write(importer, $"import demo.Wildcard.*;\nimport demo.Malformed + nonsense\n"
            + $"import demo.WrongCase;\n{wantedImport}\nclass Caller {{}}\n");
        Write("Wanted" + extension, "class Wanted {}");
        Write("Wildcard" + extension, "class Wildcard {}");
        Write("Malformed" + extension, "class Malformed {}");
        Write("wrongCase" + extension, "class wrongCase {}");
        _service.Sync(_request);

        Assert.Equal(File("Wanted" + extension).Id, Assert.Single(Imports(importer)).ToEntityId);
    }

    [Theory]
    [InlineData(".java")]
    [InlineData(".kt")]
    public void Prior_epoch_removes_wildcard_prefix_edge_without_touching_explicit_edge_or_projections(string extension)
    {
        string importer = "Caller" + extension;
        string wanted = "Wanted" + extension, wildcard = "Wildcard" + extension;
        Write(importer, "import demo.Wildcard.*;\nimport demo.Wanted;\nclass Caller {}\n");
        Write(wanted, "class Wanted {}");
        Write(wildcard, "class Wildcard {}");
        Sync();

        ContextEntityDto caller = File(importer);
        string symbol = Declaration(importer, "Caller").Id;
        string scope = caller.Source![..^importer.Length];
        string wildcardId = File(wildcard).Id;
        string wantedId = File(wanted).Id;
        ContextRelationDto owner = AddOwnerLink(caller, wildcardId);
        if (!Imports(importer).Any(edge => edge.ToEntityId == wildcardId))
            _graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = caller.Id, ToEntityId = wildcardId, Source = scope, RelationType = "DEPENDS_ON" });
        Assert.Equal(2, Imports(importer).Count);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE semantic_jvm_import_topology SET epoch = 1 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(caller.Id, File(importer).Id);
        Assert.Equal(symbol, Declaration(importer, "Caller").Id);
        Assert.Equal(wantedId, Assert.Single(Imports(importer)).ToEntityId);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);

        sql.CommandText = "SELECT epoch FROM semantic_jvm_import_topology WHERE alias='fixture';";
        Assert.Equal(7L, sql.ExecuteScalar());
    }

    [Theory]
    [InlineData(".java")]
    [InlineData(".kt")]
    public void Comment_and_multiline_string_examples_are_not_imports(string extension)
    {
        bool kotlin = extension == ".kt";
        var lines = new List<string>
        {
            "// /* not a block opener",
            "/* Documentation",
            "import demo.CommentOnly;",
            kotlin ? "/* Kotlin nested */" : "another comment line",
            "import demo.AfterNested;",
            "*/",
            kotlin ? "import demo.Actual as LocalAlias // keep" : "import demo.Actual; // keep",
            kotlin ? "val banner = \"\"\"" : "class Caller { String banner = \"\"\"",
            "import demo.StringOnly;",
            "\"\"\";",
            kotlin ? "val literal = \"/*\"" : "String literal = \"/*\";",
            "// ordinary comment"
        };
        Assert.Equal(new[] { "demo.Actual" }, RepoIndexService.ExtractImportSpecs("Caller" + extension, lines.ToArray()));
    }

    [Theory]
    [InlineData(".java", "/*")]
    [InlineData(".kt", "/*")]
    [InlineData(".java", "String text = \"\"\"")]
    [InlineData(".kt", "val text = \"\"\"")]
    public void Unterminated_lexical_region_does_not_certify_an_import(string extension, string opener)
    {
        Assert.Equal(new[] { "demo.Actual" }, RepoIndexService.ExtractImportSpecs("Caller" + extension,
            ["/* single-line closed comment */", "import demo.Actual;", opener, "import demo.NotCode;"]));
    }

    [Theory]
    [InlineData(".java")]
    [InlineData(".kt")]
    public void Epoch_three_removes_comment_edges_without_replacing_files_or_unrelated_owner_links(string extension)
    {
        string importer = "Caller" + extension;
        string actual = "Actual" + extension, example = "Example" + extension;
        Write(importer, "/*\nimport demo.Example;\n*/\nimport demo.Actual;\nclass Caller {}\n");
        Write(actual, "class Actual {}");
        Write(example, "class Example {}");
        Sync();

        ContextEntityDto caller = File(importer);
        string symbol = Declaration(importer, "Caller").Id;
        string scope = caller.Source![..^importer.Length];
        string actualId = File(actual).Id, exampleId = File(example).Id;
        var owner = AddOwnerLink(caller, exampleId);
        if (!Imports(importer).Any(edge => edge.ToEntityId == exampleId))
            _graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = caller.Id, ToEntityId = exampleId, Source = scope, RelationType = "DEPENDS_ON" });
        Assert.Equal(2, Imports(importer).Count);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE semantic_jvm_import_topology SET epoch = 2 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(caller.Id, File(importer).Id);
        Assert.Equal(actualId, Assert.Single(Imports(importer)).ToEntityId);
        Assert.Equal(symbol, Declaration(importer, "Caller").Id);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);

        Write(importer, "import demo.Example;\nimport demo.Actual;\nclass Caller {}\n");
        Assert.Equal(1, Assert.Single(reopened.Sync(_request).Repositories).ChangedFiles);
        Assert.Equal(new[] { importer }, projected);
        Assert.Contains(Imports(importer), relation => relation.ToEntityId == exampleId);
    }

    [Fact]
    public void Named_static_import_uses_the_owner_not_the_member_and_refuses_package_wildcards()
    {
        const string importer = "Caller.java";
        Write(importer, "import static demo.Utility.compute; // exact named owner\n"
            + "import static demo.Utility.again;\n"
            + "import demo.Wildcard.*;\n"
            + "import static demo.Malformed.compute + nonsense;\n"
            + "/*\nimport static demo.Comment.compute;\n*/\nclass Caller {}\n");
        foreach (string type in new[] { "Utility", "compute", "Wildcard", "Malformed", "Comment" })
            Write(type + ".java", "class " + type + " {}");
        Write("Utility.kt", "class Utility {}");
        Sync();
        Assert.Equal(File("Utility.java").Id, Assert.Single(Imports(importer)).ToEntityId);

        Write("other/Utility.java", "class Utility {}");
        Assert.False(Sync().FullRebuild);
        Assert.Empty(Imports(importer));
        System.IO.File.Delete(Path.Combine(_root, "other", "Utility.java"));
        Assert.False(Sync().FullRebuild);
        Assert.Equal(File("Utility.java").Id, Assert.Single(Imports(importer)).ToEntityId);
    }

    [Fact]
    public void Static_import_epoch_adds_owned_edge_without_rebuilding_or_changing_saved_entities()
    {
        const string importer = "Caller.java", target = "Utility.java";
        Write(importer, "import static demo.Utility.compute;\nclass Caller {}\n");
        Write(target, "class Utility {}");
        Sync();
        var caller = File(importer);
        var utility = File(target);
        var symbol = Declaration(importer, "Caller");
        foreach (var edge in Imports(importer)) Assert.True(_graph.DeleteRelation(edge.Id));
        var owner = AddOwnerLink(caller, utility.Id);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE semantic_jvm_import_topology SET epoch = 3 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(caller.Id, File(importer).Id);
        Assert.Equal(utility.Id, File(target).Id);
        Assert.Equal(symbol.Id, Declaration(importer, "Caller").Id);
        Assert.Equal(utility.Id, Assert.Single(Imports(importer)).ToEntityId);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);
    }

    [Fact]
    public void Spaced_static_import_epoch_preserves_saved_entities_and_owner_links()
    {
        const string importer = "Caller.java", target = "Utility.java";
        Write(importer, "import static demo . Utility \t. compute;\nclass Caller {}\n");
        Write(target, "class Utility {}");
        Sync();
        var caller = File(importer);
        var utility = File(target);
        var symbol = Declaration(importer, "Caller");
        foreach (var edge in Imports(importer)) Assert.True(_graph.DeleteRelation(edge.Id));
        var owner = AddOwnerLink(caller, utility.Id);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE semantic_jvm_import_topology SET epoch = 4 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(caller.Id, File(importer).Id);
        Assert.Equal(utility.Id, File(target).Id);
        Assert.Equal(symbol.Id, Declaration(importer, "Caller").Id);
        Assert.Equal(utility.Id, Assert.Single(Imports(importer)).ToEntityId);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);
    }

    [Fact]
    public void Static_wildcard_backfills_only_unique_owner_without_rebuilding_symbols()
    {
        const string importer = "Caller.java", target = "Utility.java";
        Write(importer, "import static demo . Utility . *; // owner only\n"
            + "import demo.Package.*;\nimport static demo.Malformed.*() ;\nclass Caller {}\n");
        Write(target, "class Utility {}");
        Write("Package.java", "class Package {}");
        Write("Malformed.java", "class Malformed {}");
        Sync();
        var caller = File(importer);
        var utility = File(target);
        var symbol = Declaration(importer, "Caller");
        foreach (var edge in Imports(importer)) Assert.True(_graph.DeleteRelation(edge.Id));
        var owner = AddOwnerLink(caller, utility.Id);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE semantic_jvm_import_topology SET epoch = 5 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(caller.Id, File(importer).Id);
        Assert.Equal(utility.Id, File(target).Id);
        Assert.Equal(symbol.Id, Declaration(importer, "Caller").Id);
        Assert.Equal(utility.Id, Assert.Single(Imports(importer)).ToEntityId);

        Write("other/Utility.java", "class Utility {}");
        Assert.False(Assert.Single(reopened.Sync(_request).Repositories).FullRebuild);
        Assert.Empty(Imports(importer));
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);
    }

    [Theory]
    [InlineData(".java", "import demo . Wanted; // keep")]
    [InlineData(".kt", "import demo \t. Wanted as Alias // keep")]
    public void Spaced_explicit_import_backfills_without_replacing_entities(string extension, string statement)
    {
        string importer = "Caller" + extension, target = "Wanted" + extension;
        Write(importer, statement + "\nimport demo . Wildcard . *;\nimport demo . Wrong Case;\nclass Caller {}");
        Write(target, "class Wanted {}");
        Write("Wildcard" + extension, "class Wildcard {}");
        Write("WrongCase" + extension, "class WrongCase {}");
        Sync();
        var caller = File(importer);
        var wanted = File(target);
        var symbol = Declaration(importer, "Caller");
        foreach (var edge in Imports(importer)) Assert.True(_graph.DeleteRelation(edge.Id));
        var owner = AddOwnerLink(caller, wanted.Id);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE semantic_jvm_import_topology SET epoch = 6 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(caller.Id, File(importer).Id);
        Assert.Equal(wanted.Id, File(target).Id);
        Assert.Equal(symbol.Id, Declaration(importer, "Caller").Id);
        Assert.Equal(wanted.Id, Assert.Single(Imports(importer)).ToEntityId);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);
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
