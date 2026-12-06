using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeIndexGamingPauseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-index-gaming-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Gaming_at_start_prevents_enumeration_and_personal_pause_survives_Gaming_exit()
    {
        using Rig rig = CreateRig();
        rig.Gaming = true;
        Assert.True(rig.Service.Start(rig.SourceId));

        KnowledgeJobStatus paused = await WaitForPauseOrTerminal(rig);
        Assert.Equal("paused", paused.State);
        Assert.Equal(0, paused.Progress!.FilesSeen);
        Assert.Equal(0, rig.Index.Stats(rig.SourceId).files);

        // A file created after a pre-enumeration pause must be included in this same scan.
        File.WriteAllText(Path.Combine(rig.Documents, "late.txt"), "Thermostat notes added during Gaming.");
        Assert.True(rig.Service.Pause(rig.SourceId));
        rig.Gaming = false;
        await Task.Delay(300);
        Assert.Equal("paused", rig.Service.Status(rig.SourceId)?.State);
        Assert.Equal(0, rig.Index.Stats(rig.SourceId).files);

        Assert.True(rig.Service.Resume(rig.SourceId));
        Assert.Equal("done", (await WaitForState(rig, "done")).State);
        Assert.Equal(3, rig.Index.Stats(rig.SourceId).files);
    }

    [Fact]
    public async Task Gaming_during_one_indexed_document_blocks_next_file_until_Stop()
    {
        using Rig rig = CreateRig();
        rig.Provider.OnFirstBatch = () => rig.Gaming = true;
        Assert.True(rig.Service.Start(rig.SourceId));

        KnowledgeJobStatus paused = await WaitForPauseOrTerminal(rig);
        Assert.Equal("paused", paused.State);
        Assert.Equal(1, rig.Index.Stats(rig.SourceId).files);

        // Resume only clears the person's pause; it must not override Gaming.
        Assert.True(rig.Service.Resume(rig.SourceId));
        await Task.Delay(300);
        Assert.Equal(1, rig.Index.Stats(rig.SourceId).files);
        Assert.True(rig.Service.Cancel(rig.SourceId));
        Assert.Equal("cancelled", (await WaitForState(rig, "cancelled")).State);
        Assert.Equal(1, rig.Index.Stats(rig.SourceId).files);
    }

    private static Task<KnowledgeJobStatus> WaitForPauseOrTerminal(Rig rig) =>
        WaitForState(rig, "paused", "done", "failed");

    private static async Task<KnowledgeJobStatus> WaitForState(Rig rig, params string[] states)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (true)
        {
            if (rig.Service.Status(rig.SourceId) is { } status && states.Contains(status.State)) return status;
            await Task.Delay(10, deadline.Token);
        }
    }

    private Rig CreateRig()
    {
        string docs = Path.Combine(_root, "documents");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "one.txt"), "Coolant pump inspection notes.");
        File.WriteAllText(Path.Combine(docs, "two.txt"), "Engine oil level inspection worksheet.");
        var provider = new FixtureEmbedder();
        var sources = new RagStore(new EmbeddingService(Path.Combine(_root, "emb")), Path.Combine(_root, "rag"));
        var index = new KnowledgeIndex(Path.Combine(_root, "index.db"), new KnowledgeIndexOptions(), provider);
        var settings = new KnowledgeSettingsStore(Path.Combine(_root, "settings.json"));
        settings.Save(new KnowledgeSettings { Profile = KnowledgeProfile.Performance });
        var service = new KnowledgeJobService(sources, settings,
            index: index, ocr: new UnavailableOcrEngine("fixture"), embedder: provider);
        var rig = new Rig(service, index, provider, docs, sources.AddSource(docs).Id);
        service.GamingActive = () => rig.Gaming;
        return rig;
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "index.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "rag", "rag.db"));
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed record Rig(KnowledgeJobService Service, KnowledgeIndex Index, FixtureEmbedder Provider,
        string Documents, string SourceId) : IDisposable
    {
        public volatile bool Gaming;
        public void Dispose() => Service.Dispose();
    }

    private sealed class FixtureEmbedder : IRetrievalEmbeddingProvider
    {
        private int _calls;
        public Action? OnFirstBatch { get; set; }
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", "fixture", "1", 3, "none");
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.05f;
        public float[]? TryEmbed(string text) => [1f, 0f, 0f];
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            if (Interlocked.Increment(ref _calls) == 1) OnFirstBatch?.Invoke();
            return texts.Select(TryEmbed).ToArray();
        }
    }
}
