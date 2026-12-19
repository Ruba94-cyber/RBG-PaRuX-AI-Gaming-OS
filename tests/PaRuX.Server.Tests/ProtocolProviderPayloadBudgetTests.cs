using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ProtocolProviderPayloadBudgetTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(null, 1)]
    [InlineData(null, 2)]
    [InlineData(16, 0)]
    [InlineData(16, 1)]
    [InlineData(16, 2)]
    public async Task Protocol_limit_prices_the_same_provider_payload_as_local_admission(int? runtimeCount, int shape)
    {
        JsonObject payload = BuildPayload(shape);
        string before = payload.ToJsonString();
        int limit = LocalProtocolCompatibilityEndpoints.EstimateInputTokens(payload);
        int fallback = ChatPromptBudget.EstimateMcpRoundTokens(payload);
        Assert.True(fallback > limit);
        var context = new DefaultHttpContext();
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        await LocalProtocolCompatibilityEndpoints.WriteInputTokenCountResponseAsync(context.Response, payload,
            (observed, _) =>
            {
                Assert.Equal(before, observed.ToJsonString());
                return Task.FromResult(runtimeCount);
            }, default, limit);

        bool exact = runtimeCount is > 0;
        Assert.Equal(exact ? StatusCodes.Status200OK : StatusCodes.Status413PayloadTooLarge, context.Response.StatusCode);
        Assert.Equal(exact ? "exact" : "estimated", context.Response.Headers["X-PaRuX-Token-Count"]);
        buffer.Position = 0;
        using var result = await JsonDocument.ParseAsync(buffer);
        JsonElement row = exact ? result.RootElement : result.RootElement.GetProperty("error");
        Assert.Equal(runtimeCount is > 0 ? runtimeCount.Value : fallback, row.GetProperty("input_tokens").GetInt32());
        Assert.Equal(exact, row.GetProperty("exact").GetBoolean());
        Assert.Equal(before, payload.ToJsonString());
    }

    [Fact]
    public async Task Tool_free_payload_without_fixed_fragments_keeps_the_existing_estimate()
    {
        var payload = BuildPayload(3);
        int expected = LocalProtocolCompatibilityEndpoints.EstimateInputTokens(payload);
        Assert.Equal(expected, ChatPromptBudget.EstimateMcpRoundTokens(payload));
        var context = new DefaultHttpContext();
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        await LocalProtocolCompatibilityEndpoints.WriteInputTokenCountResponseAsync(context.Response, payload,
            (_, _) => Task.FromResult<int?>(null), default, expected);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        buffer.Position = 0;
        using var result = await JsonDocument.ParseAsync(buffer);
        Assert.Equal(expected, result.RootElement.GetProperty("input_tokens").GetInt32());
    }

    private static JsonObject BuildPayload(int shape)
    {
        var payload = new JsonObject
        {
            ["model"] = "local-default",
            ["max_tokens"] = 128,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hello" }),
        };
        if (shape == 0)
            payload["tools"] = new JsonArray(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "lookup",
                    ["parameters"] = new JsonObject { ["type"] = "object" }
                }
            });
        if (shape == 1) payload["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        if (shape == 2) payload["response_format"] = new JsonObject { ["type"] = "json_object" };
        return payload;
    }
}
