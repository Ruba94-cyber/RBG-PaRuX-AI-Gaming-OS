using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexBenchmarkParityTests
{
    [Fact]
    public void Actual_six_language_indexes_converge_and_exact_parity_detects_same_count_corruption()
    {
        var temp = Directory.CreateTempSubdirectory("parux-semantic-parity-");
        string repo = temp.CreateSubdirectory("repo").FullName;
        string warm = temp.CreateSubdirectory("incremental").FullName;
        string cold = temp.CreateSubdirectory("fresh").FullName;
        try
        {
            void Write(string path, string content, DateTime stamp)
            {
                string disk = Path.Combine(repo, path);
                Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
                File.WriteAllText(disk, content);
                File.SetLastWriteTimeUtc(disk, stamp);
            }

            var originals = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src/item.cs"] = "namespace Fixture;\nclass CsBefore { }\n",
                ["src/item.java"] = "package fixture;\nclass JavaBefore { }\n",
                ["src/item.go"] = "package fixture\n\ntype GoBefore struct{}\n",
                ["py/item.py"] = "from .older import PyOlder\nclass PyBefore:\n    pass\n",
                ["ts/item.ts"] = "import { TsOlder } from './older';\nexport class TsBefore {}\n",
                ["js/item.js"] = "import { JsOlder } from './older';\nexport class JsBefore {}\n",
                ["py/older.py"] = "class PyOlder:\n    pass\n",
                ["py/newer.py"] = "class PyNewer:\n    pass\n",
                ["ts/older.ts"] = "export class TsOlder {}\n",
                ["ts/newer.ts"] = "export class TsNewer {}\n",
                ["js/older.js"] = "export class JsOlder {}\n",
                ["js/newer.js"] = "export class JsNewer {}\n",
                ["src/remove.cs"] = "namespace Fixture;\nclass RemovedEntry { }\n"
            };
            foreach (var (path, code) in originals)
                Write(path, code, SemanticIndexBenchmarkChurn.InitialWriteUtc);

            SemanticIndexV2Service Service(string state)
            {
                var service = new SemanticIndexV2Service(state, new RepoIndexService(new ContextGraphStore(state)))
                {
                    TypeScriptSourceForTests = _ => null,
                    PythonSourceForTests = _ => null
                };
                service.Register(new() { Alias = "bench", RepositoryRoot = repo });
                return service;
            }
            SemanticRepositorySyncResult Sync(SemanticIndexV2Service service) =>
                service.Sync(new() { Aliases = ["bench"] }).Repositories.Single();
            SemanticIndexSearchResponse Search(SemanticIndexV2Service service, string query) =>
                service.Search(new() { Query = query, Aliases = ["bench"], MaxFiles = 5, MaxSymbols = 5 });

            var incremental = Service(warm);
            Assert.True(Sync(incremental).FullRebuild);
            foreach (var (path, code) in originals.Where(row => Path.GetFileNameWithoutExtension(row.Key) == "item"))
            {
                string updated = code.Replace("Before", "AfterX", StringComparison.Ordinal)
                    .Replace("older", "newer", StringComparison.Ordinal)
                    .Replace("Older", "Newer", StringComparison.Ordinal);
                Assert.Equal(code.Length, updated.Length);
                Write(path, updated, SemanticIndexBenchmarkChurn.EditedWriteUtc);
            }
            File.Delete(Path.Combine(repo, "src/remove.cs"));
            Write("src/add.cs", "namespace Fixture;\nclass AddedEntry { }\n", SemanticIndexBenchmarkChurn.EditedWriteUtc);
            var revised = Sync(incremental);
            Assert.False(revised.FullRebuild);
            Assert.Equal(6, revised.ChangedFiles);
            Assert.Equal(1, revised.AddedFiles);
            Assert.Equal(1, revised.RemovedFiles);
            Assert.Equal(0, Sync(incremental).ChangedFiles);

            var fresh = Service(cold);
            Assert.True(Sync(fresh).FullRebuild);
            var parity = SemanticIndexBenchmarkParity.Verify(warm, cold, originals.Count);
            Assert.Equal(originals.Count, parity.ManifestFiles);
            Assert.Equal(originals.Count, parity.TopologyInputs);
            Assert.True(parity.Relations >= originals.Count);

            foreach (var (query, file) in new (string, string)[]
            {
                ("CsAfterX", "src/item.cs"), ("JavaAfterX", "src/item.java"), ("GoAfterX", "src/item.go"),
                ("PyAfterX", "py/item.py"), ("TsAfterX", "ts/item.ts"), ("JsAfterX", "js/item.js"),
                ("AddedEntry", "src/add.cs")
            })
            {
                var hit = Search(incremental, query);
                Assert.True(SemanticIndexBenchmarkRetrieval.Score(hit, "bench", file, query, 5).AtK);
                Assert.True(SemanticIndexBenchmarkParity.MatchesSearch(hit, Search(fresh, query)));
            }
            foreach (var (retired, file) in new (string, string)[] { ("RemovedEntry", "src/remove.cs"), ("TsBefore", "ts/item.ts") })
            {
                var response = Search(incremental, retired);
                Assert.False(SemanticIndexBenchmarkRetrieval.Score(response, "bench", file, retired, 5).AtK);
                Assert.True(SemanticIndexBenchmarkParity.MatchesSearch(response, Search(fresh, retired)));
            }

            // Counts stay equal: an arbitrary real dependency is repointed to
            // another real file. Comparing counts or declaration rows alone
            // cannot detect this broken graph result.
            var store = new ContextGraphStore(cold);
            string scope = RepoIndexService.RepoScope(repo);
            var from = Assert.Single(store.ListEntitiesBySource("file", scope + "ts/item.ts"));
            var old = Assert.Single(store.ListEntitiesBySource("file", scope + "ts/older.ts"));
            var expected = Assert.Single(store.ListEntitiesBySource("file", scope + "ts/newer.ts"));
            Assert.Contains(store.GetNeighborhood(from.Id)!.OutgoingRelations, relation =>
                relation.RelationType == "DEPENDS_ON" && relation.ToEntityId == expected.Id);
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(cold, "context-graph.db"), Pooling = false
            }.ToString()))
            {
                sql.Open();
                using var change = sql.CreateCommand();
                change.CommandText = "UPDATE context_relations SET to_entity_id=$old WHERE from_entity_id=$from AND relation_type='DEPENDS_ON' AND to_entity_id=$new;";
                change.Parameters.AddWithValue("$old", old.Id);
                change.Parameters.AddWithValue("$from", from.Id);
                change.Parameters.AddWithValue("$new", expected.Id);
                Assert.Equal(1, change.ExecuteNonQuery());
                var refusal = Assert.Throws<InvalidDataException>(() => SemanticIndexBenchmarkParity.Verify(warm, cold, originals.Count));
                Assert.Contains("dependency graph", refusal.Message, StringComparison.Ordinal);

                change.CommandText = "UPDATE context_relations SET to_entity_id=$new WHERE from_entity_id=$from AND relation_type='DEPENDS_ON' AND to_entity_id=$old;";
                Assert.Equal(1, change.ExecuteNonQuery());
                Assert.Equal(parity, SemanticIndexBenchmarkParity.Verify(warm, cold, originals.Count));

                change.Parameters.Clear();
                change.CommandText = """
                    UPDATE context_entities SET metadata_json=json_set(metadata_json, '$.line', 99)
                    WHERE entity_type='symbol' AND name='TsAfterX';
                    """;
                Assert.Equal(1, change.ExecuteNonQuery());
                refusal = Assert.Throws<InvalidDataException>(() => SemanticIndexBenchmarkParity.Verify(warm, cold, originals.Count));
                Assert.Contains("declaration projection", refusal.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            foreach (var state in new[] { warm, cold })
                foreach (var name in new[] { "context-graph.db", "semantic-index-v2.db" })
                    SqlitePoolIsolation.ClearDatabasePools(Path.Combine(state, name));
            temp.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("identical")]
    [InlineData("other-file")]
    [InlineData("other-rank")]
    [InlineData("other-line")]
    [InlineData("duplicate")]
    public void Search_parity_compares_rank_and_exact_position_not_only_hits(string fault)
    {
        var first = new SemanticIndexSearchResponse
        {
            RepositoriesSearched = ["bench"], RelevantFiles = ["bench:src/one.cs", "bench:src/two.cs"],
            RelevantSymbols = ["bench:src/one.cs: A", "bench:src/two.cs: ABC"],
            SymbolLocations = [new(0, "bench", "src/one.cs", 5), new(1, "bench", "src/two.cs", 8)]
        };
        var other = new SemanticIndexSearchResponse
        {
            RepositoriesSearched = [.. first.RepositoriesSearched], RelevantFiles = [.. first.RelevantFiles],
            RelevantSymbols = [.. first.RelevantSymbols], SymbolLocations = [.. first.SymbolLocations]
        };
        switch (fault)
        {
            case "other-file": other.RelevantFiles.Reverse(); break;
            case "other-rank": other.RelevantSymbols.Reverse(); break;
            case "other-line": other.SymbolLocations[1] = other.SymbolLocations[1] with { LineNumber = 9 }; break;
            case "duplicate": other.SymbolLocations.Add(other.SymbolLocations[1]); break;
        }
        Assert.Equal(fault == "identical", SemanticIndexBenchmarkParity.MatchesSearch(first, other));
    }
}
