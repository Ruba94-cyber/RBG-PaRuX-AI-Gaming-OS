using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RustModuleTopologyTests : IDisposable
{
    private const string Importer = "src/lib.rs", Flat = "src/util.rs", Nested = "src/util/mod.rs";
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-rust-relations-");
    private readonly string _root, _state;
    private readonly ContextGraphStore _graph;
    private readonly RepoIndexService _projector;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" } };

    public RustModuleTopologyTests()
    {
        _root = _fixture.CreateSubdirectory("src-data").FullName;
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _projector = new RepoIndexService(_graph);
        _service = new SemanticIndexV2Service(_state, _projector);
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Theory]
    [InlineData(Flat, Nested)]
    [InlineData(Nested, Flat)]
    public void Adding_competing_layout_withdraws_only_the_existing_relation_and_removal_restores_it(string original, string rival)
    {
        Write(Importer, "mod util;\npub fn perform() {}");
        Write(original, "pub fn value() {}");
        Sync();
        var importer = FileRow(Importer);
        Assert.Equal(FileRow(original).Id, Assert.Single(Imports()).ToEntityId);

        Write(rival, "pub fn value() {}");
        var added = Sync();
        Assert.False(added.FullRebuild);
        Assert.Equal(0, added.ChangedFiles);
        Assert.Empty(Imports());
        Assert.Equal(importer.Id, FileRow(Importer).Id);

        File.Delete(Path.Combine(_root, original));
        Sync();
        Assert.Equal(FileRow(rival).Id, Assert.Single(Imports()).ToEntityId);
        Assert.Equal(importer.Id, FileRow(Importer).Id);
    }

    [Fact]
    public void Existing_owned_relation_is_repaired_on_unchanged_files_without_erasing_manual_links_or_symbols()
    {
        Write(Importer, "mod util;\npub fn perform() {}");
        Write(Flat, "pub fn value() {}");
        Write(Nested, "pub fn value() {}");
        Sync();
        var caller = FileRow(Importer);
        var symbol = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "perform").Id;
        var manual = _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = caller.Id, ToEntityId = FileRow(Flat).Id, Source = "owner", RelationType = "DEPENDS_ON" });
        if (Imports().Count == 0)
            _graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = caller.Id, ToEntityId = FileRow(Flat).Id,
                    Source = caller.Source![..^Importer.Length], RelationType = "DEPENDS_ON" });

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        // Recreate a pre-epoch database's missing witness without changing source fingerprints.
        sql.CommandText = "DROP TABLE IF EXISTS semantic_rust_module_topology;";
        sql.ExecuteNonQuery();

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Empty(Imports());
        Assert.Equal(caller.Id, FileRow(Importer).Id);
        Assert.Equal(symbol, Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "perform").Id);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, item => item.Id == manual.Id);
        sql.CommandText = "SELECT epoch FROM semantic_rust_module_topology WHERE alias='fixture';";
        Assert.Equal(2L, sql.ExecuteScalar());
    }

    [Fact]
    public void Ambiguous_local_pair_never_falls_through_to_existing_root_candidate()
    {
        Write(Importer, "mod util;");
        Write(Flat, "pub fn value() {}");
        Write(Nested, "pub fn value() {}");
        Write("util.rs", "pub fn value() {}");
        Sync();
        Assert.Empty(Imports());
    }

    [Theory]
    [InlineData("/* outer\n/* inner */\nmod util;\n*/")]
    [InlineData("const SAMPLE: &str = r###\"\nmod util;\n\"# not a terminator\nmod util;\n\"###;")]
    [InlineData("const SAMPLE: &[u8] = br\"\nmod util;\n\";")]
    [InlineData("const SAMPLE: &str = \"\nmod util;\n\";")]
    public void Rust_module_looking_lines_in_literal_or_comment_are_not_fresh_dependencies(string fixture)
    {
        Write(Importer, fixture + "\nfn borrow<'a>(item: &'a str) {}\nconst C: char = '\"';\nfn r#type() {}\nmod real;");
        Write(Flat, "pub fn value() {}");
        Write("src/real.rs", "pub fn actual() {}");
        Sync();
        Assert.Equal(FileRow("src/real.rs").Id, Assert.Single(Imports()).ToEntityId);

        Write(Importer, "mod util;\nmod real;");
        Assert.False(Sync().FullRebuild);
        Assert.Equal(2, Imports().Count);
        Write(Importer, fixture + "\nmod real;");
        Assert.False(Sync().FullRebuild);
        Assert.Equal(FileRow("src/real.rs").Id, Assert.Single(Imports()).ToEntityId);
    }

    [Fact]
    public void Epoch_two_repairs_a_stale_lexical_relation_on_unchanged_files_without_erasing_manual_links()
    {
        Write(Importer, "const SAMPLE: &str = r#\"\nmod util;\n\"#;\npub fn perform() {}");
        Write(Flat, "pub fn value() {}");
        Sync();
        var caller = FileRow(Importer);
        var target = FileRow(Flat);
        var symbol = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "perform").Id;
        if (Imports().Count == 0)
            _graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = caller.Id, ToEntityId = target.Id,
                    Source = caller.Source![..^Importer.Length], RelationType = "DEPENDS_ON" });
        var manual = _graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = caller.Id, ToEntityId = target.Id, Source = "owner", RelationType = "DEPENDS_ON" });

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE semantic_rust_module_topology SET epoch=1 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_state, _projector);
        var report = Assert.Single(reopened.Sync(_request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Empty(projected);
        Assert.Empty(Imports());
        Assert.Equal(caller.Id, FileRow(Importer).Id);
        Assert.Equal(symbol, Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "perform").Id);
        Assert.Contains(_graph.GetNeighborhood(caller.Id)!.OutgoingRelations, item => item.Id == manual.Id);
        sql.CommandText = "SELECT epoch FROM semantic_rust_module_topology WHERE alias='fixture';";
        Assert.Equal(2L, sql.ExecuteScalar());
    }

    [Theory]
    [InlineData("/* outer\n/* inner */\npub fn fake() {}\n*/")]
    [InlineData("const SAMPLE: &str = r###\"\npub fn fake() {}\n\"# not a terminator\npub fn fake() {}\n\"###;")]
    [InlineData("const SAMPLE: &[u8] = br\"\npub fn fake() {}\n\";")]
    [InlineData("const SAMPLE: &str = \"\npub fn fake() {}\n\";")]
    [InlineData("// ordinary source with no embedded declaration")]
    public void Saved_Rust_symbols_ignore_examples_and_keep_physical_lines_after_doc_comments(string fixture)
    {
        const string body = "\n/// An example with an open parenthesis (\npub async fn actual(\n    value: i32,\n) {}\nmod real;";
        int actualLine = fixture.Count(ch => ch == '\n') + 3;
        Write(Importer, fixture + body);
        Write("src/real.rs", "pub fn confirmed() {}");
        Sync();

        string key = SavedRepoSymbolSearchPolicy.RepositoryKey(_root)!;
        Assert.Empty(_graph.BrowseSavedSymbols(key, "fake", CancellationToken.None).Symbols);
        var symbol = Assert.Single(_graph.BrowseSavedSymbols(key, "actual", CancellationToken.None).Symbols);
        Assert.Equal(Importer, symbol.RelativePath);
        Assert.Equal(actualLine, symbol.IndexedLine);
        Assert.Contains("value: i32", Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "actual").MetadataJson);
        Assert.Equal(FileRow("src/real.rs").Id, Assert.Single(Imports()).ToEntityId);

        Write(Importer, "pub fn replaced() {}\n" + fixture + body);
        Assert.False(Sync().FullRebuild);
        Assert.Empty(_graph.BrowseSavedSymbols(key, "fake", CancellationToken.None).Symbols);
        Assert.Equal(actualLine + 1,
            Assert.Single(_graph.BrowseSavedSymbols(key, "actual", CancellationToken.None).Symbols).IndexedLine);
        Assert.Single(_graph.BrowseSavedSymbols(key, "replaced", CancellationToken.None).Symbols);
    }

    [Fact]
    public void Missing_rust_declaration_witness_backfills_unchanged_sources_without_replacing_prior_rows()
    {
        Write(Importer, "mod util;\npub fn perform() {}\npub const LIMIT: usize = 2;");
        Write(Flat, "pub fn value() {}");
        Write("src/unrelated.cs", "public class Ordinary {}");
        Sync();
        Sync();

        var file = FileRow(Importer);
        var original = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "perform").Id;
        var constant = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "LIMIT").Id;
        Assert.True(_graph.DeleteEntity(constant));
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "DROP TABLE semantic_rust_declaration_projection;";
        sql.ExecuteNonQuery();

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var report = Sync();
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Equal(new[] { Importer, Flat }.Order(), projected.Order());
        string key = SavedRepoSymbolSearchPolicy.RepositoryKey(_root)!;
        Assert.Equal(new SavedRepoSymbol("LIMIT", Importer, 3),
            Assert.Single(_graph.BrowseSavedSymbols(key, "LIMIT", CancellationToken.None).Symbols));
        Assert.Equal(file.Id, FileRow(Importer).Id);
        Assert.Equal(original, Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "perform").Id);
        Assert.Equal(FileRow(Flat).Id, Assert.Single(Imports()).ToEntityId);

        projected.Clear();
        Sync();
        Assert.Empty(projected);
    }

    [Fact]
    public void Earlier_rust_projection_epoch_refreshes_raw_names_in_unchanged_files_only()
    {
        Write(Importer, "pub fn ordinary() {}\npub fn r#match() {}");
        Write("src/unrelated.cs", "public class Ordinary {}");
        Sync();
        Sync();
        var file = FileRow(Importer).Id;
        var ordinary = Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "ordinary").Id;
        var raw = _graph.ListEntities("symbol").SingleOrDefault(item => item.Name == "match");
        if (raw is not null) Assert.True(_graph.DeleteEntity(raw.Id));

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_state, "semantic-index-v2.db"), Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE semantic_rust_declaration_projection SET epoch=1 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var projected = new List<string>();
        _projector.AfterFileProjectedForTest = projected.Add;
        var report = Sync();
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Equal(new[] { Importer }, projected);
        string key = SavedRepoSymbolSearchPolicy.RepositoryKey(_root)!;
        Assert.Equal(new SavedRepoSymbol("match", Importer, 2),
            Assert.Single(_graph.BrowseSavedSymbols(key, "match", CancellationToken.None).Symbols));
        Assert.Equal(file, FileRow(Importer).Id);
        Assert.Equal(ordinary, Assert.Single(_graph.ListEntities("symbol"), item => item.Name == "ordinary").Id);

        projected.Clear();
        Sync();
        Assert.Empty(projected);
    }

    private SemanticRepositorySyncResult Sync() => Assert.Single(_service.Sync(_request).Repositories);
    private ContextEntityDto FileRow(string path) => Assert.Single(_graph.ListEntities("file"), row => row.Name == path);
    private IReadOnlyList<ContextRelationDto> Imports() =>
        _graph.GetNeighborhood(FileRow(Importer).Id)!.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON" && item.Source != "owner").ToArray();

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
