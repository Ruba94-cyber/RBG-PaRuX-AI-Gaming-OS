using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagStoreSourceChecksumTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Edit_during_embedding_keeps_prior_searchable_text_until_a_stable_retry(bool managed)
    {
        var temp = Directory.CreateTempSubdirectory("rag-source-checksum-");
        try
        {
            using var paths = LocalAiPaths.UseRootForTests(temp.CreateSubdirectory("localai").FullName);
            using var state = LocalAiPaths.UseStateDirForTests(temp.CreateSubdirectory("localai-state").FullName);
            var directory = temp.CreateSubdirectory("documents");
            string file = Path.Combine(directory.FullName, "fixture.txt");
            await File.WriteAllTextAsync(file, "previous orchard text");
            using var embedding = new EmbeddingService(Path.Combine(temp.FullName, "empty-embedding"));
            using var reranker = new RerankerService(Path.Combine(temp.FullName, "empty-reranker"));
            var fake = new InertRagEmbedding();
            var rag = new RagStore(fake, null, temp.CreateSubdirectory("db").FullName);
            var source = rag.AddSource(directory.FullName);
            var models = new ModelDownloadService(stateDirectory: temp.CreateSubdirectory("model-state").FullName);
            await using var resolver = new ManagedRetrievalProviderResolver(embedding, reranker, models,
                new LocalAiProcessManager(), new RetrievalProviderPromotionStore(Path.Combine(temp.FullName, "promotion.json")));
            if (managed) rag.ConfigureManagedProviderResolver(resolver);
            Assert.Equal(1, (await rag.IndexSourceAsync(source.Id, directory.FullName, null, default)).documents);

            const string interim = "interim nectarine text";
            const string final = "current blueberry text";
            Assert.Equal(interim.Length, final.Length);
            await File.WriteAllTextAsync(file, interim);
            DateTime stamp = File.GetLastWriteTimeUtc(file);
            int edits = 0;
            fake.OnBatch = texts =>
            {
                Assert.Contains(interim, texts);
                File.WriteAllText(file, final);
                File.SetLastWriteTimeUtc(file, stamp);
                edits++;
            };
            string unreadableInput = Path.Combine(directory.FullName, "invalid-fixture.docx");
            await File.WriteAllTextAsync(unreadableInput, "Synthetic invalid word document.");
            string disappearingInput = Path.Combine(directory.FullName, "checksum-fixture.txt");
            await File.WriteAllTextAsync(disappearingInput, "Synthetic disappearing input.");
            var disappearOnRead = new InlineProgress(message =>
            {
                if (message.EndsWith("checksum-fixture.txt", StringComparison.Ordinal)) File.Delete(disappearingInput);
            });
            RagReindexReportDto partial = await rag.IndexSourceWithReportAsync(source.Id, directory.FullName, disappearOnRead, default);
            Assert.Equal(1, partial.DocumentCount);
            Assert.Equal(1, partial.ChunkCount);
            Assert.Equal(3, partial.DeferredDocumentCount);
            fake.OnBatch = null;
            Assert.Equal(1, edits);
            Assert.Equal(final, await File.ReadAllTextAsync(file));
            Assert.Contains(rag.Retrieve("orchard", 4), match => match.Content == "previous orchard text");
            Assert.Empty(rag.Retrieve("nectarine", 4));

            File.Delete(unreadableInput);
            RagReindexReportDto retried = await rag.IndexSourceWithReportAsync(source.Id, directory.FullName, null, default);
            Assert.Equal(1, retried.DocumentCount);
            Assert.Equal(1, retried.ChunkCount);
            Assert.Equal(0, retried.DeferredDocumentCount);
            Assert.Contains(rag.Retrieve("blueberry", 4), match => match.Content == final);
            Assert.Empty(rag.Retrieve("orchard", 4));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            temp.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 0)]
    [InlineData(false, 3)]
    public void Reindex_response_distinguishes_old_core_corporate_and_explicit_deferred_counts(bool corporate, int? deferred)
    {
        var payload = new Dictionary<string, object> { ["documentCount"] = 4, ["chunkCount"] = 9 };
        if (corporate) payload.Add("backgroundIndexing", true);
        if (deferred.HasValue) payload.Add("deferredDocumentCount", deferred.Value);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var report = System.Text.Json.JsonSerializer.Deserialize<RagReindexReportDto>(
            System.Text.Json.JsonSerializer.Serialize(payload, options), options)!;
        Assert.Equal(4, report.DocumentCount);
        Assert.Equal(9, report.ChunkCount);
        Assert.Equal(corporate, report.BackgroundIndexing);
        Assert.Equal(deferred, report.DeferredDocumentCount);
    }

    private sealed class InlineProgress(Action<string> onProgress) : IProgress<string>
    {
        public void Report(string value) => onProgress(value);
    }

    private sealed class InertRagEmbedding : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", "fixture", "fixture", 2);
        public bool IsAvailable => true;
        public float RelevanceThreshold => 1;
        public Action<IReadOnlyList<string>>? OnBatch { get; set; }
        public float[]? TryEmbed(string text) => null;
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            OnBatch?.Invoke(texts);
            return new float[]?[texts.Count];
        }
    }
}
