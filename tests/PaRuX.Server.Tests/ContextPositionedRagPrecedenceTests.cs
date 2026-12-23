using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ContextPositionedRagPrecedenceTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-context-rag-precedence-");
    private readonly string? _previousMode = Environment.GetEnvironmentVariable(CorporateMode.EnvironmentVariable);
    private readonly KnowledgeJobService? _previousProvider = KnowledgeContextProvider.Current;
    private const string Query = "POSITION_FIXTURE_42";

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task An_authoritative_positioned_result_never_opens_the_classic_database(bool corporate, bool match)
    {
        SetEdition(corporate);
        int classicOpens = 0;
        var classic = new RagStore(Embeddings(), Child("classic"))
        {
            CorporateStorageAdmissionForTests = _ =>
            {
                Interlocked.Increment(ref classicOpens);
                throw new IOException("The unrelated classic store must not be opened.");
            }
        };
        var fixture = await BuildPositionedAsync(match ? Query + " Local position evidence." : "A different local record.");
        using var service = fixture.Service;
        KnowledgeContextProvider.Current = service;

        ContextPackDto pack = await Engine(classic).BuildAsync(Request(), CancellationToken.None);

        Assert.Equal(0, classicOpens);
        if (!match)
        {
            Assert.Empty(pack.Items);
            return;
        }

        var expected = Assert.Single(fixture.Index.Search(Query, KnowledgeSearchMode.Exact, 4));
        ContextItemDto citation = Assert.Single(pack.Items);
        Assert.Equal("rag", citation.Kind);
        Assert.Equal("rag:" + expected.FilePath + "#" + expected.ChunkId, citation.Source);
        Assert.Equal(DocumentChatPlanner.EvidenceCitation(expected), citation.Title);
        Assert.Contains("Local position evidence.", pack.PromptText);
    }

    [Fact]
    public async Task Missing_positioned_provider_does_not_make_corporate_open_classic()
    {
        SetEdition(true);
        var classic = new RagStore(Embeddings(), Child("classic"))
        {
            CorporateStorageAdmissionForTests = _ => throw new IOException("Classic is not available.")
        };
        KnowledgeContextProvider.Current = null;
        Assert.Empty((await Engine(classic).BuildAsync(Request(), CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Standard_keeps_the_classic_fallback_after_the_positioned_index_returns_no_hit()
    {
        SetEdition(false);
        var fixture = await BuildPositionedAsync("A positioned record on a different topic.");
        using var service = fixture.Service;
        KnowledgeContextProvider.Current = service;
        var classic = new RagStore(Embeddings(), Child("classic"));
        string folder = Child("classic-docs");
        string path = Path.Combine(folder, "classic.txt");
        await File.WriteAllTextAsync(path, Query + " Legacy context still works.");
        var registration = classic.AddSource(folder);
        Assert.True((await classic.IndexSourceAsync(registration.Id, folder, null, CancellationToken.None)).chunks > 0);

        ContextItemDto result = Assert.Single((await Engine(classic).BuildAsync(Request(), CancellationToken.None)).Items);
        Assert.Equal("rag:" + path, result.Source);
        Assert.Equal("classic.txt", result.Title);
    }

    [Fact]
    public async Task Cancellation_during_source_admission_is_not_an_empty_positioned_result()
    {
        SetEdition(true);
        using var stop = new CancellationTokenSource();
        bool armed = false;
        var fixture = await BuildPositionedAsync(Query + " Local position evidence.", () => { if (armed) stop.Cancel(); });
        using var service = fixture.Service;
        KnowledgeContextProvider.Current = service;
        armed = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Engine(null!).BuildAsync(Request(), stop.Token));
        Assert.True(stop.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Explicit_keyword_chat_does_not_invoke_retrieval_models_even_on_classic_fallback(
        bool corporate, bool positionedHit)
    {
        SetEdition(corporate);
        var positionedModels = new ModelProbe();
        var classicModels = new ModelProbe();
        var fixture = await BuildPositionedAsync(positionedHit ? "The red lantern symbol." : "An unrelated note.",
            models: positionedModels);
        using var service = fixture.Service;
        var settings = service.Settings.Get();
        settings.WorkspaceRetrievalModes[KnowledgeRetrievalModes.WorkspaceKey(null)] = KnowledgeRetrievalModes.Keyword;
        service.Settings.Save(settings);
        KnowledgeContextProvider.Current = service;

        var classic = new RagStore(classicModels, classicModels, Child("classic"))
        {
            // A temp folder never carries the private Corporate DACL; admission has its own tests.
            CorporateStorageAdmissionForTests = _ => { }
        };
        string classicFolder = Child("classic-docs");
        string file = Path.Combine(classicFolder, "classic.txt");
        await File.WriteAllTextAsync(file, "The red lantern in older material.");
        var registration = classic.AddSource(classicFolder);
        Assert.True((await classic.IndexSourceAsync(registration.Id, classicFolder, null, CancellationToken.None)).chunks > 0);
        positionedModels.Observe = classicModels.Observe = true;

        var request = Request();
        request.Query = "red lantern";
        ContextItemDto result = Assert.Single((await Engine(classic).BuildAsync(request, CancellationToken.None)).Items);
        Assert.Contains(positionedHit ? "positioned.txt#" : "classic.txt", result.Source, StringComparison.Ordinal);
        Assert.Equal(0, positionedModels.Touches);
        Assert.Equal(0, classicModels.Touches);
    }

    private sealed class ModelProbe : IRetrievalEmbeddingProvider, IRetrievalRerankerProvider
    {
        private int _touches;
        internal bool Observe { get; set; }
        internal int Touches => Volatile.Read(ref _touches);
        private void Touch() { if (Observe) Interlocked.Increment(ref _touches); }
        RetrievalEmbeddingIdentity IRetrievalEmbeddingProvider.Identity => new("fixture", "embed", "v1", 4);
        RetrievalRerankerIdentity IRetrievalRerankerProvider.Identity => new("fixture", "rank", "v1");
        public bool IsAvailable { get { Touch(); return true; } }
        public float RelevanceThreshold => 0.1f;
        public float[]? TryEmbed(string text) { Touch(); return [1, 0, 0, 0]; }
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
            texts.Select(TryEmbed).ToArray();
        public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents)
        {
            Touch();
            return documents.Select(_ => (float?)1).ToArray();
        }
    }

    private async Task<(KnowledgeIndex Index, KnowledgeJobService Service)> BuildPositionedAsync(
        string text, Action? open = null, ModelProbe? models = null)
    {
        var registered = new RagStore(Embeddings(), Child("registration"))
        {
            CorporateStorageAdmissionForTests = _ => open?.Invoke()
        };
        string folder = Child("positioned-docs");
        await File.WriteAllTextAsync(Path.Combine(folder, "positioned.txt"), text);
        string source = registered.AddSource(folder).Id;
        var index = new KnowledgeIndex(Path.Combine(Child("positioned-state"), "index.db"),
            new KnowledgeIndexOptions { ThrottleMilliseconds = 0 }, models, models);
        Assert.True((await index.IndexFolderAsync(source, folder)).Indexed > 0);
        return (index, new KnowledgeJobService(registered, new KnowledgeSettingsStore(Path.Combine(_fixture.FullName, "settings.json")),
            index: index, ocr: new UnavailableOcrEngine("fixture"), embedder: models, reranker: models));
    }

    private static ContextBuildRequest Request() => new()
    {
        Query = Query, IncludeMemory = false, IncludeRag = true, IncludeGraph = false, IncludeArtifacts = false
    };

    private ContextEngineService Engine(RagStore classic) =>
        new(null!, classic, null!, null!, null!, null!, null!, null!, null!,
            new VirtualContextLedgerStore(Child("ledger")));

    private EmbeddingService Embeddings() => new(Child("embeddings"));
    private string Child(string leaf) => _fixture.CreateSubdirectory(leaf).FullName;
    private static void SetEdition(bool corporate) =>
        Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, corporate ? "1" : null);

    public void Dispose()
    {
        KnowledgeContextProvider.Current = _previousProvider;
        Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, _previousMode);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _fixture.Delete(recursive: true);
    }
}
