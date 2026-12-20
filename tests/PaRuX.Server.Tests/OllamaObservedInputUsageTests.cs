using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaObservedInputUsageTests
{
    private const string Model = "parux-main";
    private const string TinyImage = "iVBORw0KGgo="; // MIME-only signature for translation, never sent to a provider.

    [Theory]
    [InlineData(true, "text", 0, null)]
    [InlineData(false, "text", 0, null)]
    [InlineData(false, "text", 7, 7)]
    [InlineData(true, "whitespace", 0, 0)]
    [InlineData(false, "whitespace", 0, 0)]
    [InlineData(false, "empty", 0, 0)]
    [InlineData(false, "image only", 0, 0)]
    [InlineData(false, "text and image", 0, null)]
    [InlineData(false, "earlier text only", 0, 0)]
    [InlineData(false, "text", null, null)]
    public async Task Native_replies_cannot_certify_zero_input_for_nonblank_translated_user_text(bool generate,
        string kind, int? providerPrompt, int? exactPrompt)
    {
        JsonObject native = Request(generate, kind);
        string translated = OllamaCompatibilityEndpoints.TranslateCompletionRequest(native, Model, generate,
            allowManagedReasoningReplay: false, out bool replay, out bool observedInput);
        Assert.False(replay);
        Assert.Equal(kind is "text" or "text and image", observedInput);
        Assert.False(JsonNode.Parse(translated)!["stream"]!.GetValue<bool>());
        const string text = "untouched reply";
        string counters = Usage(providerPrompt);
        string body = """{"choices":[{"index":0,"message":{"role":"assistant","content":"untouched reply"},"finish_reason":"stop"}],"usage":"""
            + counters + "}";
        string buffered = OllamaCompatibilityEndpoints.FrameWithStructuredFormat(
            Model, "fixture", body, generate, false, false, null, null, OllamaStructuredFormat.None, observedInput);
        using var bufferedDoc = JsonDocument.Parse(buffered);
        Assert.Equal(text, Text(bufferedDoc.RootElement, generate));
        AssertTerminal(bufferedDoc.RootElement, exactPrompt);

        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, Model, generate, false, false, null,
            observedUserInput: observedInput);
        const string header = """{"id":"receipt","model":"provider-model","choices":[{"index":0,"delta":{"content":"untouched reply"}}]}""";
        const string finish = """{"id":"receipt","model":"provider-model","choices":[{"index":0,"finish_reason":"stop"}]}""";
        string terminal = """{"id":"receipt","model":"provider-model","choices":[],"usage":""" + counters + "}";
        await translator.WriteAsync(Encoding.UTF8.GetBytes($"data: {header}\n\ndata: {finish}\n\ndata: {terminal}\n\ndata: [DONE]\n\n"));
        await translator.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var fragment = JsonDocument.Parse(lines[0]);
        Assert.Equal(text, Text(fragment.RootElement, generate));
        using var ndjsonTerminal = JsonDocument.Parse(lines[1]);
        AssertTerminal(ndjsonTerminal.RootElement, exactPrompt);
    }

    [Fact]
    public async Task Valid_tool_proposal_and_completion_count_survive_impossible_prompt_usage()
    {
        const string model = "parux-main";
        const string tools = """{"index":0,"id":"call_hint","type":"function","function":{"name":"hint","arguments":"{}"}}""";
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "hint" };
        const string message = """{"role":"assistant","content":"","tool_calls":[ """ + tools + "]}";
        string body = """{"choices":[{"index":0,"finish_reason":"tool_calls","message":""" + message + "}],\"usage\":" + Usage(0) + "}";
        string buffered = OllamaCompatibilityEndpoints.FrameWithStructuredFormat(
            model, "fixture", body, false, false, false, null, allowed, OllamaStructuredFormat.None, observedUserInput: true);
        using var bufferedDoc = JsonDocument.Parse(buffered);
        AssertToolFrame(bufferedDoc.RootElement);

        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, model, false, false, false, null, offeredTools: allowed,
            observedUserInput: true);
        const string delta = """{"id":"receipt","choices":[{"index":0,"delta":{"tool_calls":[""" + tools + "]}}]}";
        const string finish = """{"id":"receipt","choices":[{"index":0,"finish_reason":"tool_calls"}]}""";
        string terminal = """{"id":"receipt","choices":[],"usage":""" + Usage(0) + "}";
        await translator.WriteAsync(Encoding.UTF8.GetBytes($"data: {delta}\n\ndata: {finish}\n\ndata: {terminal}\n\ndata: [DONE]\n\n"));
        await translator.WriteDoneAsync(CancellationToken.None);
        using var streamed = JsonDocument.Parse(output.ToArray());
        AssertToolFrame(streamed.RootElement);

        static void AssertToolFrame(JsonElement root)
        {
            Assert.Equal("tool_calls", root.GetProperty("done_reason").GetString());
            var call = Assert.Single(root.GetProperty("message").GetProperty("tool_calls").EnumerateArray());
            Assert.Equal("hint", call.GetProperty("function").GetProperty("name").GetString());
            Assert.Equal(3, root.GetProperty("eval_count").GetInt32());
            Assert.Null(Counter(root, "prompt_eval_count"));
            Assert.Null(Counter(root, "prompt_eval_cached_count"));
        }
    }

    private static void AssertTerminal(JsonElement root, int? expectedPrompt)
    {
        Assert.True(root.GetProperty("done").GetBoolean());
        Assert.Equal("stop", root.GetProperty("done_reason").GetString());
        Assert.Equal(3, root.GetProperty("eval_count").GetInt32());
        Assert.Equal(expectedPrompt, Counter(root, "prompt_eval_count"));
        Assert.Equal(expectedPrompt.HasValue ? 0 : (int?)null, Counter(root, "prompt_eval_cached_count"));
    }

    private static int? Counter(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement value) ? value.GetInt32() : null;

    internal static string Usage(int? prompt) => prompt is int count
        ? "{\"prompt_tokens\":" + count + ",\"completion_tokens\":3,\"total_tokens\":" + (count + 3)
            + ",\"prompt_tokens_details\":{\"cached_tokens\":0}}"
        : """{"completion_tokens":3}""";

    private static string? Text(JsonElement root, bool generate) => generate ? root.GetProperty("response").GetString()
        : root.GetProperty("message").GetProperty("content").GetString();

    private static JsonObject Request(bool generate, string kind)
    {
        string input = kind switch { "text" or "text and image" => "Esamina questo.", "whitespace" => " \t\n ", _ => "" };
        if (generate) return new() { ["model"] = Model, ["prompt"] = input };
        var user = new JsonObject { ["role"] = "user", ["content"] = input };
        if (kind is "image only" or "text and image") user["images"] = new JsonArray(JsonValue.Create(TinyImage));
        return new()
        {
            ["model"] = Model,
            ["messages"] = kind == "earlier text only"
                ? new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Discardable history." },
                    new JsonObject { ["role"] = "assistant", ["content"] = "Earlier answer." }, user)
                : new JsonArray(user)
        };
    }
}
