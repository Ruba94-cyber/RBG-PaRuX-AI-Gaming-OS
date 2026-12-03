using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("OverheadBenchmarkSerial")]
public sealed class ProviderReasoningPayloadTests
{
    private const string PositiveOnlyTemplate =
        "{%- if enable_thinking is defined and enable_thinking is false %}\n" +
        "{%- set resolved_reasoning_effort = reasoning_effort|default('xhigh') %}\n" +
        "{%- if resolved_reasoning_effort not in ('xhigh', 'medium', 'low') %}\n" +
        "{{- raise_exception('Unexpected reasoning effort ' ~ reasoning_effort) }}";

    [Fact]
    public async Task PrepareProviderPayloadAsync_disables_thinking_and_does_not_upgrade_minimal_to_low_for_trivial_greeting()
    {
        ChatProxyService proxy = CreateProxy();
        var fast = Greeting(preferLowLatency: true);
        JsonObject fastPayload = await PrepareAsync(proxy, fast, PositiveOnlyTemplate);
        AssertThinkingOff(fastPayload);
        Assert.False(fastPayload["chat_template_kwargs"]!.AsObject().ContainsKey("reasoning_effort"));

        var ordinary = Greeting(preferLowLatency: false);
        AssertThinkingOff(await PrepareAsync(proxy, ordinary, PositiveOnlyTemplate));

        const string templateWithNone =
            "{%- if enable_thinking is defined %}\n" +
            "{%- if reasoning_effort not in ('none', 'low', 'medium', 'high') %}{{- raise_exception('bad') }}";
        JsonObject none = await PrepareAsync(proxy, fast, templateWithNone);
        AssertThinkingOff(none);
        Assert.Equal("none", none["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unknown_template_keeps_canonical_minimal_and_does_not_invent_compatibility()
    {
        JsonObject payload = await PrepareAsync(CreateProxy(), Greeting(preferLowLatency: true), null);
        AssertThinkingOff(payload);
        Assert.Equal("minimal", payload["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_positive_reasoning_wins_over_adaptive_latency_and_small_token_cap(bool templateToggle)
    {
        ChatCompletionRequest request = Greeting(preferLowLatency: true);
        if (templateToggle)
        {
            using var kwargs = JsonDocument.Parse("""{"enable_thinking":true,"fixture":"kept"}""");
            request.ChatTemplateKwargs = kwargs.RootElement.Clone();
        }
        else request.ReasoningEffort = "medium";
        request.MaxTokens = 128;
        JsonObject payload = await PrepareAsync(CreateProxy(), request, PositiveOnlyTemplate);

        Assert.True(payload["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal("medium", payload["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
        Assert.Equal(2048, payload["thinking_budget_tokens"]!.GetValue<int>());
        Assert.False(payload.ContainsKey("reasoning_budget"));
        if (templateToggle)
            Assert.Equal("kept", payload["chat_template_kwargs"]!["fixture"]!.GetValue<string>());
    }

    private static void AssertThinkingOff(JsonObject payload)
    {
        Assert.Equal(0, payload["reasoning_budget"]!.GetValue<int>());
        Assert.Equal(0, payload["thinking_budget_tokens"]!.GetValue<int>());
        Assert.False(payload["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
    }

    private static ChatCompletionRequest Greeting(bool preferLowLatency) => new()
    {
        PreferLowLatency = preferLowLatency,
        Messages = [new ChatCompletionMessage { Role = "user", Content = "ciao" }]
    };

    private static ChatProxyService CreateProxy()
    {
        var process = new LocalAiProcessManager(0);
        var runtime = new LocalRuntimeService(null!, process, null!);
        return new ChatProxyService(runtime, null!, null!, null!, null!, null!, null!, new ModelDownloadService(), process, null!);
    }

    private static async Task<JsonObject> PrepareAsync(ChatProxyService proxy, ChatCompletionRequest request, string? template)
    {
        // Non-network transport: exercise the real /props reader/parser with no listener,
        // native attestation override, model provider, or external request.
        using var handler = new InProcessProps(template);
        using var client = new HttpClient(handler);
        string endpoint = "http://fixture.invalid/" + Guid.NewGuid().ToString("N");
        JsonObject payload = await proxy.PrepareProviderPayloadAsync(request, stream: true, CancellationToken.None,
            ct => ReasoningEffortCompatibility.GetCompatibilityAsync(client, endpoint, ct));
        Assert.Equal(1, handler.Requests);
        return payload;
    }

    private sealed class InProcessProps(string? template) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/props", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(template == null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { chat_template = template }))
            });
        }
    }
}
