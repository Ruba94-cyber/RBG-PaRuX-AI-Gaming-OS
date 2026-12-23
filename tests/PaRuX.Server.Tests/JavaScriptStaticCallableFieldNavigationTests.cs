using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JavaScriptStaticCallableFieldNavigationTests
{
    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Same_named_fields_have_distinct_owner_locations(string extension)
    {
        string[] lines =
        [
            "class Decoder {",
            "  static",
            "    decode = () => 1;",
            "  instance = () => 2;",
            "}",
            "const Other = class PrivateName {",
            "  static [",
            "    'decode'",
            "  ] = function () {};",
            "};",
            "class Third { static decode() {} }",
            "const helper = { read: () => 3 };"
        ];
        var rows = RepoIndexService.ExtractSymbols("decoder" + extension, lines);
        Assert.Contains(("decode", "callable field decode", 3), rows);
        Assert.Contains(("instance", "callable field instance", 4), rows);
        Assert.Contains(("Third.decode", "static method Third.decode", 11), rows);
        Assert.Equal(new[]
        {
            ("helper.read", "object callable property helper.read", 12),
            ("Decoder.decode", "static callable field Decoder.decode", 3),
            ("Other.decode", "static callable field Other.decode", 8),
        }, rows.TakeLast(3));
        Assert.DoesNotContain(rows, row => row.Name is "Decoder.prototype.instance" or "Decoder.instance" or "PrivateName.decode");
    }

    [Fact]
    public void Unknown_class_shape_or_conflicting_owner_cannot_supply_exact_callable_field()
    {
        string[] lines =
        [
            "class Duplicate { static read = () => 1; static READ() {} static safe = () => 2; }",
            "class Computed { static read = () => 1; static [name] = 2; }",
            "class WithBlock { static read = () => 1; static {} }",
            "class CaseOwner { static read = () => 1; }",
            "const caseowner = { other() {} };",
            "let Mutable = class { static read = () => 1; };",
            "class Private { static #read = () => 1; static notCallable = 2; }",
            "function scope() { class Nested { static read = () => 1; } }"
        ];
        var rows = RepoIndexService.ExtractSymbols("decoder.mjs", lines);
        Assert.Equal(("Duplicate.safe", "static callable field Duplicate.safe", 1),
            Assert.Single(rows, row => row.Signature.StartsWith("static callable field ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Appended_alias_does_not_displace_older_rows_or_extend_to_another_language()
    {
        string[] lines = ["class Codec { static decode = () => 1; }",
            .. Enumerable.Range(0, 1022).Select(n => $"function retained{n}() {{}}")];
        var rows = RepoIndexService.ExtractSymbols("decoder.js", lines);
        Assert.Equal(1024, rows.Count);
        Assert.Contains(("decode", "callable field decode", 1), rows);
        Assert.DoesNotContain(rows, row => row.Name == "Codec.decode");
        Assert.DoesNotContain(RepoIndexService.ExtractSymbols("decoder.ts", [lines[0]]),
            row => row.Signature.StartsWith("static callable field ", StringComparison.Ordinal));
    }

    [Fact]
    public void JavaScript_epoch_appends_callable_field_and_incremental_reindex_withdraws_ambiguous_alias()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "parux-js-static-field-index-" + Guid.NewGuid().ToString("N"));
        string state = Path.Combine(sandbox, "state");
        string repo = Path.Combine(sandbox, "repo");
        Directory.CreateDirectory(state);
        Directory.CreateDirectory(repo);
        try
        {
            const string path = "codec.mjs";
            string sourceFile = Path.Combine(repo, path);
            File.WriteAllText(sourceFile, "export class Codec {\n  static\n    decode = () => 1;\n}");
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
                command.CommandText = "UPDATE semantic_javascript_projection SET epoch=10 WHERE alias='fixture';";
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

            File.WriteAllText(sourceFile, "export class Codec {\n  static\n\n    decode = () => 1;\n}");
            var moved = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(moved.FullRebuild);
            Assert.Equal(1, moved.ChangedFiles);
            Assert.Equal(4, Assert.Single(Find(state, repo, path).Symbols).IndexedLine);
            File.WriteAllText(sourceFile, "export class Codec { static decode = () => 1; static [unknown] = 7; }");
            Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
            Assert.Empty(Find(state, repo, path).Symbols);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(sandbox, recursive: true);
        }
    }
}
