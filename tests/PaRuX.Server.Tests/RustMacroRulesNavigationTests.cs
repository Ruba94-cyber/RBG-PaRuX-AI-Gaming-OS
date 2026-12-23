using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RustMacroRulesNavigationTests
{
    [Fact]
    public void Direct_rust_macros_append_after_ordinary_rows_at_exact_physical_lines()
    {
        var rows = RepoIndexService.ExtractSymbols("fixture.rs",
        [
            "#[macro_export]",
            "macro_rules! greet {",
            "    () => { 1 };",
            "}",
            "fn steady() {}",
            "macro_rules ! r#match [ () => { 1 } ];",
            "macro_rules!done( () => { 2 });"
        ]);
        Assert.Equal(new[] { ("steady", 5), ("greet", 2), ("match", 6), ("done", 7) },
            rows.Select(row => (row.Name, row.LineNumber)));
        Assert.Equal("macro_rules ! r#match [ () => { 1 } ];", rows[2].Signature);
    }

    [Fact]
    public void Comments_strings_nested_tokens_and_bad_headers_do_not_supply_macro_navigation()
    {
        string[] lines =
        [
            "/* example",
            "macro_rules! comment_fake { () => {} }",
            "*/",
            "const EXAMPLE: &[u8] = br##\"",
            "macro_rules! string_fake { () => {} }",
            "\"##;",
            "wrap!(",
            "    macro_rules! invocation_tokens { () => {} }",
            ");",
            "mod nested {",
            "    macro_rules! out_of_scope { () => {} }",
            "}",
            "macro_rules! r#self { () => {} }",
            "macro_rules! enum { () => {} }",
            "macro_rules!qualified::name { () => {} }",
            "macro_rules! no_body",
            "macro_rules! unused!()",
            "macro_rules! /* trivia intentionally unsupported */ unsupported { () => {} }",
            "macro_rules! actual { () => {} } // brackets [",
            "const OPEN: char = '{';",
            "macro_rules! final_actual { () => {} }"
        ];
        var rows = RepoIndexService.ExtractSymbols("fixture.rs", lines);
        Assert.Equal(new[] { ("actual", 19), ("final_actual", 21) }, rows
            .Where(row => row.Signature.StartsWith("macro_rules", StringComparison.Ordinal))
            .Select(row => (row.Name, row.LineNumber)));
        Assert.DoesNotContain(RepoIndexService.ExtractSymbols("fixture.py", lines),
            row => row.Name is "actual" or "final_actual");
    }

    [Fact]
    public void Mismatched_token_tree_cannot_admit_a_later_macro_as_top_level()
    {
        var rows = RepoIndexService.ExtractSymbols("fixture.rs",
        [
            "macro_rules! valid { () => {} }",
            "wrap!(",
            "]",
            "macro_rules! not_proven { () => {} }"
        ]);
        Assert.Equal("valid", Assert.Single(rows).Name);
    }

    [Fact]
    public void Rust_only_epoch_adds_saved_location_without_replacing_existing_ids_or_links_then_tracks_edits()
    {
        using var sandbox = new Sandbox();
        const string relative = "fixture.rs";
        string source = Path.Combine(sandbox.Repository, relative);
        File.WriteAllText(source, "fn retained() {}\nmacro_rules! announce { () => {} }\n");
        File.WriteAllText(Path.Combine(sandbox.Repository, "other.cs"), "class Retained {}");
        var graph = new ContextGraphStore(sandbox.State);
        var index = new RepoIndexService(graph);
        var service = new SemanticIndexV2Service(sandbox.State, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = sandbox.Repository });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        service.Sync(request);
        service.Sync(request);
        string fileId = Assert.Single(graph.ListEntities("file"), row => row.Name == relative).Id;
        string original = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "retained").Id;
        string other = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id;
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Reviewed fixture", Source = "owner" });
        var relation = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = original, RelationType = "USES", Source = "owner" });
        if (graph.ListEntities("symbol").SingleOrDefault(row => row.Name == "announce") is { } current)
            Assert.True(graph.DeleteEntity(current.Id));
        using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(sandbox.State, "semantic-index-v2.db"), Pooling = false }.ToString()))
        {
            sql.Open();
            using var command = sql.CreateCommand();
            command.CommandText = "UPDATE semantic_rust_declaration_projection SET epoch=2 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var projected = new List<string>();
        index.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(sandbox.State, index);
        var unchanged = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(unchanged.FullRebuild);
        Assert.Equal(0, unchanged.ChangedFiles);
        Assert.Equal(new[] { relative }, projected);
        Assert.Equal(fileId, Assert.Single(graph.ListEntities("file"), row => row.Name == relative).Id);
        Assert.Equal(original, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "retained").Id);
        Assert.Equal(other, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, row => row.Id == relation.Id);
        SavedRepoSymbolSearchResult Find() => SavedRepoSymbolReader.Read(Path.Combine(sandbox.State, "context-graph.db"),
            SavedRepoSymbolSearchPolicy.RepositoryKey(sandbox.Repository)!, "announce", default, relative, filterFile: true);
        var hit = Assert.Single(Find().Symbols);
        Assert.Equal(("announce", relative, 2), (hit.Name, hit.RelativePath, hit.IndexedLine));

        projected.Clear();
        reopened.Sync(request);
        Assert.Empty(projected);

        File.WriteAllText(source, "fn retained() {}\n\nmacro_rules! announce { () => {} }\n");
        Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
        Assert.Equal(3, Assert.Single(Find().Symbols).IndexedLine);
        File.WriteAllText(source, "fn retained() {}\n");
        Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
        Assert.Empty(Find().Symbols);
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-rust-macro-navigation-");
        public string State => Directory.CreateDirectory(Path.Combine(_root.FullName, "state")).FullName;
        public string Repository => Directory.CreateDirectory(Path.Combine(_root.FullName, "repo")).FullName;
        public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
    }
}
