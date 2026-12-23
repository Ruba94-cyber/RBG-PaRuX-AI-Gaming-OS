using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JavaScriptStaticMethodNavigationTests
{
    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Direct_named_and_constant_bound_classes_append_exact_static_key_lines(string extension)
    {
        string prefix = extension == ".cjs" ? "" : "export ";
        string[] lines =
        [
            prefix + "class Codec {",
            "  static",
            "    decode() {}",
            "  static [",
            "    'encode-item'",
            "  ]() {}",
            "  decode() {}",
            "}",
            "const Reader = class PrivateName { static async *next() {} };",
            "const old = { key() {} };"
        ];
        var rows = RepoIndexService.ExtractSymbols("src/codec" + extension, lines);
        Assert.Contains(("decode", "method decode", 3), rows);
        Assert.Contains(("decode", "method decode", 7), rows);
        Assert.DoesNotContain(rows, row => row.Name.Contains("PrivateName", StringComparison.Ordinal));
        Assert.Equal(new[]
        {
            ("old.key", "object method old.key", 10),
            ("Codec.decode", "static method Codec.decode", 3),
            ("Codec.encode-item", "static method Codec.encode-item", 5),
            ("Reader.next", "static method Reader.next", 9),
            ("Codec.prototype.decode", "instance method Codec.prototype.decode", 7),
        }, rows.TakeLast(5));
    }

    [Fact]
    public void Competing_static_keys_and_unproven_owners_never_receive_an_alias()
    {
        string[] lines =
        [
            "class Competing { static read() {} static ['read'] = 1; static READ() {} static safe() {} }",
            "class Computed { static read() {} static [name]() {} }",
            "class WithBlock { static read() {} static {} }",
            "class Mixed { static #private() {} static get getter() {} static fn = () => 1; static exact() {} }",
            "class CaseOwner { static one() {} }",
            "const caseowner = class { static two() {} };",
            "let Editable = class { static read() {} };",
            "const factory = () => class { static read() {} };",
            "function wrap() { class Nested { static read() {} } }"
        ];
        var rows = RepoIndexService.ExtractSymbols("src/codec.mjs", lines);
        Assert.Equal(new[]
        {
            ("Competing.safe", "static method Competing.safe", 1),
            ("Mixed.exact", "static method Mixed.exact", 4)
        }, rows.Where(row => row.Signature.StartsWith("static method ", StringComparison.Ordinal)));
    }

    [Fact]
    public void New_alias_does_not_displace_older_symbol_rows_or_extend_to_other_languages()
    {
        string[] lines = ["class Codec { static decode() {} }",
            .. Enumerable.Range(0, 1022).Select(n => $"function retained{n}() {{}}")];
        var rows = RepoIndexService.ExtractSymbols("codec.js", lines);
        Assert.Equal(1024, rows.Count);
        Assert.Equal("retained1021", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "Codec.decode");
        Assert.DoesNotContain(RepoIndexService.ExtractSymbols("codec.ts", ["class Codec { static decode() {} }"]),
            row => row.Signature.StartsWith("static method ", StringComparison.Ordinal));
    }

    [Fact]
    public void JavaScript_only_epoch_appends_exact_saved_navigation_without_replacing_prior_rows()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "parux-js-static-index-" + Guid.NewGuid().ToString("N"));
        string state = Path.Combine(sandbox, "state");
        string repo = Path.Combine(sandbox, "repo");
        Directory.CreateDirectory(state);
        Directory.CreateDirectory(repo);
        try
        {
            const string path = "codec.mjs";
            string sourceFile = Path.Combine(repo, path);
            File.WriteAllText(sourceFile, "export class Codec {\n  static\n    decode() {}\n}");
            File.WriteAllText(Path.Combine(repo, "untouched.cs"), "class Retained {}");
            var graph = new ContextGraphStore(state);
            var index = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, index);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
            service.Sync(request);
            service.Sync(request);

            string fileId = Assert.Single(graph.ListEntities("file"), row => row.Name == path).Id;
            string bareId = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "decode").Id;
            string untouched = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id;
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Reviewed fixture", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = bareId, RelationType = "USES", Source = "owner" });
            if (graph.ListEntities("symbol").SingleOrDefault(row => row.Name == "Codec.decode") is { } newer)
                Assert.True(graph.DeleteEntity(newer.Id));

            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_javascript_projection SET epoch=7 WHERE alias='fixture';";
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
            Assert.Equal(bareId, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "decode").Id);
            Assert.Equal(untouched, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Retained").Id);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);

            static SavedRepoSymbolSearchResult Find(string state, string repo, string path) =>
                SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
                    SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!, "Codec.decode", default, path, filterFile: true);
            var hit = Assert.Single(Find(state, repo, path).Symbols);
            Assert.Equal(("Codec.decode", path, 3), (hit.Name, hit.RelativePath, hit.IndexedLine));

            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);

            File.WriteAllText(sourceFile, "export class Codec {\n  static\n\n    decode() {}\n}");
            var moved = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(moved.FullRebuild);
            Assert.Equal(1, moved.ChangedFiles);
            Assert.Equal(4, Assert.Single(Find(state, repo, path).Symbols).IndexedLine);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(sandbox, recursive: true);
        }
    }
}
