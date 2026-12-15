using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaProviderModelUsageTests
{
    [Theory]
    [InlineData(true, "different")]
    [InlineData(false, "different")]
    [InlineData(false, "case-ambiguous")]
    [InlineData(true, "alias-only")]
    [InlineData(false, "null")]
    [InlineData(true, "invalid-unicode")]
    [InlineData(true, "whitespace")]
    [InlineData(false, "unbounded")]
    public async Task Contradictory_or_malformed_model_observation_never_recertifies_native_usage(bool generate, string kind)
    {
        string evidence = kind switch
        {
            "different" => """ "model":"other", """,
            "case-ambiguous" => """ "model":"served","Model":"other", """,
            "alias-only" => """ "Model":"served", """,
            "null" => """ "model":null, """,
            "invalid-unicode" => """ "model":"\uD800", """,
            "whitespace" => """ "model":" served ", """,
            "unbounded" => "\"model\":\"" + new string('a', 257) + "\",",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var frames = await TranslateAsync(generate, Choice(evidence), Choice(""" "model":"served", """, "second"),
            Finish, Report(""" "model":"served", """));
        Assert.Equal("first", Text(frames[0], generate));
        Assert.Equal("second", Text(frames[1], generate));
        Assert.Equal("stop", frames[2].GetProperty("done_reason").GetString());
        Assert.False(frames[2].TryGetProperty("prompt_eval_count", out _));
        Assert.False(frames[2].TryGetProperty("eval_count", out _));
    }

    [Fact]
    public async Task A_foreign_usage_envelope_cannot_be_overwritten_by_the_matching_one()
    {
        var frames = await TranslateAsync(false, Choice(""" "model":"served", """), Finish,
            Report(""" "model":"other", """), Report(""" "model":"served", """));
        Assert.Equal("first", Text(frames[0], false));
        Assert.False(frames[^1].TryGetProperty("prompt_eval_count", out _));
        Assert.False(frames[^1].TryGetProperty("eval_count", out _));
    }

    [Theory]
    [InlineData(true, "", "", "")]
    [InlineData(false, """ "model":"provider-canonical", """, "", """ "model":"provider-canonical", """)]
    [InlineData(true, "", """ "model":"provider-canonical", """, "")]
    public async Task Omitted_or_consistent_canonicalized_model_keeps_usage_with_no_heartbeat_claim(
        bool generate, string outputModel, string finishModel, string reportModel)
    {
        var frames = await TranslateAsync(generate, Choice(outputModel),
            """{"id":"completion","model":"unrelated-heartbeat","choices":[]}""",
            "{" + finishModel + Finish[1..], Report(reportModel));
        Assert.Equal("first", Text(frames[0], generate));
        Assert.Equal("requested-alias", frames[^1].GetProperty("model").GetString());
        Assert.Equal(7, frames[^1].GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(3, frames[^1].GetProperty("eval_count").GetInt32());
    }

    private const string Finish = """{"id":"completion","choices":[{"index":0,"finish_reason":"stop"}]}""";
    private static string Choice(string evidence, string value = "first") =>
        "{" + evidence + """ "id":"completion","choices":[{"index":0,"delta":{"content":""" + JsonSerializer.Serialize(value) + "}}]}";
    private static string Report(string evidence) =>
        "{" + evidence + """ "id":"completion","choices":[],"usage":{"prompt_tokens":7,"completion_tokens":3}}""";
    private static string? Text(JsonElement frame, bool generate) => generate
        ? frame.GetProperty("response").GetString()
        : frame.GetProperty("message").GetProperty("content").GetString();

    private static async Task<JsonElement[]> TranslateAsync(bool generate, params string[] events)
    {
        using var output = new MemoryStream();
        using var stream = new OllamaStreamTranslator(output, "requested-alias", generate);
        string data = string.Concat(events.Select(item => "data: " + item + "\n\n")) + "data: [DONE]\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(data));
        await stream.WriteDoneAsync(CancellationToken.None);
        return Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(text => JsonSerializer.Deserialize<JsonElement>(text)).ToArray();
    }
}
