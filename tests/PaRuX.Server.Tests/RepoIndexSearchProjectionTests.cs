using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexSearchProjectionTests
{
    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"gitCommitCount":"unknown","gitLastCommitUnix":0,"relativePath":17,"signature":false}""")]
    [InlineData("""{"gitCommitCount":2,"gitLastCommitUnix":[],"signature":[] }""")]
    public void Legacy_optional_metadata_does_not_remove_valid_lexical_results(string metadata)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-query-metadata-");
        try
        {
            var graph = new ContextGraphStore(temp.FullName);
            string root = temp.CreateSubdirectory("Project").FullName;
            string prefix = RepoIndexService.RepoScope(root);
            graph.CreateEntity(new CreateContextEntityRequest
            {
                EntityType = "file", Name = "Marker.cs", Source = prefix + "Marker.cs", MetadataJson = metadata
            });
            graph.CreateEntity(new CreateContextEntityRequest
            {
                EntityType = "symbol", Name = "MarkerRecord", Source = prefix + "Marker.cs", MetadataJson = metadata
            });

            var result = new RepoIndexService(graph).SearchContext(root, "marker");
            Assert.Equal("Marker.cs", Assert.Single(result.RelevantFiles));
            Assert.Equal("MarkerRecord", Assert.Single(result.RelevantSymbols));
        }
        finally
        {
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Repository_keyword_search_finds_exact_non_latin_identifiers_without_embeddings()
    {
        var temp = Directory.CreateTempSubdirectory("parux-unicode-repo-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "測定記録.cs";
            File.WriteAllText(Path.Combine(root, file), "public class 測定記録 { public void 校正() {} }");
            var graph = new ContextGraphStore(Path.Combine(temp.FullName, "db"));
            var index = new RepoIndexService(graph);
            Assert.Equal(2, index.IndexRepository(root).SymbolsIndexed);
            var results = index.SearchContext(root, "測定記録");
            Assert.Equal(file, Assert.Single(results.RelevantFiles));
            Assert.Contains("測定記録", Assert.Single(results.RelevantSymbols));
            Assert.Contains("校正", Assert.Single(index.SearchContext(root, "校正").RelevantSymbols));
            Assert.Empty(index.SearchContext(root, "測定会議").RelevantSymbols);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }

    [Fact]
    public async Task Repository_search_exposes_ranked_indexed_lines_without_relabeling_legacy_rows()
    {
        var temp = Directory.CreateTempSubdirectory("parux-symbol-locations-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string actual = "Actual.cs";
            File.WriteAllText(Path.Combine(root, actual), "public class Fixture\n{\n    public void Marker() {}\n}");
            var graph = new ContextGraphStore(Path.Combine(temp.FullName, "db"));
            var index = new RepoIndexService(graph);
            index.IndexRepository(root);
            string prefix = RepoIndexService.RepoScope(root);
            Add("MarkerAmbiguous", "Ambiguous.cs", """{"relativePath":"Ambiguous.cs","line":2,"line":9}""");
            Add("MarkerOther", "Old.cs", """{"relativePath":"Different.cs","line":2}""");
            Add("MarkerLegacy", "Legacy.cs", """{"relativePath":"Legacy.cs","line":"3"}""");
            Add("MarkerTraversal", "../Snippet.cs", """{"relativePath":"../Snippet.cs","line":3}""");
            Add("MarkerImpossible", "Impossible.cs", """{"relativePath":"Impossible.cs","line":999999999}""");
            // U+E0001 is a supplementary Format character. The legacy row
            // remains listed, but the path must not become a source location.
            const string invisiblePath = "Supp\U000E0001lement.cs";
            Add("MarkerSupplementaryFormat", invisiblePath,
                System.Text.Json.JsonSerializer.Serialize(new { relativePath = invisiblePath, line = 3 }));
            var result = index.SearchContext(root, "marker");
            Assert.Equal(7, result.RelevantSymbols.Count);
            var location = Assert.Single(result.SymbolLocations);
            Assert.Equal(new RepoSymbolLocation(0, actual, 3), location);
            Assert.StartsWith(actual + ": ", result.RelevantSymbols[location.Rank]);
            await File.WriteAllTextAsync(Path.Combine(root, actual), "\n\npublic class Fixture\n{\n    public void Marker() {}\n}");
            index.ReindexFile(root, actual);
            Assert.Equal(5, Assert.Single(index.SearchContext(root, "marker").SymbolLocations).LineNumber);

            // Exercise the existing application context pack without any other source.
            var context = new ContextEngineService(null!, null!, graph, null!, null!, null!, null!, null!, index,
                new VirtualContextLedgerStore(Path.Combine(temp.FullName, "ledger")));
            ContextPackDto pack = await context.BuildAsync(new ContextBuildRequest
            {
                Query = "marker", RepositoryPath = root, IncludeRepository = true,
                IncludeMemory = false, IncludeRag = false, IncludeGraph = false,
                IncludeArtifacts = false, IncludeWeb = false, IncludeConversationHistory = false
            }, CancellationToken.None);
            Assert.Single(pack.Items, row => row.Kind == "repository_symbol"
                && row.Content.Contains("Indexed line 5 in Actual.cs. Verify the live file", StringComparison.Ordinal));
            Assert.DoesNotContain(pack.Items, row => row.Content.Contains("Indexed line 3", StringComparison.Ordinal));

            void Add(string name, string indexedPath, string metadata) => graph.CreateEntity(
                new CreateContextEntityRequest
                {
                    EntityType = "symbol", Name = name, Source = prefix + indexedPath, MetadataJson = metadata
                });
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }

    [Fact]
    public void Slim_rows_match_the_legacy_source_scope_and_order_without_cross_project_results()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-query-projection-");
        try
        {
            var graph = new ContextGraphStore(temp.FullName);
            string root = temp.CreateSubdirectory("Project_One").FullName;
            string prefix = RepoIndexService.RepoScope(root);
            string outside = RepoIndexService.RepoScope(root + "-not-the-same");
            Add("file", "Alpha.cs", prefix + "Alpha.cs", "{\"relativePath\":\"Alpha.cs\"}");
            Add("file", "AlphaTwo.cs", prefix + "AlphaTwo.cs", null);
            Add("symbol", "AlphaMain", prefix + "Alpha.cs", "{\"relativePath\":\"Alpha.cs\",\"signature\":\"class AlphaMain\"}");
            Add("symbol", "AlphaHelper", prefix + "Alpha.cs", null);
            Add("symbol", "AlphaOutside", outside + "Other.cs", null);
            Add("symbol", "AlphaUnscoped", null, null);

            foreach (string type in new[] { "file", "symbol" })
            {
                var oldRows = graph.ListEntitiesBySourcePrefix(type, prefix);
                var projected = graph.ListRepoSearchRows(type, prefix);
                Assert.Equal(2, projected.Count);
                Assert.Equal(oldRows.Select(row => new ContextGraphStore.RepoSearchRow(row.Name, row.MetadataJson, row.Source!)),
                    projected);
            }

            // The matcher receives only in-scope names. It keeps the same match score
            // and exact metadata/source without constructing managed rows for non-matches.
            var seen = new List<string>();
            var matched = graph.ListRepoSearchRows("symbol", prefix, name =>
            {
                seen.Add(name);
                return name == "AlphaMain" ? 2 : 0;
            });
            Assert.Equal(new[] { "AlphaHelper", "AlphaMain" }, seen.Order(StringComparer.Ordinal));
            var selected = Assert.Single(matched);
            Assert.Equal(2, selected.LexicalHits);
            Assert.Equal(prefix + "Alpha.cs", selected.Source);
            Assert.NotNull(selected.MetadataJson);
            Assert.Contains("class AlphaMain", selected.MetadataJson);

            var result = new RepoIndexService(graph).SearchContext(root, "alpha");
            Assert.Contains("Alpha.cs: class AlphaMain", result.RelevantSymbols);
            Assert.Contains("AlphaHelper", result.RelevantSymbols);
            Assert.DoesNotContain(result.RelevantSymbols, symbol => symbol.Contains("Outside", StringComparison.Ordinal));
            Assert.DoesNotContain(result.RelevantSymbols, symbol => symbol.Contains("Unscoped", StringComparison.Ordinal));

            void Add(string type, string name, string? source, string? metadata)
                => graph.CreateEntity(new CreateContextEntityRequest
                {
                    EntityType = type, Name = name, Source = source, MetadataJson = metadata
                });
        }
        finally
        {
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
