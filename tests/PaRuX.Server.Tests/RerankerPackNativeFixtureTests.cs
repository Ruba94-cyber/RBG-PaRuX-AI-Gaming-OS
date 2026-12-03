using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RerankerPackNativeFixtureTests : IDisposable
{
    // Same written-for-test ONNX graph as OnnxIdleUnloadConcurrencyTests: Identity([3.25]) -> logits.
    private const string Model =
        "CAgSF1BhUnVYIHN5bnRoZXRpYyBmaXh0dXJlOsIBChkKBXNjb3JlEgZsb2dpdHMiCElkZW50aXR5EghyZXJhbmtlcioSCgEBEAFCBXNjb3JlSgQAAFBAWiEKCWlucHV0X2lkcxIUChIIBxIOCgIIAQoIEgZ0b2tlbnNaJgoOYXR0ZW50aW9uX21hc2sSFAoSCAcSDgoCCAEKCBIGdG9rZW5zWiYKDnRva2VuX3R5cGVfaWRzEhQKEggHEg4KAggBCggSBnRva2Vuc2IUCgZsb2dpdHMSCgoICAESBAoCCAFCAhAN";
    private const PinnedRetrievalPackStage.Engine Engine = PinnedRetrievalPackStage.Engine.MiniLmReranker;
    private static readonly byte[] Vocab = "[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\nquery\ndocument\n"u8.ToArray();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-native-reranker-pack-");

    [Fact]
    public async Task Valid_pinned_candidate_changes_actual_score_and_lazily_reloads_selected_generation()
    {
        byte[] flat = Convert.FromBase64String(Model);
        byte[] candidate = flat.ToArray();
        int offset = Assert.Single(Enumerable.Range(0, candidate.Length - 3),
            i => BinaryPrimitives.ReadSingleLittleEndian(candidate.AsSpan(i, 4)) == 3.25f);
        BinaryPrimitives.WriteSingleLittleEndian(candidate.AsSpan(offset, 4), -2.5f);
        using var service = CreateService(flat, candidate, out string runtime, out var storeFor, out string workspace);
        Assert.Equal(3.25f, service.TryScore("query", "document"));

        Assert.Contains("active", await service.InstallEngineAsync(null, default), StringComparison.Ordinal);
        var selected = await storeFor(workspace).ResolveAsync(default);
        Assert.NotNull(selected.Selection.Active);
        Assert.Null(selected.Selection.Previous); // The former selection was the original flat bundle.
        Assert.NotNull(selected.GenerationDirectory);
        Assert.Equal(candidate, File.ReadAllBytes(Path.Combine(selected.GenerationDirectory, "model.onnx")));
        Assert.Equal(Vocab, File.ReadAllBytes(Path.Combine(selected.GenerationDirectory, "vocab.txt")));
        Assert.True(service.IsLoaded);
        Assert.Equal(-2.5f, service.TryScore("query", "document"));
        Assert.True(service.UnloadIfIdle(TimeSpan.Zero));
        Assert.False(service.IsLoaded);
        Assert.Equal(-2.5f, service.TryScore("query", "document"));
        Assert.Equal(selected, await storeFor(workspace).ResolveAsync(default));
        AssertFlatUnchanged(runtime, flat);
    }

    [Fact]
    public async Task Pinned_bytes_that_cannot_load_leave_the_flat_pointer_and_previous_score_intact()
    {
        byte[] flat = Convert.FromBase64String(Model);
        byte[] nonModel = "ordinary text, not an ONNX model"u8.ToArray();
        using var service = CreateService(flat, nonModel, out string runtime, out var storeFor, out string workspace);
        Assert.Equal(3.25f, service.TryScore("query", "document"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallEngineAsync(null, default));
        var selected = await storeFor(workspace).ResolveAsync(default);
        Assert.Null(selected.Selection.Active);
        Assert.Null(selected.Selection.Revision);
        Assert.Null(selected.GenerationDirectory);
        AssertFlatUnchanged(runtime, flat);
        Assert.Equal(3.25f, service.TryScore("query", "document"));
    }

    private RerankerService CreateService(byte[] flat, byte[] staged, out string runtime,
        out Func<string, RetrievalPackGenerationStore> storeFor, out string workspace)
    {
        runtime = _root.CreateSubdirectory("runtime").FullName;
        workspace = Path.Combine(runtime, ".parux-packs");
        File.WriteAllBytes(Path.Combine(runtime, "model.onnx"), flat);
        File.WriteAllBytes(Path.Combine(runtime, "vocab.txt"), Vocab);
        var settings = new KnowledgeSettingsStore(Path.Combine(_root.FullName, "settings.json"));
        settings.Save(new KnowledgeSettings { StrictOffline = false });
        var manifest = new PinnedModelManifest("synthetic/native_reranker", new string('d', 40),
            [Pin("model.onnx", staged), Pin("vocab.txt", Vocab)]);
        storeFor = directory => RetrievalPackGenerationStore.ForFixture(directory, Engine, manifest);
        return new RerankerService(runtime)
        {
            SettingsOverrideForTests = settings,
            PackStoreForTests = storeFor,
            PreparePackForTests = async (directory, ct) =>
            {
                using var handler = new InertHandler(staged);
                return await PinnedRetrievalPackStage.PrepareFixtureAsync(directory, Engine, manifest, handler, settings, ct);
            }
        };
    }

    private static void AssertFlatUnchanged(string runtime, byte[] model)
    {
        Assert.Equal(model, File.ReadAllBytes(Path.Combine(runtime, "model.onnx")));
        Assert.Equal(Vocab, File.ReadAllBytes(Path.Combine(runtime, "vocab.txt")));
    }

    private static PinnedFile Pin(string name, byte[] bytes) =>
        new(name, name, bytes.Length, Sha256: Convert.ToHexString(SHA256.HashData(bytes)));

    private sealed class InertHandler(byte[] model) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] data = Path.GetFileName(request.RequestUri!.AbsolutePath) switch
            {
                "model.onnx" => model,
                "vocab.txt" => Vocab,
                _ => throw new InvalidOperationException("Unexpected inert fixture member.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
