using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JavaScriptInstanceMethodNavigationTests
{
    [Theory]
    [InlineData(".js")]
    [InlineData(".mjs")]
    [InlineData(".cjs")]
    public void Exact_instance_keys_are_distinct_from_static_declarations(string extension)
    {
        string prefix = extension == ".cjs" ? "" : "export ";
        var rows = RepoIndexService.ExtractSymbols("codec" + extension,
        [
            prefix + "class Codec {",
            "  static decode() {}",
            "  decode() {}",
            "  [",
            "    'encode-item'",
            "  ]() {}",
            "  confusing() {} confusing = 1;",
            "  #private() {} get ui() {}",
            "}",
            "const Reader = class Hidden { async *next() {} };",
            "class Dynamic { decode() {} [name] = 1; }",
            "let Editable = class { skip() {} };"
        ]);
        Assert.Contains(("Codec.decode", "static method Codec.decode", 2), rows);
        Assert.Equal(new[]
        {
            ("Codec.prototype.decode", "instance method Codec.prototype.decode", 3),
            ("Codec.prototype.encode-item", "instance method Codec.prototype.encode-item", 5),
            ("Reader.prototype.next", "instance method Reader.prototype.next", 10)
        }, rows.TakeLast(3));
        Assert.Equal(3, rows.Count(row => row.Signature.StartsWith("instance method ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Inherited_keys_fields_and_ambiguous_class_or_member_names_do_not_supply_locations()
    {
        var rows = RepoIndexService.ExtractSymbols("codec.mjs",
        [
            "class Parent { inherited() {} }",
            "class Child extends Parent { own() {} callableField = () => true; }",
            "class Dynamic { intended() {} [unknownKey]() {} }",
            "class Colliding { render() {} Render() {} unique() {} }",
            "class CaseClass { first() {} }",
            "const caseclass = class { second() {} };"
        ]);
        Assert.Equal(new[]
        {
            ("Parent.prototype.inherited", "instance method Parent.prototype.inherited", 1),
            ("Child.prototype.own", "instance method Child.prototype.own", 2),
            ("Colliding.prototype.unique", "instance method Colliding.prototype.unique", 4)
        }, rows.Where(row => row.Signature.StartsWith("instance method ", StringComparison.Ordinal)));
    }

    [Fact]
    public void JavaScript_only_epoch_appends_exact_saved_navigation_without_replacing_prior_rows()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "parux-js-instance-index-" + Guid.NewGuid().ToString("N"));
        string state = Path.Combine(sandbox, "state");
        string repo = Path.Combine(sandbox, "repo");
        Directory.CreateDirectory(state);
        Directory.CreateDirectory(repo);
        try
        {
            const string path = "codec.mjs";
            string sourceFile = Path.Combine(repo, path);
            File.WriteAllText(sourceFile, "export class Codec {\n  // member\n    decode() {}\n}");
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
            if (graph.ListEntities("symbol").SingleOrDefault(row => row.Name == "Codec.prototype.decode") is { } newer)
                Assert.True(graph.DeleteEntity(newer.Id));

            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_javascript_projection SET epoch=8 WHERE alias='fixture';";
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
                    SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!, "Codec.prototype.decode", default, path, filterFile: true);
            var hit = Assert.Single(Find(state, repo, path).Symbols);
            Assert.Equal(("Codec.prototype.decode", path, 3), (hit.Name, hit.RelativePath, hit.IndexedLine));

            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);

            File.WriteAllText(sourceFile, "export class Codec {\n  // member\n\n    decode() {}\n}");
            var moved = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(moved.FullRebuild);
            Assert.Equal(1, moved.ChangedFiles);
            Assert.Equal(4, Assert.Single(Find(state, repo, path).Symbols).IndexedLine);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(sandbox, recursive: true);
        }
    }
}
