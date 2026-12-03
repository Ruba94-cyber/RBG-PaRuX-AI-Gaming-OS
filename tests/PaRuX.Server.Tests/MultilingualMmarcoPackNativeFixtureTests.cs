using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MultilingualMmarcoPackNativeFixtureTests : IDisposable
{
    // Same small authored, non-downloaded ONNX graph used by the runtime lifetime fixture.
    private const string PositiveModel =
        "CAgSF1BhUnVYIHN5bnRoZXRpYyBmaXh0dXJlOsIBChkKBXNjb3JlEgZsb2dpdHMiCElkZW50aXR5EghyZXJhbmtlcioSCgEBEAFCBXNjb3JlSgQAAFBAWiEKCWlucHV0X2lkcxIUChIIBxIOCgIIAQoIEgZ0b2tlbnNaJgoOYXR0ZW50aW9uX21hc2sSFAoSCAcSDgoCCAEKCBIGdG9rZW5zWiYKDnRva2VuX3R5cGVfaWRzEhQKEggHEg4KAggBCggSBnRva2Vuc2IUCgZsb2dpdHMSCgoICAESBAoCCAFCAhAN";
    private const PinnedRetrievalPackStage.Engine Engine = PinnedRetrievalPackStage.Engine.MultilingualMmarco;
    private static readonly byte[] Vocab = CreateTokenizer();
    private static byte[] CreateTokenizer()
    {
        var vocab = new List<object[]> { new object[] { "<s>", 0.0 }, new object[] { "<pad>", 0.0 }, new object[] { "</s>", 0.0 }, new object[] { "<unk>", 0.0 },
            new object[] { "\u2581query:", -1.0 }, new object[] { "\u2581passage:", -1.0 }, new object[] { "\u2581query", -1.0 } };
        while (vocab.Count < 1100) vocab.Add(new object[] { "zz" + vocab.Count, -20.0 });
        return JsonSerializer.SerializeToUtf8Bytes(new { model = new { type = "Unigram", unk_id = 3, vocab } });
    }
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("parux-native-mmarco-pack-fixture-");

    [Fact]
    public async Task Verified_inert_candidate_replaces_the_serving_onnx_session_without_touching_flat_bundle()
    {
        byte[] positive = Convert.FromBase64String(PositiveModel);
        byte[] negative = positive.ToArray();
        int offset = Assert.Single(Enumerable.Range(0, negative.Length - 3),
            i => System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(negative.AsSpan(i, 4)) == 3.25f);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(negative.AsSpan(offset, 4), -2.5f);
        using var service = CreateService(positive, negative, out string runtimeRoot, out var storeFor, out var workspace);
        Assert.Equal(3.25f, Assert.Single(service.TryScoreBatch("query", ["query"])));

        Assert.Contains("active", await service.InstallAsync(null, default), StringComparison.Ordinal);
        var active = await storeFor(workspace).ResolveAsync(default);
        Assert.NotNull(active.Selection.Active);
        Assert.Null(active.Selection.Previous);
        Assert.True(service.IsLoaded);
        Assert.Equal(-2.5f, Assert.Single(service.TryScoreBatch("query", ["query"])));
        Assert.True(service.UnloadIfIdle(TimeSpan.Zero));
        Assert.Equal(-2.5f, Assert.Single(service.TryScoreBatch("query", ["query"])));
        Assert.Equal(negative, File.ReadAllBytes(Path.Combine(active.GenerationDirectory!, "model.onnx")));
        Assert.Equal(positive, File.ReadAllBytes(Path.Combine(runtimeRoot, "model.onnx")));
    }

    [Fact]
    public async Task A_pinned_but_unusable_inert_candidate_cannot_replace_the_working_flat_onnx_pack()
    {
        byte[] oldModel = Convert.FromBase64String(PositiveModel);
        byte[] notModel = "ordinary inert text, not a model"u8.ToArray();
        using var service = CreateService(oldModel, notModel, out string runtimeRoot, out var storeFor, out var workspace);
        Assert.Equal(3.25f, Assert.Single(service.TryScoreBatch("query", ["query"])));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallAsync(null, default));
        var selected = await storeFor(workspace).ResolveAsync(default);
        Assert.Null(selected.Selection.Active);
        Assert.Null(selected.GenerationDirectory);
        Assert.Equal(oldModel, File.ReadAllBytes(Path.Combine(runtimeRoot, "model.onnx")));
        Assert.Equal(3.25f, Assert.Single(service.TryScoreBatch("query", ["query"])));
    }

    private MultilingualRerankerProvider CreateService(byte[] flat, byte[] staged, out string runtimeRoot,
        out Func<string, RetrievalPackGenerationStore> storeFor, out string workspace)
    {
        runtimeRoot = _scratch.CreateSubdirectory("runtime").FullName;
        workspace = Path.Combine(runtimeRoot, ".parux-packs");
        File.WriteAllBytes(Path.Combine(runtimeRoot, "model.onnx"), flat);
        File.WriteAllBytes(Path.Combine(runtimeRoot, "tokenizer.json"), Vocab);
        var settings = new KnowledgeSettingsStore(Path.Combine(_scratch.FullName, "settings.json"));
        settings.Save(new KnowledgeSettings { StrictOffline = false });
        var manifest = new PinnedModelManifest("synthetic/native_mmarco", new string('e', 40),
            [Pin("model.onnx", staged), Pin("tokenizer.json", Vocab)]);
        storeFor = root => RetrievalPackGenerationStore.ForFixture(root, Engine, manifest);
        return new MultilingualRerankerProvider(runtimeRoot)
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
