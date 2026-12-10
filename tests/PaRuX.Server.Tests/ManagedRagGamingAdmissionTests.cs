using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedRagGamingAdmissionTests
{
    private static readonly RetrievalEmbeddingIdentity Identity =
        new("fixture", "fixture", "fixture", 2);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gaming_before_an_empty_scan_or_during_a_file_keeps_the_previous_searchable_document(bool beforeScan)
    {
        var temp = Directory.CreateTempSubdirectory("rag-gaming-admission-");
        try
        {
            using var paths = LocalAiPaths.UseRootForTests(temp.CreateSubdirectory("localai").FullName);
            using var state = LocalAiPaths.UseStateDirForTests(temp.CreateSubdirectory("localai-state").FullName);
            string folder = temp.CreateSubdirectory("documents").FullName;
            string file = Path.Combine(folder, "fixture.txt");
            File.WriteAllText(file, "A searchable synthetic fixture remains available.");
            using var embedding = new EmbeddingService(Path.Combine(temp.FullName, "empty-embedding"));
            using var reranker = new RerankerService(Path.Combine(temp.FullName, "empty-reranker"));
            var rag = new RagStore(embedding, temp.CreateSubdirectory("db").FullName);
            var source = rag.AddSource(folder);
            Assert.Equal(1, (await rag.IndexSourceAsync(source.Id, folder, null, default)).documents);

            Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.GameMarkerFile)!);
            void EnterGaming() => File.WriteAllText(LocalAiPaths.GameMarkerFile, "{}");
            if (beforeScan)
            {
                File.Delete(file);
                EnterGaming();
            }
            else File.WriteAllText(file, "This replacement must not become searchable.");
            var models = new ModelDownloadService(stateDirectory: temp.CreateSubdirectory("model-state").FullName);
            await using var resolver = new ManagedRetrievalProviderResolver(embedding, reranker, models,
                new LocalAiProcessManager(), new RetrievalProviderPromotionStore(Path.Combine(temp.FullName, "promotion.json")));
            rag.ConfigureManagedProviderResolver(resolver);

            IProgress<string>? onProgress = beforeScan ? null : new InlineProgress(EnterGaming);
            await Assert.ThrowsAsync<UnavailableDuringGamingException>(() =>
                rag.IndexSourceAsync(source.Id, folder, onProgress, default));
            Assert.Equal(1, rag.GetStats(source.Id).documents);
            Assert.Contains(rag.Retrieve("synthetic fixture", 4), match =>
                match.Content.Contains("A searchable synthetic fixture", StringComparison.Ordinal));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            temp.Delete(recursive: true);
        }
    }

    private sealed class InlineProgress(Action onReport) : IProgress<string>
    {
        public void Report(string value) => onReport();
    }

    [Fact]
    public async Task Gaming_at_admission_avoids_dispatch()
    {
        var provider = new ResolvedRetrievalEmbeddingProvider(Identity, 0, true, false,
            (_, _) => throw new InvalidOperationException("Gaming must not admit embedding work."));
        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() =>
            RagStore.EmbedResolvedBatchAsync(provider, ["chunk"], default, gamingActive: () => true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gaming_during_inference_refuses_late_vectors_and_does_not_dispatch_next_batch(bool providerFails)
    {
        bool gaming = false;
        int calls = 0;
        var provider = new ResolvedRetrievalEmbeddingProvider(Identity, 0, true, false, (texts, _) =>
        {
            calls++;
            gaming = true;
            if (providerFails) throw new InvalidOperationException("Inert provider failure.");
            return Task.FromResult<IReadOnlyList<float[]?>>(texts.Select(_ => (float[]?)new[] { 1f, 0f }).ToArray());
        });
        var chunks = Enumerable.Repeat("chunk", 129).ToArray();
        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() =>
            RagStore.EmbedResolvedBatchAsync(provider, chunks, default, gamingActive: () => gaming));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Idle_batch_keeps_its_exact_vector()
    {
        float[] vector = [1f, 0f];
        var provider = new ResolvedRetrievalEmbeddingProvider(Identity, 0, true, false,
            (_, _) => Task.FromResult<IReadOnlyList<float[]?>>(new float[]?[] { vector }));
        var result = await RagStore.EmbedResolvedBatchAsync(provider, ["chunk"], default, gamingActive: () => false);
        Assert.Same(vector, Assert.Single(result));
    }
}
