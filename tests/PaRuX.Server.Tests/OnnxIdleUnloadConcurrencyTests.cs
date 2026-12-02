using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OnnxIdleUnloadConcurrencyTests
{
    // Small authored ONNX IR 8 / opset 13 graphs, not downloaded model weights.
    // Both declare the three int64 BERT inputs with shape [1, tokens].
    // Embedding: ConstantOfShape([1, 8, 384], float 1) -> last_hidden_state.
    // Reranker: Identity([3.25f]) -> logits.
    private const string EmbeddingModel =
        "CAgSF1BhUnVYIHN5bnRoZXRpYyBmaXh0dXJlOpgCCkYKBXNoYXBlEhFsYXN0X2hpZGRlbl9zdGF0ZSIPQ29uc3RhbnRPZlNoYXBlKhkKBXZhbHVlKg0KAQEQAUIASgQAAIA/oAEEEgllbWJlZGRpbmcqJgoBAxAHQgVzaGFwZUoYAQAAAAAAAAAIAAAAAAAAAIABAAAAAAAAWiEKCWlucHV0X2lkcxIUChIIBxIOCgIIAQoIEgZ0b2tlbnNaJgoOYXR0ZW50aW9uX21hc2sSFAoSCAcSDgoCCAEKCBIGdG9rZW5zWiYKDnRva2VuX3R5cGVfaWRzEhQKEggHEg4KAggBCggSBnRva2Vuc2IoChFsYXN0X2hpZGRlbl9zdGF0ZRITChEIARINCgIIAQoCCAgKAwiAA0ICEA0=";
    private const string RerankerModel =
        "CAgSF1BhUnVYIHN5bnRoZXRpYyBmaXh0dXJlOsIBChkKBXNjb3JlEgZsb2dpdHMiCElkZW50aXR5EghyZXJhbmtlcioSCgEBEAFCBXNjb3JlSgQAAFBAWiEKCWlucHV0X2lkcxIUChIIBxIOCgIIAQoIEgZ0b2tlbnNaJgoOYXR0ZW50aW9uX21hc2sSFAoSCAcSDgoCCAEKCBIGdG9rZW5zWiYKDnRva2VuX3R5cGVfaWRzEhQKEggHEg4KAggBCggSBnRva2Vuc2IUCgZsb2dpdHMSCgoICAESBAoCCAFCAhAN";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Idle_unload_refuses_while_inference_is_running_and_the_session_reloads_on_next_use(bool embedding)
    {
        string root = Directory.CreateTempSubdirectory("parux-onnx-lifetime-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(root, "model.onnx"),
                Convert.FromBase64String(embedding ? EmbeddingModel : RerankerModel));
            File.WriteAllLines(Path.Combine(root, "vocab.txt"),
                new[] { "[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]", "query", "document" });

            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int hooks = 0;
            void InferenceReady()
            {
                if (Interlocked.Increment(ref hooks) != 1) return;
                entered.SetResult();
                if (!release.Wait(Timeout))
                    throw new TimeoutException("Test did not release its inference lease.");
            }

            if (embedding)
            {
                using var engine = new EmbeddingService(root, InferenceReady) { ThreadLimit = 1 };
                await VerifyLifetime(
                    () => engine.TryEmbed("query"), engine.UnloadIfIdle, () => engine.IsLoaded, entered.Task, release,
                    vector =>
                    {
                        Assert.NotNull(vector);
                        Assert.Equal(EmbeddingService.Dimensions, vector.Length);
                        Assert.All(vector, x => Assert.Equal(1 / MathF.Sqrt(EmbeddingService.Dimensions), x, 6));
                    });
            }
            else
            {
                using var engine = new RerankerService(root, InferenceReady);
                await VerifyLifetime(
                    () => engine.TryScore("query", "document"), engine.UnloadIfIdle, () => engine.IsLoaded,
                    entered.Task, release, score => Assert.Equal(3.25f, score));
            }
            Assert.Equal(2, hooks);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyLifetime<T>(
        Func<T> infer, Func<TimeSpan, bool> unload, Func<bool> isLoaded, Task entered,
        ManualResetEventSlim release, Action<T> verifyResult)
    {
        using var worker = new CancellationTokenSource(Timeout);
        Task<T> inference = Task.Run(infer, worker.Token);
        try
        {
            await entered.WaitAsync(worker.Token);
            Assert.True(isLoaded());
            Assert.False(unload(TimeSpan.Zero));
            Assert.True(isLoaded());
        }
        finally
        {
            release.Set();
            // Always join the inference before disposing its native session, even on assertion failure.
            await inference;
        }

        verifyResult(await inference);
        Assert.False(unload(TimeSpan.FromHours(1)));
        Assert.True(unload(TimeSpan.Zero));
        Assert.False(isLoaded());
        Assert.False(unload(TimeSpan.Zero));
        verifyResult(infer());
        Assert.True(isLoaded());
    }
}
