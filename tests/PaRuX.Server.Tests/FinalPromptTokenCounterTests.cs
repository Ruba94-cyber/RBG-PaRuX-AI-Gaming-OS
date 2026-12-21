using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class FinalPromptTokenCounterTests
{
    [Fact]
    public async Task Direct_engine_final_prompt_is_counted_even_when_mcp_tools_are_available()
    {
        var engine = new PromptCountingEngine(8_100);
        LocalInferenceChatPreparation preparation = Preparation(engine);
        var request = new ChatCompletionRequest
        {
            PreferLowLatency = true,
            Messages = new List<ChatCompletionMessage>
            {
                new() { Role = "system", Content = "The tool cycle already ran; this is the direct engine input." },
                new() { Role = "tool", Content = new string('x', 10_000) }
            }
        };
        JsonArray tools = ToolSchemas();
        int? count = await ChatProxyService.CountDirectRenderedPromptAsync(
            request,
            tools,
            preparation,
            CancellationToken.None);

        Assert.Equal(8_100, count);
        Assert.Equal(1, engine.CountCalls);

        LocalInferenceRequest streamed = LocalInferenceChatBridge.BuildEngineRequest(preparation, request, stream: true);
        Assert.NotNull(engine.LastRequest);
        LocalInferenceRequest counted = engine.LastRequest!;
        Assert.Equal(streamed.ModelVariantId, counted.ModelVariantId);
        Assert.Equal(streamed.Messages, counted.Messages);
        Assert.Equal(streamed.MaxOutputTokens, counted.MaxOutputTokens);
        Assert.Equal(streamed.Temperature, counted.Temperature);
        Assert.Equal(streamed.Workload, counted.Workload);
        Assert.Equal(streamed.EnableThinking, counted.EnableThinking);
        Assert.Equal(streamed.StructuredOutput, counted.StructuredOutput);
        Assert.False(counted.Stream);
        Assert.Equal(10_000, counted.Messages[^1].Content.Length);
        Assert.Equal(4_224, counted.MaxOutputTokens);
        Assert.True(counted.EnableThinking);
    }

    [Theory]
    [InlineData(LocalInferenceEngineRegistry.WindowsMlGenAiId, 512, 64, 64)]
    [InlineData(LocalInferenceEngineRegistry.ExLlamaV3Id, 25, null, 25)]
    [InlineData(LocalInferenceEngineRegistry.WindowsMlGenAiId, 1, null, 1)]
    [InlineData(LocalInferenceEngineRegistry.ExLlamaV3Id, 1, 64, 64)]
    [InlineData(LocalInferenceEngineRegistry.WindowsMlGenAiId, 6000, null, 4224)]
    [InlineData(LocalInferenceEngineRegistry.ExLlamaV3Id, null, null, 4224)]
    public async Task Verified_tokenization_and_actual_direct_dispatch_share_the_effective_output_cap(
        string engineId, int? legacy, int? modern, int expected)
    {
        var engine = new PromptCountingEngine(12, engineId);
        var preparation = Preparation(engine);
        ChatCompletionRequest request = new()
        {
            MaxTokens = legacy, MaxCompletionTokens = modern,
            Messages = [new() { Role = "user", Content = "Complete only this turn." }]
        };
        Assert.Equal(12, await ChatProxyService.CountDirectRenderedPromptAsync(request, [], preparation, default));
        var count = Assert.IsType<LocalInferenceRequest>(engine.LastRequest);
        var dispatched = LocalInferenceChatBridge.BuildEngineRequest(preparation, request, stream: true);
        Assert.Equal(expected, count.MaxOutputTokens);
        Assert.Equal(expected, dispatched.MaxOutputTokens);
        Assert.Equal(dispatched with { Stream = false, Messages = count.Messages }, count);
        Assert.Equal(dispatched.Messages, count.Messages);
        Assert.Equal(legacy, request.MaxTokens);
        Assert.Equal(modern, request.MaxCompletionTokens);
    }

    [Theory]
    [InlineData(5500, null, 1276, true)]
    [InlineData(5500, null, 1277, false)]
    [InlineData(5500, 64, 4476, true)]
    [InlineData(5500, 64, 4477, false)]
    [InlineData(8192, 6000, 2192, true)]
    [InlineData(8192, 6000, 2193, false)]
    public async Task Direct_known_window_reserves_actual_cap_without_weakening_existing_fallback_budget(
        int window, int? requested, int measuredInput, bool fits)
    {
        var engine = new PromptCountingEngine(measuredInput);
        var preparation = Preparation(engine);
        ChatCompletionRequest request = new()
        {
            MaxCompletionTokens = requested,
            Messages = [new() { Role = "user", Content = new string('x', 4100) }]
        };
        Task<PaRuX.Intelligence.ConversationWindowPlanner.WindowPlan?> Plan() =>
            ChatProxyService.FitConversationWindowCoreAsync(request, [], null, window, directEngine: true,
                (_, _) => throw new InvalidOperationException("Do not price direct Chat on a different tokenizer."),
                token => ChatProxyService.CountDirectRenderedPromptAsync(request, [], preparation, token), default,
                directOutputCap: LocalInferenceChatBridge.EffectiveDirectOutputCap(preparation, request));

        if (fits) Assert.NotNull(await Plan());
        else await Assert.ThrowsAsync<PromptExceedsContextException>(Plan);
        Assert.True(engine.CountCalls > 0);
        Assert.Equal(requested is >= 1 and < 4224 ? requested.Value : 4224, engine.LastRequest!.MaxOutputTokens);
    }

    [Fact]
    public async Task No_known_window_does_not_invent_direct_token_evidence()
    {
        var engine = new PromptCountingEngine(100);
        var preparation = Preparation(engine);
        ChatCompletionRequest request = new()
        {
            Messages = [new() { Role = "user", Content = "Unknown resident window." }]
        };
        Assert.Null(await ChatProxyService.FitConversationWindowCoreAsync(request, [], null, 0, directEngine: true,
            (_, _) => throw new InvalidOperationException("No tokenizer is expected."),
            token => ChatProxyService.CountDirectRenderedPromptAsync(request, [], preparation, token), default,
            directOutputCap: LocalInferenceChatBridge.EffectiveDirectOutputCap(preparation, request)));
        Assert.Equal(0, engine.CountCalls);
    }

    [Fact]
    public async Task Known_window_with_no_direct_input_headroom_refuses_before_tokenizer()
    {
        var engine = new PromptCountingEngine(15);
        var preparation = Preparation(engine);
        ChatCompletionRequest request = new() { Messages = [new() { Role = "user", Content = "Short." }] };
        await Assert.ThrowsAsync<PromptExceedsContextException>(() =>
            ChatProxyService.FitConversationWindowCoreAsync(request, [], null, 4224, directEngine: true,
                (_, _) => throw new InvalidOperationException("No tokenizer is expected."),
                token => ChatProxyService.CountDirectRenderedPromptAsync(request, [], preparation, token), default,
                directOutputCap: LocalInferenceChatBridge.EffectiveDirectOutputCap(preparation, request)));
        Assert.Equal(0, engine.CountCalls);
    }

    [Fact]
    public async Task Direct_exact_count_preserves_cancellation_without_relabeling_it_as_unknown()
    {
        var engine = new PromptCountingEngine(30);
        var preparation = Preparation(engine);
        ChatCompletionRequest request = new()
        {
            MaxCompletionTokens = 64,
            Messages = [new() { Role = "user", Content = "Cancelled." }]
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChatProxyService.CountDirectRenderedPromptAsync(request, [], preparation, new CancellationToken(true)));
        Assert.Equal(0, engine.CountCalls);
    }

    private static LocalInferenceChatPreparation Preparation(PromptCountingEngine engine)
    {
        var selection = new LocalInferenceEngineSelection(
            engine,
            new ManagedModelVariantIdentity("test-model", "rev-1", "q4", ManagedModelFormat.Gguf, "Q4_K_M", "model.gguf"),
            new RuntimeEngineRaceEvidenceRecord(),
            "test-selection");
        return new LocalInferenceChatPreparation(
            selection,
            "chat",
            new AdaptiveReasoningPolicy.Decision("balanced", 128, 1),
            null);
    }

    private static JsonArray ToolSchemas() => new()
    {
        new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "lookup",
                ["description"] = "Look up a source.",
                ["parameters"] = new JsonObject { ["type"] = "object" }
            }
        }
    };

    private sealed class PromptCountingEngine(int tokenCount, string engineId = "prompt-counter-test") : ILocalInferenceEngine, ILocalInferencePromptTokenCounter
    {
        public LocalInferenceEngineDescriptor Descriptor { get; } = new(
            engineId,
            "Prompt Counter Test",
            EngineImplementationState.Integrated,
            new HashSet<ManagedModelFormat> { ManagedModelFormat.Gguf },
            LocalInferenceCapabilities.Text | LocalInferenceCapabilities.ToolCalling,
            new HashSet<string>(),
            PaRuXManaged: false,
            SupportsManagedUpdates: false);

        public LocalInferenceRequest? LastRequest { get; private set; }
        public int CountCalls { get; private set; }
        public Task<LocalInferenceEngineStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LocalInferenceEngineStatus(Descriptor.Id, true, true, "test", "variant"));
        public Task EnsureReadyAsync(string modelVariantId, CancellationToken cancellationToken) => Task.CompletedTask;
        public IAsyncEnumerable<LocalInferenceChunk> StreamAsync(LocalInferenceRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This test exercises counting only.");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<int> CountPromptTokensAsync(LocalInferenceRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastRequest = request;
            CountCalls++;
            return Task.FromResult(tokenCount);
        }
    }

}
