using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyLocalCompletionTranslationTests
{
    [Theory]
    [InlineData("""{"choices":[{"message":{"content":"good"}}]}""", "good")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":""},"finish_reason":"stop"}]}""", "")]
    [InlineData("""{"choices":[{"message":{"content":"\uD83C\uDF19"},"index":null}]}""", "🌙")]
    public void Valid_assistant_text_including_an_explicit_empty_completion_survives(string payload, string text)
    {
        LocalApiCompletionResult result = LocalApiServerService.TranslateChatToLegacy(payload);
        Assert.Equal(200, result.StatusCode);
        using var document = JsonDocument.Parse(result.Body);
        Assert.Equal("text_completion", document.RootElement.GetProperty("object").GetString());
        var choice = Assert.Single(document.RootElement.GetProperty("choices").EnumerateArray());
        Assert.Equal(text, choice.GetProperty("text").GetString());
        Assert.Equal(0, choice.GetProperty("index").GetInt32());
    }

    [Fact]
    public void Multiple_valid_choices_keep_exact_order_indices_and_existing_envelope_metadata()
    {
        const string payload = """
            {"id":"fixture","created":4,"model":"logical","choices":[
              {"index":8,"message":{"content":"first","extensions":{"content":"irrelevant"}},"finish_reason":"stop"},
              {"index":3,"message":{"content":"second"},"finish_reason":"length"}],
             "usage":{"prompt_tokens":12,"completion_tokens":9}}
            """;
        var result = LocalApiServerService.TranslateChatToLegacy(payload);
        Assert.Equal(LocalApiOutcome.Ok, result.Outcome);
        using var document = JsonDocument.Parse(result.Body);
        var root = document.RootElement;
        Assert.Equal("fixture", root.GetProperty("id").GetString());
        Assert.Equal(4, root.GetProperty("created").GetInt32());
        Assert.Equal("logical", root.GetProperty("model").GetString());
        Assert.Equal(12, root.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
        Assert.Collection(root.GetProperty("choices").EnumerateArray(),
            first => { Assert.Equal(8, first.GetProperty("index").GetInt32()); Assert.Equal("first", first.GetProperty("text").GetString()); },
            second => { Assert.Equal(3, second.GetProperty("index").GetInt32()); Assert.Equal("length", second.GetProperty("finish_reason").GetString()); });
    }

    [Theory]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{}]}""")]
    [InlineData("""{"choices":[null]}""")]
    [InlineData("""{"choices":[{"message":[]}]}""")]
    [InlineData("""{"choices":[{"message":{"content":null}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":{"text":"fixture-private"}}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"fixture-private","Content":"different"}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"first","content":"fixture-private"}}]}""")]
    [InlineData("""{"choices":[{"message":{"role":"tool","content":"fixture-private"}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"\uD800"}}]}""")]
    [InlineData("""{"choices":[{"index":-1,"message":{"content":"fixture-private"}}]}""")]
    [InlineData("""{"choices":[{"index":"0","message":{"content":"fixture-private"}}]}""")]
    [InlineData("""{"choices":[{"index":1,"message":{"content":"first"}},{"message":{"content":"fixture-private"}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"first"}},{"message":{"content":13}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"fixture-private"},"finish_reason":[]}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"fixture-private"}}],"error":{"message":"fixture-private"}}""")]
    public void Unrepresentable_provider_success_is_a_fixed_502_not_partial_or_invented_text(string payload)
    {
        LocalApiCompletionResult result = LocalApiServerService.TranslateChatToLegacy(payload);
        Assert.Equal(LocalApiOutcome.UpstreamFailure, result.Outcome);
        Assert.Equal(502, result.StatusCode);
        Assert.DoesNotContain("fixture-private", result.Body);
        using var document = JsonDocument.Parse(result.Body);
        Assert.True(document.RootElement.GetProperty("error").TryGetProperty("message", out _));
    }
}
