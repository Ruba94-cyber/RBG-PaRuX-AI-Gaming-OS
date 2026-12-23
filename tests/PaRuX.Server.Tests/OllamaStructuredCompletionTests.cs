using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaStructuredCompletionTests
{
    [Theory]
    [InlineData(true, false, "{\"message\":\"ciao\"}")]
    [InlineData(false, false, " \n{\"message\":\"ciao\"} ")]
    [InlineData(false, true, "[1,2]")]
    [InlineData(true, true, "null")]
    public void Buffered_valid_structured_payload_keeps_exact_assistant_text(bool generate, bool schema, string text)
    {
        string native = ToNative(text, generate,
            schema ? OllamaStructuredFormat.JsonValue : OllamaStructuredFormat.JsonObject);
        using var result = JsonDocument.Parse(native);
        Assert.True(result.RootElement.GetProperty("done").GetBoolean());
        JsonElement output = generate ? result.RootElement.GetProperty("response")
            : result.RootElement.GetProperty("message").GetProperty("content");
        Assert.Equal(text, output.GetString());
    }

    [Theory]
    [InlineData(false, "not json")]
    [InlineData(true, "{\"not\":")]
    [InlineData(true, "[]")]
    [InlineData(false, "42")]
    [InlineData(false, "null")]
    [InlineData(true, "{\"x\":1,\"x\":2}")]
    [InlineData(false, "{}{}")]
    [InlineData(true, "")]
    public void Buffered_json_mode_does_not_report_invalid_or_non_object_text_as_success(bool generate, string text)
    {
        var refused = Assert.ThrowsAny<Exception>(() => ToNative(text, generate, OllamaStructuredFormat.JsonObject));
        Assert.Equal(OllamaStructuredCompletion.InvalidResult, refused.Message);
    }

    [Fact]
    public void Tool_only_proposal_does_not_need_an_invented_json_message()
    {
        const string response = """
        {"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"clock","arguments":"{}"}}]}}]}
        """;
        string native = OllamaCompatibilityEndpoints.FrameWithStructuredFormat("fixture", "2026-12-17T00:00:00Z",
            response, false, false, false, null, new HashSet<string> { "clock" }, OllamaStructuredFormat.JsonObject);
        using var result = JsonDocument.Parse(native);
        Assert.Equal("tool_calls", result.RootElement.GetProperty("done_reason").GetString());
        Assert.Equal("", result.RootElement.GetProperty("message").GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Streaming_format_guard_accepts_only_the_complete_assembled_text(bool complete)
    {
        using var destination = new MemoryStream();
        using var translator = new OllamaStreamTranslator(destination, "fixture", generate: true, false, false, null,
            requestedFormat: OllamaStructuredFormat.JsonObject);
        await SendText(translator, "{\"answer\":");
        Assert.False(translator.StructuredOutputIsComplete);
        await SendText(translator, complete ? "\"ciao\"}" : "\"ciao\"");
        await Event(translator, "[DONE]");
        Assert.Equal(complete, translator.StructuredOutputIsComplete);
        if (complete) await translator.WriteDoneAsync(CancellationToken.None);
        else await translator.WriteErrorAsync(OllamaStructuredCompletion.InvalidResult, CancellationToken.None);
        var lines = Encoding.UTF8.GetString(destination.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        using var terminal = JsonDocument.Parse(lines[^1]);
        Assert.Equal(!complete, terminal.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Structured_empty_stream_does_not_flush_headers_before_a_502_can_be_returned()
    {
        using var destination = new RecordingFlush();
        using var translator = new OllamaStreamTranslator(destination, "fixture", generate: false, false, false, null,
            requestedFormat: OllamaStructuredFormat.JsonObject);
        await Event(translator, "[DONE]");
        await translator.FlushAsync(CancellationToken.None);
        translator.Flush();
        Assert.Equal(0, destination.FlushCount);
        Assert.False(translator.WroteAnyContent);
        Assert.False(translator.StructuredOutputIsComplete);
    }

    [Fact]
    public void Oversize_prefix_cannot_be_accepted_after_overflow()
    {
        var observation = new OllamaStructuredCompletion(OllamaStructuredFormat.JsonObject);
        Assert.True(observation.Append("{}"));
        Assert.False(observation.Append(new string(' ', OllamaStructuredCompletion.MaximumCharacters)));
        Assert.False(observation.IsComplete(hasToolProposals: false));
    }

    [Fact]
    public void Plain_text_and_empty_format_retain_the_original_semantics()
    {
        Assert.Equal(OllamaStructuredFormat.None, OllamaStructuredCompletion.ForRequest(JsonValue.Create("")));
        using var plain = JsonDocument.Parse(ToNative("not JSON", true, OllamaStructuredFormat.None));
        Assert.Equal("not JSON", plain.RootElement.GetProperty("response").GetString());
    }

    [Fact]
    public void Endpoint_validates_before_its_success_terminal_and_distinguishes_already_streamed_content()
    {
        const string relative = "src/PaRuX.Server/OllamaCompatibilityEndpoints.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int format = source.IndexOf("OllamaStructuredCompletion.ForRequest(request[\"format\"])", StringComparison.Ordinal);
        int buffered = source.IndexOf("requestedTopLogprobs, offeredTools, requestedFormat, observedUserInput, duration);", format, StringComparison.Ordinal);
        int pending = source.IndexOf("if (!translator.StructuredOutputIsComplete)", buffered, StringComparison.Ordinal);
        int terminal = source.IndexOf("await translator.WriteDoneAsync(ct);", pending, StringComparison.Ordinal);
        Assert.True(format >= 0 && buffered > format && terminal > pending && pending > buffered);
        Assert.Contains("if (translator.WroteAnyContent)", source[pending..terminal]);
        Assert.Contains("Status502BadGateway", source[pending..terminal]);
    }

    private static string ToNative(string content, bool generate, OllamaStructuredFormat format)
    {
        string json = JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content } } }
        });
        return OllamaCompatibilityEndpoints.FrameWithStructuredFormat("fixture", "2026-12-17T00:00:00Z",
            json, generate, false, false, null, null, format);
    }

    private static Task SendText(OllamaStreamTranslator translator, string content) =>
        Event(translator, JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }));

    private static async Task Event(OllamaStreamTranslator translator, string payload)
    {
        await translator.WriteSseLineAsync("data: " + payload, CancellationToken.None);
        await translator.WriteSseLineAsync(string.Empty, CancellationToken.None);
    }

    private sealed class RecordingFlush : MemoryStream
    {
        internal int FlushCount;
        public override void Flush() => FlushCount++;
        public override Task FlushAsync(CancellationToken ct) { FlushCount++; return Task.CompletedTask; }
    }
}
