using System.Net;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EmbeddingPackNativeFixtureTests : IDisposable
{
    // Same small authored, non-downloaded ONNX graph used by the runtime lifetime fixture.
    private const string PositiveModel =
        "CAgSF1BhUnVYIHN5bnRoZXRpYyBmaXh0dXJlOpgCCkYKBXNoYXBlEhFsYXN0X2hpZGRlbl9zdGF0ZSIPQ29uc3RhbnRPZlNoYXBlKhkKBXZhbHVlKg0KAQEQAUIASgQAAIA/oAEEEgllbWJlZGRpbmcqJgoBAxAHQgVzaGFwZUoYAQAAAAAAAAAIAAAAAAAAAIABAAAAAAAAWiEKCWlucHV0X2lkcxIUChIIBxIOCgIIAQoIEgZ0b2tlbnNaJgoOYXR0ZW50aW9uX21hc2sSFAoSCAcSDgoCCAEKCBIGdG9rZW5zWiYKDnRva2VuX3R5cGVfaWRzEhQKEggHEg4KAggBCggSBnRva2Vuc2IoChFsYXN0X2hpZGRlbl9zdGF0ZRITChEIARINCgIIAQoCCAgKAwiAA0ICEA0=";
    private const PinnedRetrievalPackStage.Engine Engine = PinnedRetrievalPackStage.Engine.MiniLmEmbedding;
    private static readonly byte[] Vocab = Encoding.UTF8.GetBytes("[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\nquery\ndocument\n");
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("parux-native-embedding-pack-fixture-");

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

        Assert.Contains("active", await service.InstallEngineAsync(null, default), StringComparison.Ordinal);
        var active = await storeFor(workspace).ResolveAsync(default);
        Assert.NotNull(active.Selection.Active);
        Assert.Null(active.Selection.Previous);
        Assert.True(service.IsLoaded);
        CheckSign(service.TryEmbed("query"), -1.0f);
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

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallEngineAsync(null, default));
        var selected = await storeFor(workspace).ResolveAsync(default);
        Assert.Null(selected.Selection.Active);
        Assert.Null(selected.GenerationDirectory);
        Assert.Equal(oldModel, File.ReadAllBytes(Path.Combine(runtimeRoot, "model.onnx")));
        CheckSign(service.TryEmbed("query"), 1.0f);
    }

    [Fact]
    public void Successful_native_embeddings_report_the_actual_wordpiece_ids_to_both_wire_shapes()
    {
        byte[] fixture = Convert.FromBase64String(PositiveModel);
        using var engine = CreateService(fixture, fixture, out _, out _, out _);
        var service = new LocalApiEmbeddingsService(engine);
        Assert.NotNull(engine.TryEmbed("query", out int singleCount));
        Assert.Equal(3, singleCount); // [CLS], query, [SEP]
        Assert.Null(engine.TryEmbed(" ", out int notEvaluated));
        Assert.Equal(0, notEvaluated);

        const string input = "{\"model\":\"parux-embedding\",\"input\":[\"query\",\"query document\"]}";
        LocalApiCompletionResult openAi = service.CreateEmbeddings(input);
        Assert.Equal(200, openAi.StatusCode);
        using var output = System.Text.Json.JsonDocument.Parse(openAi.Body);
        Assert.Equal(2, output.RootElement.GetProperty("data").GetArrayLength());
        var usage = output.RootElement.GetProperty("usage");
        Assert.Equal(7, usage.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(7, usage.GetProperty("total_tokens").GetInt32());

        var ollama = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IValueHttpResult>(
            OllamaCompatibilityEndpoints.HandleEmbed(input, service));
        using var payload = System.Text.Json.JsonSerializer.SerializeToDocument(ollama.Value);
        Assert.Equal(LocalApiEmbeddingsService.ModelId, payload.RootElement.GetProperty("model").GetString());
        Assert.Equal(7, payload.RootElement.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, payload.RootElement.GetProperty("embeddings").GetArrayLength());
        Assert.False(payload.RootElement.TryGetProperty("total_duration", out _));
        Assert.False(payload.RootElement.TryGetProperty("load_duration", out _));

        string legacyRequest = """{"model":"parux-embedding","prompt":"query"}""";
        var legacy = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IValueHttpResult>(
            OllamaCompatibilityEndpoints.HandleEmbeddings(legacyRequest, service));
        using var legacyPayload = System.Text.Json.JsonSerializer.SerializeToDocument(legacy.Value);
        Assert.True(legacyPayload.RootElement.GetProperty("embedding").GetArrayLength() > 0);

        foreach (var rejected in new[]
        {
            OllamaCompatibilityEndpoints.HandleEmbed(input.Replace("parux-embedding", "embeddinggemma"), service),
            OllamaCompatibilityEndpoints.HandleEmbeddings(legacyRequest.Replace("parux-embedding", "embeddinggemma"), service)
        })
            Assert.Equal(404, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(rejected).StatusCode);
    }

    private EmbeddingService CreateService(byte[] flat, byte[] staged, out string runtimeRoot,
        out Func<string, RetrievalPackGenerationStore> storeFor, out string workspace)
    {
        runtimeRoot = _scratch.CreateSubdirectory("runtime").FullName;
        workspace = Path.Combine(runtimeRoot, ".parux-packs");
        File.WriteAllBytes(Path.Combine(runtimeRoot, "model.onnx"), flat);
        File.WriteAllBytes(Path.Combine(runtimeRoot, "vocab.txt"), Vocab);
        var settings = new KnowledgeSettingsStore(Path.Combine(_scratch.FullName, "settings.json"));
        settings.Save(new KnowledgeSettings { StrictOffline = false });
        var manifest = new PinnedModelManifest("synthetic/native_test", new string('e', 40),
            [Pin("model.onnx", staged), Pin("vocab.txt", Vocab)]);
        storeFor = root => RetrievalPackGenerationStore.ForFixture(root, Engine, manifest);
        return new EmbeddingService(runtimeRoot)
        {
            ThreadLimit = 1,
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
        Assert.Equal(EmbeddingService.Dimensions, output.Length);
        Assert.All(output, n => Assert.Equal(sign / MathF.Sqrt(EmbeddingService.Dimensions), n, 6));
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
                "vocab.txt" => vocab,
                _ => throw new InvalidOperationException("Unexpected inert fixture payload.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }
}
