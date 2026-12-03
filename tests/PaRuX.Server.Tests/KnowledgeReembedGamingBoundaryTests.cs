using System.Collections;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeReembedGamingBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-reembed-gaming-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_reembed_keeps_the_committed_batch_but_can_resume_after_Gaming(bool duringTransaction)
    {
        using Rig rig = await CreateRigAsync();
        int batchSize = rig.Service.BuildOptions().EmbedBatchSize;
        Assert.True(rig.InitialMissing > batchSize);
        if (duringTransaction)
            rig.Provider.OnVectorRead = (batch, row) => { if (batch == 2 && row == 1) rig.Gaming = true; };
        else
            rig.Provider.OnBatch = batch => { if (batch == 2) rig.Gaming = true; };

        Assert.True(rig.Service.StartReembed(out _));
        await Settle(rig.Service);
        Assert.Equal("deferred", rig.Service.ReembedStatus.State);
        Assert.Equal("gaming_active", rig.Service.ReembedStatus.Error);
        Assert.Equal(2, rig.Provider.Calls);
        Assert.Equal(batchSize, rig.Service.ReembedStatus.Processed);
        Assert.Equal(batchSize, rig.Service.ReembedStatus.Updated);
        Assert.Equal(0, rig.Service.ReembedStatus.Failed);
        Assert.Equal(batchSize, rig.Index.EmbeddingState().Current);
        Assert.Equal(rig.InitialMissing - batchSize, rig.Index.EmbeddingState().Missing);

        Assert.False(rig.Service.StartReembed(out string? refusal));
        Assert.Equal("gaming_active", refusal);
        rig.Gaming = false;
        rig.Provider.OnBatch = null;
        rig.Provider.OnVectorRead = null;
        Assert.True(rig.Service.StartReembed(out _));
        await Settle(rig.Service);
        Assert.Equal("done", rig.Service.ReembedStatus.State);
        Assert.Equal(0, rig.Index.EmbeddingState().Missing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Auto_repair_does_not_publish_or_charge_attempt_when_Gaming_starts_in_provider(bool returnsVectors)
    {
        using Rig rig = await CreateRigAsync();
        rig.Provider.Healthy = returnsVectors;
        rig.Provider.OnBatch = _ => rig.Gaming = true;

        Assert.True(rig.Service.TryAutoRecoverTick());
        await Settle(rig.Service);
        Assert.Equal("deferred", rig.Service.RecoveryStatus.State);
        Assert.Equal("gaming", rig.Service.RecoveryStatus.Reason);
        Assert.Equal(0, rig.Service.RecoveryStatus.Attempts);
        Assert.Equal(0, rig.Service.ReembedStatus.Processed);
        Assert.Equal(0, rig.Service.ReembedStatus.Failed);
        Assert.Equal(rig.InitialMissing, rig.Index.EmbeddingState().Missing);

        rig.Gaming = false;
        rig.Provider.OnBatch = null;
        rig.Provider.Healthy = true;
        Assert.True(rig.Service.TryAutoRecoverTick());
        await Settle(rig.Service);
        Assert.Equal("idle", rig.Service.RecoveryStatus.State);
        Assert.Equal(0, rig.Index.EmbeddingState().Missing);
    }

    [Fact]
    public async Task Explicit_Stop_still_wins_when_provider_also_observes_Gaming()
    {
        using Rig rig = await CreateRigAsync();
        rig.Provider.OnBatch = _ =>
        {
            rig.Gaming = true;
            Assert.True(rig.Service.CancelReembed());
        };

        Assert.True(rig.Service.TryAutoRecoverTick());
        await Settle(rig.Service);
        Assert.Equal("cancelled", rig.Service.ReembedStatus.State);
        Assert.Equal("cancelled", rig.Service.RecoveryStatus.State);
        Assert.Equal(rig.InitialMissing, rig.Index.EmbeddingState().Missing);

        rig.Gaming = false;
        Assert.False(rig.Service.TryAutoRecoverTick());
    }

    private static async Task Settle(KnowledgeJobService service)
    {
        await service.WaitForReembedAsync(TimeSpan.FromSeconds(20));
        Assert.False(service.ReembedRunning);
    }

    private async Task<Rig> CreateRigAsync()
    {
        string docs = Path.Combine(_root, "docs");
        Directory.CreateDirectory(docs);
        var provider = new FixtureEmbedder();
        var settings = new KnowledgeSettingsStore(Path.Combine(_root, "settings.json"));
        var index = new KnowledgeIndex(Path.Combine(_root, "index.db"),
            new KnowledgeIndexOptions { ThrottleMilliseconds = 0 }, provider);
        var service = new KnowledgeJobService(
            new RagStore(new EmbeddingService(Path.Combine(_root, "vectors")), Path.Combine(_root, "rag")),
            settings, index: index, ocr: new UnavailableOcrEngine("fixture"), embedder: provider)
        {
            CorporateActive = () => false,
            RamSnapshot = () => SystemRamSnapshot.TryCreate(16UL << 30, 8UL << 30),
            RecoveryBatchPause = TimeSpan.Zero,
            RecoveryPressureWaits = 0
        };
        for (int i = 0; i <= 2 * service.BuildOptions().EmbedBatchSize; i++)
            File.WriteAllText(Path.Combine(docs, $"notes-{i}.txt"), $"Coolant pump inspection procedure and service note {i}.");

        await index.IndexFolderAsync("fixture", docs, null, null, CancellationToken.None);
        provider.Calls = 0;
        provider.Healthy = true;
        var rig = new Rig(service, index, provider, index.EmbeddingState().Missing);
        service.GamingActive = () => rig.Gaming;
        return rig;
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "index.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "rag", "rag.db"));
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed record Rig(KnowledgeJobService Service, KnowledgeIndex Index, FixtureEmbedder Provider, int InitialMissing) : IDisposable
    {
        public volatile bool Gaming;
        public void Dispose() => Service.Dispose();
    }

    private sealed class FixtureEmbedder : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", "fixture", "1", 3, "none");
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.05f;
        public int Calls { get; set; }
        public bool Healthy { get; set; }
        public Action<int>? OnBatch { get; set; }
        public Action<int, int>? OnVectorRead { get; set; }
        public float[]? TryEmbed(string text) => Healthy ? [1f, 0f, 0f] : null;
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            int batch = ++Calls;
            OnBatch?.Invoke(batch);
            float[]?[] vectors = texts.Select(TryEmbed).ToArray();
            return OnVectorRead is { } onRead
                ? new TransactionVectors(vectors, row => onRead(batch, row))
                : vectors;
        }
    }

    private sealed class TransactionVectors(float[]?[] vectors, Action<int> onRead) : IReadOnlyList<float[]?>
    {
        public int Count => vectors.Length;
        public float[]? this[int index] { get { onRead(index); return vectors[index]; } }
        public IEnumerator<float[]?> GetEnumerator() => ((IEnumerable<float[]?>)vectors).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
