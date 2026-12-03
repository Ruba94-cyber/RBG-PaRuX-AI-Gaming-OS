using System.Net;
using System.Security.Cryptography;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RetrievalPackGenerationStoreTests : IDisposable
{
    private static readonly byte[] Model = "inert pinned model"u8.ToArray();
    private static readonly byte[] Vocab = "inert pinned tokenizer"u8.ToArray();
    private static readonly byte[] Bundle = "prior flat bundle bytes"u8.ToArray();
    private const PinnedRetrievalPackStage.Engine Engine = PinnedRetrievalPackStage.Engine.MiniLmEmbedding;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-pack-generation-");
    private readonly string _workspace, _bundlePath;
    private readonly KnowledgeSettingsStore _settings;
    private static readonly PinnedModelManifest Manifest = new("synthetic/model", new string('b', 40),
        [Pin("model.onnx", Model), Pin("vocab.txt", Vocab)]);

    public RetrievalPackGenerationStoreTests()
    {
        _workspace = _root.CreateSubdirectory("private").FullName;
        Assert.True(LocalFileProtection.RestrictToCurrentUser(_workspace));
        _bundlePath = Path.Combine(_root.CreateSubdirectory("flat-bundle").FullName, "model.onnx");
        File.WriteAllBytes(_bundlePath, Bundle);
        _settings = new KnowledgeSettingsStore(Path.Combine(_root.FullName, "settings.json"));
        _settings.Save(new KnowledgeSettings { StrictOffline = false });
    }

    [Fact]
    public async Task Publishing_does_not_select_and_atomic_switch_retains_prior_rollback_and_bundle()
    {
        var store = CreateStore();
        var bundle = await store.ResolveAsync(default);
        Assert.Null(bundle.GenerationDirectory);
        Assert.Null(bundle.Selection.Revision);
        string first = await PublishAsync(store);
        Assert.Equal(bundle, await store.ResolveAsync(default));

        var firstActive = await store.ActivateAsync(first, bundle.Selection, default);
        Assert.Equal(first, firstActive.Selection.Active);
        Assert.Null(firstActive.Selection.Previous);
        AssertPack(firstActive.GenerationDirectory);
        // Persisted pointer is read in a separate store instance, not inferred from memory.
        Assert.Equal(firstActive, await CreateStore().ResolveAsync(default));

        string second = await PublishAsync(store);
        Assert.NotEqual(first, second);
        Assert.Equal(firstActive, await store.ResolveAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ActivateAsync(second, bundle.Selection, default));
        Assert.Equal(firstActive, await store.ResolveAsync(default));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ActivateAsync(second, firstActive.Selection, cancelled.Token));
        Assert.Equal(firstActive, await store.ResolveAsync(default));

        var later = await store.ActivateAsync(second, firstActive.Selection, default);
        Assert.Equal(first, later.Selection.Previous);
        Assert.Equal(second, later.Selection.Active);
        Assert.NotEqual(firstActive.Selection.Revision, later.Selection.Revision);
        AssertPack(firstActive.GenerationDirectory);
        AssertPack(later.GenerationDirectory);
        var rolled = await store.RollbackAsync(later.Selection, default);
        Assert.Equal(first, rolled.Selection.Active);
        Assert.Equal(second, rolled.Selection.Previous);
        AssertPack(later.GenerationDirectory);
        Assert.Equal(Bundle, File.ReadAllBytes(_bundlePath));
    }

    [Fact]
    public async Task Rollback_to_flat_bundle_does_not_remove_the_published_generation()
    {
        var store = CreateStore();
        var initial = await store.ResolveAsync(default);
        var generation = await PublishAsync(store);
        var active = await store.ActivateAsync(generation, initial.Selection, default);

        var restored = await store.RollbackAsync(active.Selection, default);
        Assert.Null(restored.GenerationDirectory);
        Assert.NotNull(restored.Selection.Revision);
        Assert.Equal(generation, restored.Selection.Previous);
        AssertPack(active.GenerationDirectory);
        Assert.Equal(restored, await CreateStore().ResolveAsync(default));
        Assert.Equal(Bundle, File.ReadAllBytes(_bundlePath));
    }

    [Fact]
    public async Task Changed_stage_candidate_or_pointer_does_not_activate_or_fall_back()
    {
        var store = CreateStore();
        var initial = await store.ResolveAsync(default);
        using var handler = new Handler();
        using (var stage = await PinnedRetrievalPackStage.PrepareFixtureAsync(_workspace, Engine, Manifest, handler, _settings, default))
        {
            File.WriteAllBytes(Path.Combine(stage.DirectoryPath, "model.onnx"), new byte[Model.Length]);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(stage, default));
            Assert.Empty(Directory.GetDirectories(_workspace, "*-build-*"));
        }
        Assert.Equal(initial, await store.ResolveAsync(default));

        string candidate = await PublishAsync(store);
        string directory = Assert.Single(Directory.GetDirectories(_workspace, "*-gen-*"));
        File.Delete(Path.Combine(directory, "vocab.txt"));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ActivateAsync(candidate, initial.Selection, default));
        Assert.Equal(initial, await store.ResolveAsync(default));

        string exact = await PublishAsync(store);
        var active = await store.ActivateAsync(exact, initial.Selection, default);
        string pointer = Assert.Single(Directory.GetFiles(_workspace, "*.active.json"));
        byte[] previousPointer = File.ReadAllBytes(pointer);
        File.WriteAllText(pointer, new string(' ', 1025));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ResolveAsync(default));
        File.WriteAllBytes(pointer, previousPointer);
        Assert.Equal(active, await store.ResolveAsync(default));

        File.WriteAllBytes(Path.Combine(active.GenerationDirectory!, "model.onnx"), new byte[Model.Length]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ResolveAsync(default));
        Assert.Equal(previousPointer, File.ReadAllBytes(pointer));
        Assert.Equal(Bundle, File.ReadAllBytes(_bundlePath));
    }

    private RetrievalPackGenerationStore CreateStore() => RetrievalPackGenerationStore.ForFixture(_workspace, Engine, Manifest);

    private async Task<string> PublishAsync(RetrievalPackGenerationStore store)
    {
        using var handler = new Handler();
        using var stage = await PinnedRetrievalPackStage.PrepareFixtureAsync(_workspace, Engine, Manifest, handler, _settings, default);
        return await store.PublishAsync(stage, default);
    }

    private static void AssertPack(string? path)
    {
        Assert.NotNull(path);
        Assert.Equal(Model, File.ReadAllBytes(Path.Combine(path, "model.onnx")));
        Assert.Equal(Vocab, File.ReadAllBytes(Path.Combine(path, "vocab.txt")));
    }

    private static PinnedFile Pin(string name, byte[] bytes) =>
        new(name, name, bytes.Length, Sha256: Convert.ToHexString(SHA256.HashData(bytes)));

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Path.GetFileName(request.RequestUri!.AbsolutePath) switch
                {
                    "model.onnx" => Model,
                    "vocab.txt" => Vocab,
                    _ => throw new InvalidOperationException("Unexpected fixture request.")
                })
            });
    }

    public void Dispose() => _root.Delete(recursive: true);
}
