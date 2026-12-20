using Microsoft.Data.Sqlite;
using PaRuX.Server;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeSemanticSelectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pa-sem-sem-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("embedding switch and return")]
    [InlineData("replacement with same identity")]
    [InlineData("hydration switch and return")]
    public async Task Semantic_search_never_returns_a_retired_provider_selection(string scenario)
    {
        string docs = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        await File.WriteAllTextAsync(Path.Combine(docs, "fixture.txt"), "Coolant pump synthetic fixture.");
        var original = new FixtureEmbedder();
        FixtureEmbedder current = original;
        object stamp = new();
        var switchable = new SwitchableEmbedder(() => current, () => false, () => stamp);
        Action? beforeHydration = null;
        using var index = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"), embedder: switchable)
        {
            BeforeExactSemanticHydrationForTests = () => beforeHydration?.Invoke()
        };
        await index.IndexFolderAsync("fixture", docs, null, null, default);
        const string question = "coolant pump";
        Assert.Single(index.Search(question, KnowledgeSearchMode.Semantic, topK: 1));

        void SwitchAndReturn()
        {
            current = new FixtureEmbedder();
            stamp = new();
            current = original;
            stamp = new();
        }
        if (scenario == "embedding switch and return") original.BeforeQuery = SwitchAndReturn;
        if (scenario == "replacement with same identity") original.BeforeQuery = () => current = new FixtureEmbedder();
        if (scenario == "hydration switch and return") beforeHydration = SwitchAndReturn;

        var hits = index.Search(question, KnowledgeSearchMode.Semantic, topK: 1);
        if (scenario == "stable") Assert.Single(hits);
        else Assert.Empty(hits);
        Assert.Single(index.Search(question, KnowledgeSearchMode.Lexical, topK: 1));
    }

    private sealed class FixtureEmbedder : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", "semantic", "1", 2);
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.1f;
        internal Action? BeforeQuery { get; set; }
        public float[] TryEmbed(string text)
        {
            BeforeQuery?.Invoke();
            return [1f, 0f];
        }
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
            texts.Select(_ => (float[]?)new[] { 1f, 0f }).ToArray();
    }
}
