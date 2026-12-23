using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JavaScriptObjectCallablePropertyNavigationTests
{
    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Direct_callable_properties_append_at_key_lines_without_call_resolution(string extension)
    {
        string prefix = extension == ".cjs" ? "" : "export ";
        string[] lines =
        [
            prefix + "const codec = {",
            "  encode:",
            "    payload => payload,",
            "  ['decode-card']: async function implementation() {},",
            "  original() {},",
            "  resolvedElsewhere: external,",
            "  get display() { return () => 'a'; },",
            "};",
            "function retained() {}",
            "const Reader = class { static read() {} readLocal() {} };"
        ];
        var rows = RepoIndexService.ExtractSymbols("codec" + extension, lines);
        Assert.Equal(new[]
        {
            ("codec.encode", "object callable property codec.encode", 2),
            ("codec.decode-card", "object callable property codec.decode-card", 4)
        }, rows.TakeLast(2));
        Assert.Contains(rows, item => item.Name == "codec.original");
        Assert.Contains(rows, item => item.Name == "Reader.prototype.readLocal");
        Assert.DoesNotContain(rows, item => item.Name is "implementation" or "codec.display" or "codec.resolvedElsewhere");
    }

    [Fact]
    public void Unknown_keys_spreads_and_ambiguous_names_do_not_publish_aliases()
    {
        string[] lines =
        [
            "const dynamic = { run: () => 1, [key]: 0 };",
            "const spread = { run: () => 1, ...other };",
            "const exact = { run: () => 1, Run: 0, 'part.name': () => 1, '__proto__': () => 1, valid: () => 1 };",
            "let editable = { run: () => 1 };",
            "check({ run: () => 1 });",
            "const Codec = { run: () => 1 };",
            "const codec = { run: () => 1 };",
            "const Config = { run: () => 1 };",
            "class config {}"
        ];
        Assert.Equal(("exact.valid", "object callable property exact.valid", 3),
            Assert.Single(RepoIndexService.ExtractSymbols("codec.js", lines), row => row.Signature.StartsWith("object ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Callable_property_does_not_displace_older_methods_at_the_budget()
    {
        string[] lines = ["const codec = { newAlias: () => 1, existingMethod() {} };",
            .. Enumerable.Range(0, 1023).Select(n => $"function retained{n}() {{}}")];
        var rows = RepoIndexService.ExtractSymbols("codec.js", lines);
        Assert.Equal(1024, rows.Count);
        Assert.Equal("codec.existingMethod", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "codec.newAlias");
    }

    [Fact]
    public void Epoch_ten_adds_matching_saved_alias_without_replacing_file_or_existing_symbols()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "parux-js-callable-" + Guid.NewGuid().ToString("N"));
        string state = Path.Combine(sandbox, "state");
        string repo = Path.Combine(sandbox, "repo");
        Directory.CreateDirectory(state);
        Directory.CreateDirectory(repo);
        try
        {
            const string path = "codec.mjs";
            string sourceFile = Path.Combine(repo, path);
            const string fixture = "export const codec = { keep() {},\n  locate: () => 42\n};";
            File.WriteAllText(sourceFile, fixture);
            File.WriteAllText(Path.Combine(repo, "retained.cs"), "class Retained {}");
            var graph = new ContextGraphStore(state);
            var index = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, index);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
            service.Sync(request);
            service.Sync(request);

            string fileId = Assert.Single(graph.ListEntities("file"), row => row.Name == path).Id;
            string keepId = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "codec.keep").Id;
            string retainedId = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id;
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Reference", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = keepId, RelationType = "USES", Source = "owner" });
            if (graph.ListEntities("symbol").SingleOrDefault(row => row.Name == "codec.locate") is { } newRow)
                Assert.True(graph.DeleteEntity(newRow.Id));
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_javascript_projection SET epoch=9 WHERE alias='fixture';";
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
            Assert.Equal(keepId, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "codec.keep").Id);
            Assert.Equal(retainedId, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);

            SavedRepoSymbolSearchResult Find() => SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
                SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!, "codec.locate", default, path, filterFile: true);
            var hit = Assert.Single(Find().Symbols);
            Assert.Equal(path, hit.RelativePath);
            Assert.Equal(2, hit.IndexedLine);
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);

            File.WriteAllText(sourceFile, "\n" + fixture);
            var edited = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(edited.FullRebuild);
            Assert.Equal(1, edited.ChangedFiles);
            Assert.Equal(3, Assert.Single(Find().Symbols).IndexedLine);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(sandbox, recursive: true);
        }
    }
}
