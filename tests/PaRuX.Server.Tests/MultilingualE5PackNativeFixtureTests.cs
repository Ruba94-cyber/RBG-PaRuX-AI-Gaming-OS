using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MultilingualE5PackNativeFixtureTests : IDisposable
{
    // Same small authored, non-downloaded ONNX graph used by the runtime lifetime fixture.
    private const string PositiveModel =
        "CAgSF1BhUnVYIHN5bnRoZXRpYyBmaXh0dXJlOpgCCkYKBXNoYXBlEhFsYXN0X2hpZGRlbl9zdGF0ZSIPQ29uc3RhbnRPZlNoYXBlKhkKBXZhbHVlKg0KAQEQAUIASgQAAIA/oAEEEgllbWJlZGRpbmcqJgoBAxAHQgVzaGFwZUoYAQAAAAAAAAAIAAAAAAAAAIABAAAAAAAAWiEKCWlucHV0X2lkcxIUChIIBxIOCgIIAQoIEgZ0b2tlbnNaJgoOYXR0ZW50aW9uX21hc2sSFAoSCAcSDgoCCAEKCBIGdG9rZW5zWiYKDnRva2VuX3R5cGVfaWRzEhQKEggHEg4KAggBCggSBnRva2Vuc2IoChFsYXN0X2hpZGRlbl9zdGF0ZRITChEIARINCgIIAQoCCAgKAwiAA0ICEA0=";
    private const PinnedRetrievalPackStage.Engine Engine = PinnedRetrievalPackStage.Engine.MultilingualE5;
    private static readonly byte[] Vocab = CreateTokenizer();
    private static byte[] CreateTokenizer()
    {
        var vocab = new List<object[]> { new object[] { "<s>", 0.0 }, new object[] { "<pad>", 0.0 }, new object[] { "</s>", 0.0 }, new object[] { "<unk>", 0.0 },
            new object[] { "\u2581query:", -1.0 }, new object[] { "\u2581passage:", -1.0 }, new object[] { "\u2581query", -1.0 } };
        while (vocab.Count < 1100) vocab.Add(new object[] { "zz" + vocab.Count, -20.0 });
        return JsonSerializer.SerializeToUtf8Bytes(new { model = new { type = "Unigram", unk_id = 3, vocab } });
    }
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("parux-native-e5-pack-fixture-");

    [Fact]
    public async Task Verified_inert_candidate_replaces_the_serving_onnx_session_without_touching_flat_bundle()
    {
        byte[] positive = Convert.FromBase64String(PositiveModel);
        byte[] negative = positive.ToArray();
        int[] coefficient = Enumerable.Range(0, negative.Length - 3)
            .Where(i => negative.AsSpan(i, 4).SequenceEqual(new byte[] { 0, 0, 128, 63 })).ToArray();
        int offset = Assert.Single(coefficient);
        // Flip the authored constant 1.0f to -1.0f. Graph shape and format stay identical.
        negative[offset + 3] = 191;
        using var service = CreateService(positive, negative, out string runtimeRoot, out var storeFor, out var workspace);
        CheckSign(service.TryEmbed("query"), 1.0f);

        Assert.Contains("active", await service.InstallAsync(null, default), StringComparison.Ordinal);
        var active = await storeFor(workspace).ResolveAsync(default);
        Assert.NotNull(active.Selection.Active);
        Assert.Null(active.Selection.Previous);
        Assert.True(service.IsLoaded);
        CheckSign(service.TryEmbed("query"), -1.0f);
        Assert.True(service.UnloadIfIdle(TimeSpan.Zero));
        CheckSign(Assert.Single(service.TryEmbedBatch(["query"])), -1.0f);
        Assert.Equal(negative, File.ReadAllBytes(Path.Combine(active.GenerationDirectory!, "model.onnx")));
        Assert.Equal(positive, File.ReadAllBytes(Path.Combine(runtimeRoot, "model.onnx")));
    }

    [Fact]
    public async Task A_pinned_but_unusable_inert_candidate_cannot_replace_the_working_flat_onnx_pack()
    {
        byte[] oldModel = Convert.FromBase64String(PositiveModel);
        byte[] notModel = "ordinary inert text, not a model"u8.ToArray();
        using var service = CreateService(oldModel, notModel, out string runtimeRoot, out var storeFor, out var workspace);
        CheckSign(service.TryEmbed("query"), 1.0f);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallAsync(null, default));
        var selected = await storeFor(workspace).ResolveAsync(default);
        Assert.Null(selected.Selection.Active);
        Assert.Null(selected.GenerationDirectory);
        Assert.Equal(oldModel, File.ReadAllBytes(Path.Combine(runtimeRoot, "model.onnx")));
        CheckSign(service.TryEmbed("query"), 1.0f);
    }

    private MultilingualE5EmbeddingProvider CreateService(byte[] flat, byte[] staged, out string runtimeRoot,
        out Func<string, RetrievalPackGenerationStore> storeFor, out string workspace)
    {
        runtimeRoot = _scratch.CreateSubdirectory("runtime").FullName;
        workspace = Path.Combine(runtimeRoot, ".parux-packs");
        File.WriteAllBytes(Path.Combine(runtimeRoot, "model.onnx"), flat);
        File.WriteAllBytes(Path.Combine(runtimeRoot, "tokenizer.json"), Vocab);
        var settings = new KnowledgeSettingsStore(Path.Combine(_scratch.FullName, "settings.json"));
        settings.Save(new KnowledgeSettings { StrictOffline = false });
        var manifest = new PinnedModelManifest("synthetic/native_e5", new string('e', 40),
            [Pin("model.onnx", staged), Pin("tokenizer.json", Vocab)]);
        storeFor = root => RetrievalPackGenerationStore.ForFixture(root, Engine, manifest);
        return new MultilingualE5EmbeddingProvider(runtimeRoot)
        {
            SettingsOverrideForTests = settings,
            PackStoreForTests = storeFor,
            PreparePackForTests = async (root, ct) =>
            {
                using var handler = new FixtureHandler(staged, Vocab);
                return await PinnedRetrievalPackStage.PrepareFixtureAsync(root, Engine, manifest, handler, settings, ct);
            }
        };
    }

    private static void CheckSign(float[]? output, float sign)
    {
        Assert.NotNull(output);
        Assert.Equal(MultilingualE5EmbeddingProvider.Dimensions, output.Length);
        Assert.All(output, n => Assert.Equal(sign / MathF.Sqrt(MultilingualE5EmbeddingProvider.Dimensions), n, 6));
    }

    private static PinnedFile Pin(string name, byte[] data) =>
        new(name, name, data.Length, Convert.ToHexString(SHA256.HashData(data)));

    public void Dispose() => _scratch.Delete(recursive: true);

    private sealed class FixtureHandler(byte[] model, byte[] vocab) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            byte[] payload = name switch
            {
                "model.onnx" => model,
                "tokenizer.json" => vocab,
                _ => throw new InvalidOperationException("Unexpected inert fixture payload.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }
}
