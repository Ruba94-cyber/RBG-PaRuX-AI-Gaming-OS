using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagKeywordStopWiringTests
{
    [Fact]
    public void Keyword_retrieval_returns_before_loading_when_nothing_can_match()
    {
        string core = Between(Read("RagStore.cs"), "private List<RagChunkMatch> RetrieveCore(",
            "private float[]? SafeQueryEmbedding(");
        ContainsInOrder(core, "if (queryWords.Length == 0) return new List<RagChunkMatch>();",
            "rows = LoadEnabledRows(includeEmbeddings: false, cancellationToken);",
            "new Bm25Scorer(queryWords, contents, cancellationToken)");
    }

    [Fact]
    public void Shared_corpus_reader_checks_the_exact_token_on_both_sides_of_each_read()
    {
        string load = Between(Read("RagStore.cs"), "private List<Row> LoadEnabledRows(bool",
            "private List<Row> LoadEnabledRowsByIds(");
        const string stop = "cancellationToken.ThrowIfCancellationRequested();";
        ContainsInOrder(load, stop, "lock (Gate)", stop, "using SqliteConnection connection",
            "while (true)", stop, "bool hasRow = reader.Read();", stop, "if (!hasRow) break;", "rows.Add(");
        Assert.Contains("CancellationToken cancellationToken = default", load);
    }

    [Fact]
    public void Managed_baseline_fallback_keeps_the_callers_token()
    {
        string fallback = Between(Read("RagStore.ManagedProviders.cs"), "List<RagChunkMatch> RetrieveBaseline()",
            "internal static async Task<List<RagChunkMatch>> ApplyResolvedRerankerAsync(");
        Assert.Contains("RetrieveCore(queryText, maxResults, keywordOnly: false, cancellationToken)", fallback);
    }

    private static string Read(string name)
    {
        string path = Path.Combine("src", "PaRuX.Server", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }

    private static string Between(string text, string first, string last)
    {
        int start = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = text.IndexOf(last, start, StringComparison.Ordinal);
        Assert.True(end > start);
        return text[start..end];
    }

    private static void ContainsInOrder(string text, params string[] portions)
    {
        int position = 0;
        foreach (string portion in portions)
        {
            int found = text.IndexOf(portion, position, StringComparison.Ordinal);
            Assert.True(found >= 0, $"Expected source segment after prior matches: {portion}");
            position = found + portion.Length;
        }
    }
}
