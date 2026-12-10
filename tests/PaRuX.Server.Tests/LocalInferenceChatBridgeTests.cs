using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalInferenceChatBridgeTests
{
    [Fact]
    public void Ordinary_chat_maps_to_chat_workload()
    {
        ChatCompletionRequest request = Request("Ciao, spiegami in breve come funziona questo modello.");

        Assert.Equal("chat", LocalInferenceChatBridge.InferWorkload(request, hasRetrievalContext: false));
    }

    [Fact]
    public void Coding_prompt_maps_to_coding_even_when_retrieval_is_present()
    {
        ChatCompletionRequest request = Request("Implementa e testa questo refactor C# nel repository.");

        Assert.Equal("coding", LocalInferenceChatBridge.InferWorkload(request, hasRetrievalContext: true));
    }

    [Fact]
    public void Retrieval_turn_maps_to_long_context_when_not_coding()
    {
        ChatCompletionRequest request = Request("Riassumi i documenti che hai trovato per questa domanda.");

        Assert.Equal("long-context", LocalInferenceChatBridge.InferWorkload(request, hasRetrievalContext: true));
    }

    [Fact]
    public void Low_latency_chat_keeps_minimum_visible_output_budget()
    {
        var reasoning = new AdaptiveReasoningPolicy.Decision("minimal", 0, 0.1);

        Assert.Equal(4096, LocalInferenceChatBridge.RecommendMaxOutputTokens("chat", reasoning));
    }

    [Fact]
    public void Coding_budget_includes_reasoning_headroom()
    {
        var reasoning = new AdaptiveReasoningPolicy.Decision("high", 4096, 0.8);

        Assert.Equal(12_288, LocalInferenceChatBridge.RecommendMaxOutputTokens("coding", reasoning));
    }

    [Fact]
    public void Output_budget_is_bounded_even_for_extreme_reasoning_request()
    {
        var reasoning = new AdaptiveReasoningPolicy.Decision("xhigh", 100_000, 1.0);

        Assert.Equal(24_576, LocalInferenceChatBridge.RecommendMaxOutputTokens("long-context", reasoning));
    }

    [Fact]
    public void Unknown_workload_fails_closed()
    {
        var reasoning = new AdaptiveReasoningPolicy.Decision("minimal", 0, 0.1);

        Assert.Throws<InvalidDataException>(() =>
            LocalInferenceChatBridge.RecommendMaxOutputTokens("unsupported", reasoning));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("missing", false)]
    [InlineData("duplicate", false)]
    [InlineData("error", false)]
    [InlineData("wrong-engine", false)]
    [InlineData("exl3-exact", true)]
    [InlineData("exl3-legacy", false)]
    [InlineData("cancelled", false)]
    public async Task Managed_bridge_only_emits_exact_owned_worker_usage_before_done(string mode, bool emitsUsage)
    {
        using var cancellation = new CancellationTokenSource();
        var variant = new ManagedModelVariantIdentity("fixture", "rev", "onnx", ManagedModelFormat.Onnx, "test", "fixture.onnx");
        string engineId = mode switch
        {
            "wrong-engine" => "unrelated-fixture",
            "exl3-exact" or "exl3-legacy" => LocalInferenceEngineRegistry.ExLlamaV3Id,
            _ => LocalInferenceEngineRegistry.WindowsMlGenAiId
        };
        var engine = new FixtureEngine(engineId, variant.StableKey, mode, cancellation);
        var process = new LocalAiProcessManager(0);
        await using var coordinator = new LocalInferenceEngineCoordinator(new ModelDownloadService(),
            new LocalInferenceEngineRegistry(), process, new ExLlamaV3ManagedPackService(),
            new RuntimeEngineRaceEvidenceStore("unused-fixture-race.json"));
        var bridge = new LocalInferenceChatBridge(coordinator, new LocalRuntimeService(null!, process, null!));
        var selection = new LocalInferenceEngineSelection(engine, variant,
            new RuntimeEngineRaceEvidenceRecord
            {
                Request = new RuntimeEngineRaceRequest("fixture", variant, engineId, variant, "chat", true, null, null)
            }, "fixture");
        var preparation = new LocalInferenceChatPreparation(selection, "chat",
            new AdaptiveReasoningPolicy.Decision("minimal", 0, 0.1), null);
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = body;
        Task<LocalInferenceChatStreamResult> request = bridge.StreamAsync(preparation, Request("Hello"),
            context.Response, cancellation.Token);

        if (mode == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        else
            Assert.Equal(mode != "error", (await request).Completed);

        string[] frames = Encoding.UTF8.GetString(body.ToArray()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("data: ", frames[0]);
        Assert.Contains("fixture text", frames[0]);
        if (mode == "cancelled")
        {
            Assert.Single(frames);
            return;
        }
        Assert.Equal("data: [DONE]", frames[^1]);
        if (emitsUsage)
        {
            Assert.Equal(3, frames.Length);
            using JsonDocument usageFrame = JsonDocument.Parse(frames[1]["data: ".Length..]);
            Assert.Empty(usageFrame.RootElement.GetProperty("choices").EnumerateArray());
            JsonElement usage = usageFrame.RootElement.GetProperty("usage");
            Assert.Equal(41, usage.GetProperty("prompt_tokens").GetInt32());
            Assert.Equal(3, usage.GetProperty("completion_tokens").GetInt32());
            Assert.Equal(44, usage.GetProperty("total_tokens").GetInt64());
        }
        else
        {
            Assert.DoesNotContain(frames, frame => frame.Contains("\"usage\"", StringComparison.Ordinal));
            if (mode == "error") Assert.Contains(frames, frame => frame.Contains("\"error\"", StringComparison.Ordinal));
        }
    }

    private sealed class FixtureEngine(string engineId, string variantId, string mode, CancellationTokenSource cancellation)
        : ILocalInferenceEngine
    {
        public LocalInferenceEngineDescriptor Descriptor { get; } = new(engineId, "Fixture",
            EngineImplementationState.Integrated, new HashSet<ManagedModelFormat> { ManagedModelFormat.Onnx },
            LocalInferenceCapabilities.Text, new HashSet<string>(), PaRuXManaged: true, SupportsManagedUpdates: false);

        public Task<LocalInferenceEngineStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LocalInferenceEngineStatus(engineId, true, true, null, variantId));

        public Task EnsureReadyAsync(string modelVariantId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async IAsyncEnumerable<LocalInferenceChunk> StreamAsync(LocalInferenceRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new LocalInferenceChunk("fixture text", null, Completed: false);
            await Task.Yield();
            string fields = mode switch
            {
                "missing" => "",
                "duplicate" => ""","promptTokens":40,"promptTokens":41,"generatedTokens":3""",
                _ => ""","promptTokens":41,"generatedTokens":3"""
            };
            var evt = WindowsMlGenAiProtocol.ParseWorkerEvent(
                "{\"apiVersion\":4,\"id\":\"fixture\",\"type\":\"done\"" + fields + "}",
                allowOptionalCompletionUsage: true);
            OwnedChatTokenUsage? usage = mode.StartsWith("exl3-", StringComparison.Ordinal)
                ? ExLlamaV3LocalInferenceEngine.ParseWorkerEvent(
                    "{\"apiVersion\":2,\"id\":\"fixture\",\"type\":\"done\",\"promptTokens\":41,\"generatedTokens\":3"
                    + (mode == "exl3-exact" ? ""","completionUsage":{"promptTokens":41,"completionTokens":3}""" : "")
                    + "}").GetCompletionUsage("fixture", request.MaxOutputTokens)
                : evt.GetCompletionUsage("fixture", request.MaxOutputTokens);
            if (mode == "cancelled") cancellation.Cancel();
            yield return new LocalInferenceChunk(null, null, Completed: true,
                Error: mode == "error" ? "The fixture failed." : null)
            {
                OwnedUsage = usage
            };
        }
    }

    private static ChatCompletionRequest Request(string prompt) => new()
    {
        Messages = new List<ChatCompletionMessage>
        {
            new() { Role = "user", Content = prompt }
        }
    };
}
