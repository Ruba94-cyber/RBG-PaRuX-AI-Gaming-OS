using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpConversionLocalProjectionTests
{
    internal const string Fixture = """
        namespace Scale;
        struct Reading {
        #line 500
            public static implicit operator int(Reading source) {
                int @Convert() { int Nested() => 2; return Nested(); }
                System.Func<int> callback = () => { int InLambda() => 3; return InLambda(); };
                return @Convert();
            }
            public static explicit operator checked long(Reading source) {
                long Convert() => 4;
                return Convert();
            }
        }
        struct Sensor {
            public static implicit operator int(Sensor source) {
                int Convert() => 5;
                return Convert();
            }
        }
        """;

    private const string Query = "conversion local implicit operator Scale.Reading -> int.Convert";

    [Fact]
    public void Conversions_keep_distinct_lexical_owner_target_and_physical_local_lines()
    {
        var rows = CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!;
        var implicitLocal = Assert.Single(rows, row => row.Name == Query);
        Assert.Equal(5, implicitLocal.LineNumber);
        Assert.Equal("conversion local implicit operator Scale.Reading -> int.@Convert", implicitLocal.Signature);
        Assert.Equal(10, Assert.Single(rows, row => row.Name == "conversion local explicit operator checked Scale.Reading -> long.Convert").LineNumber);
        Assert.Equal(16, Assert.Single(rows, row => row.Name == "conversion local implicit operator Scale.Sensor -> int.Convert").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name.EndsWith(".Nested") || row.Name.EndsWith(".InLambda"));
        Assert.Contains(rows, row => row.Name == "implicit operator int");
        int firstLocal = rows.FindIndex(row => row.Name.StartsWith("conversion local ", StringComparison.Ordinal));
        Assert.All(rows.Skip(firstLocal), row => Assert.StartsWith("conversion local ", row.Name));
    }

    [Fact]
    public void Ambiguous_owner_or_case_equivalent_local_names_do_not_guess_a_destination()
    {
        const string text = """
            namespace Scale;
            partial struct Reading {
                public static implicit operator int(Reading source) { int Lost() => 1; return Lost(); }
            }
            partial struct @Reading {
                public static implicit operator int(int source) => source;
            }
            struct Sensor {
                public static implicit operator int(Sensor source) {
                    { int Alias() => 1; }
                    { int alias() => 1; }
                    int Exact() => 1;
                    return Exact();
                }
            }
            """;
        var rows = CSharpDeclarationIndex.TryRead(text.Split('\n'), default)!;
        var only = Assert.Single(rows, row => row.Name.StartsWith("conversion local ", StringComparison.Ordinal));
        Assert.Equal("conversion local implicit operator Scale.Sensor -> int.Exact", only.Name);
        Assert.Equal(12, only.LineNumber);
    }

    [Fact]
    public void Saved_file_search_finds_only_the_exact_conversion_local_location()
    {
        var directory = Directory.CreateTempSubdirectory("parux-conversion-reader-");
        try
        {
            string db = Path.Combine(directory.FullName, "graph.db");
            const string file = "Scale.cs";
            string key = SavedRepoSymbolSearchPolicy.RepositoryKey(directory.FullName)!;
            using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "CREATE TABLE context_entities(id TEXT PRIMARY KEY, entity_type TEXT, name TEXT, source TEXT, metadata_json TEXT);";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO context_entities VALUES($id,'symbol',$name,$source,$metadata)";
            foreach (var row in CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                command.Parameters.AddWithValue("$name", row.Name);
                command.Parameters.AddWithValue("$source", "repo-index:" + key + "::" + file);
                command.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(new { relativePath = file, line = row.LineNumber }));
                command.ExecuteNonQuery();
            }
            Assert.Equal(new SavedRepoSymbol(Query, file, 5), Assert.Single(
                SavedRepoSymbolReader.Read(db, key, Query, default, file, filterFile: true).Symbols));
            Assert.Empty(SavedRepoSymbolReader.Read(db, key, Query, default, "Other.cs", filterFile: true).Symbols);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Csharp_epoch_reobserves_conversion_locals_without_replacing_existing_ids_or_links()
    {
        var scratch = Directory.CreateTempSubdirectory("parux-conversion-fixture-");
        try
        {
            string root = scratch.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            const string relative = "Scale.cs", query = Query;
            File.WriteAllText(Path.Combine(root, relative), Fixture);
            File.WriteAllText(Path.Combine(root, "other.go"), "package fixture\nfunc Unrelated() {}");
            string state = scratch.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, projector);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"] };
            service.Sync(request);
            service.Sync(request);
            string legacy = graph.ListEntities("symbol").First(x => x.Name == "implicit operator int").Id;
            string file = Assert.Single(graph.ListEntities("file"), x => x.Name == relative).Id;
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Reviewed fixture", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = legacy, RelationType = "USES", Source = "owner" });
            foreach (var alias in graph.ListEntities("symbol").Where(x => x.Name.StartsWith("conversion local ", StringComparison.Ordinal)))
                Assert.True(graph.DeleteEntity(alias.Id));
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=34 WHERE alias='fixture';";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var observed = new List<string>();
            projector.AfterFileProjectedForTest = observed.Add;
            var restarted = new SemanticIndexV2Service(state, projector);
            var result = Assert.Single(restarted.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            Assert.Equal(new[] { relative }, observed);
            Assert.Contains(graph.ListEntities("symbol"), item => item.Id == legacy);
            Assert.Contains(graph.ListEntities("file"), item => item.Id == file);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, item => item.Id == link.Id);
            var exact = SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
                SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, query, default, relative, filterFile: true);
            Assert.Equal(new SavedRepoSymbol(query, relative, 5), Assert.Single(exact.Symbols));

            observed.Clear();
            restarted.Sync(request);
            Assert.Empty(observed);
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(scratch.FullName, "state", "context-graph.db"));
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(scratch.FullName, "state", "semantic-index-v2.db"));
            scratch.Delete(recursive: true);
        }
    }
}
