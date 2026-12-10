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
            try { temp.Delete(recursive: true); }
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
        finally { temp.Delete(true); }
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
            try { temp.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
