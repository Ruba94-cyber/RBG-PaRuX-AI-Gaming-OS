using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AnthropicPromptCacheReadTests
{
    private const string Reply = """{"id":"chatcmpl-fixture","model":"provider-model","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"fixture answer"}}],"usage":{"prompt_tokens":40,"completion_tokens":9,"total_tokens":49,"prompt_tokens_details":{"cached_tokens":8}}}""";

    [Theory]
    [InlineData(0, 40)]
    [InlineData(8, 32)]
    [InlineData(40, 0)]
    public async Task MapsOnlyExplicitCanonicalCacheRead(int cached, int uncached)
    {
        string reply = Reply.Replace("\"cached_tokens\":8", $"\"cached_tokens\":{cached}");
        var result = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToAnthropicForTest(reply, await Evidence(reply));
        Assert.Equal(uncached, result["usage"]!["input_tokens"]!.GetValue<int>());
        Assert.Equal(cached, result["usage"]!["cache_read_input_tokens"]!.GetValue<int>());
        Assert.Equal(9, result["usage"]!["output_tokens"]!.GetValue<int>());
        Assert.False(((JsonObject)result["usage"]!).ContainsKey("cache_creation_input_tokens"));
        Assert.Equal("fixture answer", result["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("end_turn", result["stop_reason"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("\"cached_tokens\":8", "\"cached_tokens\":41")]
    [InlineData("\"cached_tokens\":8", "\"cached_tokens\":-1")]
    [InlineData("\"cached_tokens\":8", "\"cached_tokens\":8,\"cached_tokens\":8")]
    [InlineData("\"cached_tokens\":8", "\"cached_tokens\":8,\"Cached_Tokens\":8")]
    [InlineData("\"cached_tokens\":8", "\"cached_tokens\":null")]
    [InlineData("\"cached_tokens\":8", "\"future_metric\":8")]
    [InlineData("\"total_tokens\":49", "\"total_tokens\":48")]
    [InlineData("\"id\":\"chatcmpl-fixture\",", "")]
    [InlineData("\"id\":\"chatcmpl-fixture\",", "\"ID\":\"chatcmpl-other\",\"id\":\"chatcmpl-fixture\",")]
    [InlineData("provider-model", "unexpected-model")]
    [InlineData("\"index\":0", "\"index\":1")]
    [InlineData("\"content\":\"fixture answer\"", "\"content\":\"fixture answer\",\"reasoning_content\":\"hidden\"")]
    [InlineData("\"content\":\"fixture answer\"", "\"content\":\"fixture answer\",\"tool_calls\":[{}]")]
    [InlineData("\"total_tokens\":49", "\"total_tokens\":49,\"completion_tokens_details\":{\"reasoning_tokens\":2}")]
    public async Task WithholdsAmbiguousEvidence(string search, string replacement) =>
        Assert.Null(await Evidence(Reply.Replace(search, replacement)));

    [Theory]
    [InlineData("application/json", 206, null)]
    [InlineData("text/plain", 200, null)]
    [InlineData("application/json", 200, 1L)]
    [InlineData("application/json", 200, 65537L)]
    public async Task UnsupportedTransportPreservesLegacyTextAndAccounting(string type, int status, long? length)
    {
        var proof = await Evidence(Reply, type, status, length);
        Assert.Null(proof);
        var result = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToAnthropicForTest(Reply, proof);
        Assert.Equal(40, result["usage"]!["input_tokens"]!.GetValue<int>());
        Assert.Equal(9, result["usage"]!["output_tokens"]!.GetValue<int>());
        Assert.False(((JsonObject)result["usage"]!).ContainsKey("cache_read_input_tokens"));
        Assert.Equal("fixture answer", result["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnrelatedBufferedReplyCannotReuseEvidence()
    {
        var proof = await Evidence(Reply);
        Assert.NotNull(proof);
        var other = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToAnthropicForTest(
            Reply.Replace("\"prompt_tokens\":40", "\"prompt_tokens\":41"), proof);
        Assert.Equal(41, other["usage"]!["input_tokens"]!.GetValue<int>());
        Assert.False(((JsonObject)other["usage"]!).ContainsKey("cache_read_input_tokens"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OnlyBufferedMessagesOptInCarriesExactDispatchedProviderEvidence(bool anthropic, bool sameModel)
    {
        const string request = """{"model":"parux-main","messages":[{"role":"user","content":"inert text"}]}""";
        using var provider = new EchoProvider(sameModel);
        using var client = new HttpClient(provider);
        var service = new LocalApiServerService(
            new LocalRuntimeService(null!, new LocalAiProcessManager(0), new ExternalTextProviderService()),
            new FakeRoleRouter(), client, ownsRuntime: () => true);

        var result = anthropic ? await service.CompleteAnthropicBufferedAsync(request, default)
            : await service.CompleteAsync(request, default);

        Assert.Equal(1, provider.Calls);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal("parux-main", JsonNode.Parse(result.Body)!["model"]!.GetValue<string>());
        var usage = (JsonObject)LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToAnthropicForTest(
            result.Body, result.PromptCacheRead)["usage"]!;
        Assert.Equal(anthropic && sameModel ? 32 : 40, usage["input_tokens"]!.GetValue<int>());
        Assert.Equal(anthropic && sameModel, usage.ContainsKey("cache_read_input_tokens"));
    }

    private sealed class EchoProvider(bool sameModel) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            string body = await request.Content!.ReadAsStringAsync(ct);
            string dispatched = JsonNode.Parse(body)!["model"]!.GetValue<string>();
            var response = JsonNode.Parse(Reply)!;
            response["model"] = sameModel ? dispatched : "unrelated-provider-model";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response.ToJsonString(), Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task<AnthropicPromptCacheRead?> Evidence(string reply, string mediaType = "application/json",
        int status = 200, long? length = null)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(reply, Encoding.UTF8, mediaType) };
        if (length.HasValue) response.Content.Headers.ContentLength = length;
        var whole = AnthropicPromptCacheRead.Capture(response, "provider-model");
        if (whole is null) return null;
        await response.Content.LoadIntoBufferAsync();
        return await AnthropicPromptCacheRead.ObserveBufferedAsync(whole, response.Content,
            await response.Content.ReadAsStringAsync(), default, default);
    }
}
