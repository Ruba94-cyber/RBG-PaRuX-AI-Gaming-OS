using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexLexicalMatchesTests
{
    [Theory]
    [InlineData("OpenFile OpenFile open", "open file", 2)]
    [InlineData("OpenFile OpenFile open", "open file unused", 2)]
    [InlineData("GridPanel grid panel cache", "grid panel cache unused", 3)]
    [InlineData("GridPanel grid panel cache status cache status", "grid panel cache status missing", 4)]
    [InlineData("GridPanel grid panel cache status status marker marker", "grid panel cache status marker", 5)]
    [InlineData("ParseURL_v2-ParseUrlV2", "parse url v2", 3)]
    [InlineData("HTTPError404", "http error404", 0)]
    [InlineData("résumé.md", "résumé", 2)]
    [InlineData("測定記録.cs", "測定記録", 1)]
    [InlineData("測.cs", "測", 1)]
    [InlineData("𝒜.cs", "𝒜", 1)]
    [InlineData("GridPanel", "grid panel", 2)]
    [InlineData("10Value value VALUE", "10 value", 2)]
    [InlineData("the/an/For/with", "the and for", 0)]
    [InlineData("NOT_FOUND/changed", "open view", 0)]
    public void Streamed_overlap_counts_only_distinct_legacy_tokens(string name, string query, int expected)
        => Assert.Equal(expected, RepoIndexService.CountLexicalMatches(name, RepoIndexService.Tokenize(query)));

    [Fact]
    public void Streamed_overlap_has_exact_parity_across_code_symbols_file_paths_and_random_tokens()
    {
        string[] words = ["alphaBeta", "alpha", "beta", "ParseXML", "GridPanel", "Écho", "ñandú", "hp2Mode",
            "the", "a", "γ", "Go", "中文", "cSharp", "requestTimeout2", "?.", "\\", "file-test"];
        string[] separators = ["", "_", ".", "-", "::", "\n", " ", "é", "♟", "/", "[", "]", "\0"];
        var random = new Random(104_920);
        for (int i = 0; i < 10_000; i++)
        {
            string candidate = string.Concat(Enumerable.Range(0, random.Next(1, 15))
                .Select(_ => words[random.Next(words.Length)] + separators[random.Next(separators.Length)]));
            string query = string.Concat(Enumerable.Range(0, random.Next(1, 10))
                .Select(_ => words[random.Next(words.Length)] + separators[random.Next(separators.Length)]));
            HashSet<string> goal = RepoIndexService.Tokenize(query);
            var expected = RepoIndexService.Tokenize(candidate);
            Assert.Equal(goal.Count(expected.Contains), RepoIndexService.CountLexicalMatches(candidate, goal));
        }
    }
}
