using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JavaScriptObjectMethodNavigationTests
{
    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Direct_constant_bindings_append_owner_qualified_methods_at_the_key_line(string extension)
    {
        string prefix = extension == ".cjs" ? "" : "export ";
        string[] lines =
        [
            prefix + "const codec = {",
            "  encode() {},",
            "  [",
            "    'decode-card'",
            "  ]() {},",
            "  async *readNext() {}",
            "};",
            "const preview = { encode() {} };",
            "function existing() {}"
        ];
        Assert.Equal(new[]
        {
            ("existing", "function existing", 9),
            ("codec.encode", "object method codec.encode", 2),
            ("codec.decode-card", "object method codec.decode-card", 4),
            ("codec.readNext", "object method codec.readNext", 6),
            ("preview.encode", "object method preview.encode", 8)
        }, RepoIndexService.ExtractSymbols("src/codec" + extension, lines));
    }

    [Fact]
    public void Dynamic_shadowing_duplicates_accessors_and_unbound_objects_do_not_claim_locations()
    {
        string[] lines =
        [
            "const dynamic = { target() {}, [key]() {} };",
            "const spread = { target() {}, ...unknown };",
            "const exact = {",
            """  clash() {}, '\u0063lash': 0,""",
            "  get display() {}, nested: { target() {} },",
            "  alias: elsewhere, 'part.name'() {}, 'trailing '() {},",
            "  usable() {}",
            "};",
            "let editable = { hidden() {} };",
            "use({ notABinding() {} });"
        ];
        var rows = RepoIndexService.ExtractSymbols("src/codec.js", lines);
        Assert.Equal(("exact.usable", "object method exact.usable", 7), Assert.Single(rows));
    }

    [Fact]
    public void Object_methods_do_not_displace_existing_declarations_when_the_index_is_full()
    {
        string[] lines = ["const codec = { encode() {} };",
            .. Enumerable.Range(0, 1024).Select(n => $"function retained{n}() {{}}")];
        var rows = RepoIndexService.ExtractSymbols("src/codec.js", lines);
        Assert.Equal(1024, rows.Count);
        Assert.Equal("retained1023", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "codec.encode");
    }

    [Fact]
    public void Reopened_epoch_six_projects_unchanged_bytes_and_exact_saved_file_navigation()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "parux-js-object-index-" + Guid.NewGuid().ToString("N"));
        string state = Path.Combine(sandbox, "state");
        string repo = Path.Combine(sandbox, "repo");
        Directory.CreateDirectory(state);
        Directory.CreateDirectory(repo);
        try
        {
            const string path = "codec.mjs";
            string sourceFile = Path.Combine(repo, path);
            File.WriteAllText(sourceFile, "export function keep() {}\nexport const codec = {\n  encode() {}\n};");
            File.WriteAllText(Path.Combine(repo, "untouched.cs"), "class Retained {}");
            var graph = new ContextGraphStore(state);
            var index = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, index);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
            service.Sync(request);
            service.Sync(request); // The incremental pass creates the verified projection witness.

            string fileId = Assert.Single(graph.ListEntities("file"), row => row.Name == path).Id;
            string keepId = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "keep").Id;
            string untouched = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id;
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Reviewed fixture", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = keepId, RelationType = "USES", Source = "owner" });
            if (graph.ListEntities("symbol").SingleOrDefault(row => row.Name == "codec.encode") is { } newer)
                Assert.True(graph.DeleteEntity(newer.Id));

            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_javascript_projection SET epoch=6 WHERE alias='fixture';";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var projected = new List<string>();
            index.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, index);
            var result = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            Assert.Equal(new[] { path }, projected);
            Assert.Equal(fileId, Assert.Single(graph.ListEntities("file"), row => row.Name == path).Id);
            Assert.Equal(keepId, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "keep").Id);
            Assert.Equal(untouched, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);

            static SavedRepoSymbolSearchResult Find(string state, string repo, string path) =>
                SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
                    SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!, "codec.encode", default, path, filterFile: true);
            var hit = Assert.Single(Find(state, repo, path).Symbols);
            Assert.Equal("codec.encode", hit.Name);
            Assert.Equal(path, hit.RelativePath);
            Assert.Equal(3, hit.IndexedLine);

            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);

            File.WriteAllText(sourceFile, "export function keep() {}\nexport const codec = {\n\n  encode() {}\n};");
            var moved = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(moved.FullRebuild);
            Assert.Equal(1, moved.ChangedFiles);
            Assert.Equal(4, Assert.Single(Find(state, repo, path).Symbols).IndexedLine);
            Assert.Equal(untouched, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(sandbox, recursive: true);
        }
    }
}
