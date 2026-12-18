using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagStoreDetachedSourceTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Removing_or_rebinding_a_source_during_embedding_prevents_late_index_writes(
        bool managed, bool rebind, bool restoreIdenticalRegistration)
    {
        var temp = Directory.CreateTempSubdirectory("rag-detached-fixture-");
        try
        {
            using var paths = LocalAiPaths.UseRootForTests(temp.CreateSubdirectory("localai").FullName);
            using var state = LocalAiPaths.UseStateDirForTests(temp.CreateSubdirectory("localai-state").FullName);
            string folder = temp.CreateSubdirectory("old-documents").FullName;
            string replacement = restoreIdenticalRegistration
                ? folder : temp.CreateSubdirectory("new-documents").FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "old.txt"), "Old fixture orchard document.");
            if (!restoreIdenticalRegistration)
                await File.WriteAllTextAsync(Path.Combine(replacement, "new.txt"), "New fixture blueberry document.");
            using var embedding = new EmbeddingService(Path.Combine(temp.FullName, "empty-embedding"));
            using var reranker = new RerankerService(Path.Combine(temp.FullName, "empty-reranker"));
            var fake = new InertRagEmbedding();
            var rag = new RagStore(fake, null, temp.CreateSubdirectory("db").FullName);
            var original = rag.AddSource(folder);
            var models = new ModelDownloadService(stateDirectory: temp.CreateSubdirectory("model-state").FullName);
            await using var resolver = new ManagedRetrievalProviderResolver(embedding, reranker, models,
                new LocalAiProcessManager(), new RetrievalProviderPromotionStore(Path.Combine(temp.FullName, "promotion.json")));
            if (managed) rag.ConfigureManagedProviderResolver(resolver);
            int calls = 0;
            fake.OnBatch = () =>
            {
                calls++;
                if (rebind)
                    rag.ReplaceSources([new RagSourceDto { Id = original.Id, FolderPath = replacement, Enabled = true,
                        AddedUtc = original.AddedUtc }]);
                else rag.RemoveSource(original.Id);
            };
            var outcome = await Record.ExceptionAsync(() => rag.IndexSourceAsync(original.Id, folder, null, default));
            Assert.Equal(1, calls);
            Assert.Equal((0, 0), rag.GetStats());
            var error = Assert.IsType<InvalidOperationException>(outcome);
            Assert.Contains("removed or changed", error.Message);
            Assert.DoesNotContain(folder, error.Message);
            Assert.Empty(rag.Retrieve("orchard", 4));
            if (rebind)
            {
                fake.OnBatch = null;
                Assert.Equal(replacement, Assert.Single(rag.ListSources()).FolderPath);
                if (restoreIdenticalRegistration)
                    await File.WriteAllTextAsync(Path.Combine(replacement, "old.txt"), "Current fixture blueberry document.");
                Assert.Equal((1, 1), await rag.IndexSourceAsync(original.Id, replacement, null, default));
                Assert.Equal((1, 1), rag.GetStats());
                Assert.Empty(rag.Retrieve("orchard", 4));
                Assert.Single(rag.Retrieve("blueberry", 4));
            }
            else Assert.Empty(rag.ListSources());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            temp.Delete(recursive: true);
        }
    }

    private sealed class InertRagEmbedding : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", "fixture", "fixture", 2);
        public bool IsAvailable => true;
        public float RelevanceThreshold => 1;
        internal Action? OnBatch { get; set; }
        public float[]? TryEmbed(string text) => null;
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            OnBatch?.Invoke();
            return texts.Select(_ => (float[]?)null).ToArray();
        }
    }
}
