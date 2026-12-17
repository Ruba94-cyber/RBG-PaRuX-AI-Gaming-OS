using System.Reflection;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaObservedOutputUsageTests
{
    private const string Model = "fixture-model";
    private const string Thinking = """{"content":"","reasoning_content":"hidden"}""";
    private const string Visible = """{"content":"hello"}""";
    private const string Empty = """{"content":""}""";
    private const string Tool = """{"content":"","tool_calls":[{"type":"function","function":{"name":"hint","arguments":"{}"}}]}""";
    private const string ToolDelta = """{"tool_calls":[{"index":0,"id":"call_hint","type":"function","function":{"name":"hint","arguments":"{}"}}]}""";

    [Theory]
    [InlineData(false, false, Visible, 0, null)]
    [InlineData(true, false, Visible, 0, null)]
    [InlineData(false, false, Thinking, 0, null)]
    [InlineData(true, false, Thinking, 0, null)]
    [InlineData(false, true, Thinking, 0, null)]
    [InlineData(true, true, Thinking, 0, null)]
    [InlineData(false, false, Empty, 0, 0)]
    [InlineData(true, false, Empty, 0, 0)]
    [InlineData(false, false, Visible, 3, 3)]
    [InlineData(true, false, Visible, null, null)]
    [InlineData(false, false, Tool, 0, null)]
    [InlineData(false, false, Tool, 3, 3)]
    public void Native_buffered_counts_preserve_only_possible_zero_completion_evidence(bool generate,
        bool includeThinking, string message, int? reportedCompletion, int? expectedCompletion)
    {
        string finish = message == Tool ? "tool_calls" : "stop";
        string body = "{\"choices\":[{\"index\":0,\"finish_reason\":\"" + finish + "\",\"message\":" + message
            + "}],\"usage\":" + Usage(reportedCompletion) + "}";
        MethodInfo frame = typeof(OllamaCompatibilityEndpoints).GetMethod("FrameFromOpenAi",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        string translated = Assert.IsType<string>(frame.Invoke(null, [Model, "fixture", body, generate, includeThinking, false, null,
            message == Tool ? new HashSet<string>(StringComparer.Ordinal) { "hint" } : null]));
        using var doc = JsonDocument.Parse(translated);
        var root = doc.RootElement;
        JsonElement response = generate ? root.GetProperty("response") : root.GetProperty("message").GetProperty("content");
        Assert.Equal(message == Visible ? "hello" : "", response.GetString());
        JsonElement thinking = generate ? root : root.GetProperty("message");
        Assert.Equal(includeThinking && message == Thinking, thinking.TryGetProperty("thinking", out _));
        if (message == Tool) Assert.Single(root.GetProperty("message").GetProperty("tool_calls").EnumerateArray());
        AssertTerminal(root, finish, expectedCompletion);
    }

    [Theory]
    [InlineData(false, false, Visible, 0, null)]
    [InlineData(true, false, Visible, 0, null)]
    [InlineData(false, false, Thinking, 0, null)]
    [InlineData(true, false, Thinking, 0, null)]
    [InlineData(true, true, Thinking, 0, null)]
    [InlineData(false, true, Thinking, 0, null)]
    [InlineData(false, false, Empty, 0, 0)]
    [InlineData(true, false, Empty, 0, 0)]
    [InlineData(false, false, Visible, 3, 3)]
    [InlineData(true, false, Visible, null, null)]
    [InlineData(false, false, ToolDelta, 0, null)]
    [InlineData(false, false, ToolDelta, 3, 3)]
    public async Task Native_streamed_counts_keep_possible_zero_only_without_selected_output(bool generate,
        bool includeThinking, string delta, int? reportedCompletion, int? expectedCompletion)
    {
        using var output = new MemoryStream();
        bool tools = delta == ToolDelta;
        using var stream = new OllamaStreamTranslator(output, Model, generate, includeThinking, false, null,
            offeredTools: tools ? new HashSet<string>(StringComparer.Ordinal) { "hint" } : null);
        string finish = tools ? "tool_calls" : "stop";
        string data = "data: {\"id\":\"fixture\",\"choices\":[{\"index\":0,\"delta\":" + delta + "}]}\n\n"
            + "data: {\"id\":\"fixture\",\"choices\":[{\"index\":0,\"finish_reason\":\"" + finish + "\"}]}\n\n"
            + "data: {\"id\":\"fixture\",\"choices\":[],\"usage\":" + Usage(reportedCompletion) + "}\n\n"
            + "data: [DONE]\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(data));
        await stream.WriteDoneAsync(CancellationToken.None);
        var frames = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(delta == Visible || (includeThinking && delta == Thinking) ? 2 : 1, frames.Length);
        if (frames.Length == 2)
        {
            using var first = JsonDocument.Parse(frames[0]);
            var payload = generate ? first.RootElement : first.RootElement.GetProperty("message");
            if (delta == Visible) Assert.Equal("hello", payload.GetProperty(generate ? "response" : "content").GetString());
            if (delta == Thinking) Assert.Equal("hidden", payload.GetProperty("thinking").GetString());
        }
        using var terminal = JsonDocument.Parse(frames[^1]);
        if (tools) Assert.Single(terminal.RootElement.GetProperty("message").GetProperty("tool_calls").EnumerateArray());
        AssertTerminal(terminal.RootElement, finish, expectedCompletion);
    }

    [Theory]
    [InlineData("\"reasoning_tokens\":2", 3)]
    [InlineData("\"reasoning_tokens\":3", 3)]
    [InlineData("\"reasoning_tokens\":4", null)]
    [InlineData("\"reasoning_tokens\":-1", null)]
    [InlineData("\"reasoning_tokens\":\"2\"", null)]
    [InlineData("\"reasoning_tokens\":2,\"reasoning_tokens\":2", null)]
    [InlineData("\"Reasoning_Tokens\":2", null)]
    [InlineData("\"reasoning_tokens\":null", 3)]
    [InlineData("\"reasoning_tokens\":0", 3)]
    public async Task Native_buffered_and_streamed_eval_counts_require_consistent_reasoning_subsets(
        string detail, int? expectedCount)
    {
        string usage = "{\"prompt_tokens\":7,\"prompt_tokens_details\":{\"cached_tokens\":2},"
            + "\"completion_tokens\":3,\"total_tokens\":10,\"completion_tokens_details\":{" + detail + "}}";
        string body = "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":" + Visible
            + "}],\"usage\":" + usage + "}";
        string buffered = OllamaCompatibilityEndpoints.FrameWithStructuredFormat(
            Model, "fixture", body, false, false, false, null, null, OllamaStructuredFormat.None);
        using var bufferedDoc = JsonDocument.Parse(buffered);
        Assert.Equal("hello", bufferedDoc.RootElement.GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(bufferedDoc.RootElement, "stop", expectedCount);
        Assert.Equal(2, bufferedDoc.RootElement.GetProperty("prompt_eval_cached_count").GetInt32());

        using var output = new MemoryStream();
        using var stream = new OllamaStreamTranslator(output, Model, true, false, false, null);
        string data = "data: {\"choices\":[{\"index\":0,\"delta\":" + Visible + "}]}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"stop\"}]}\n\n"
            + "data: {\"choices\":[],\"usage\":" + usage + "}\n\n"
            + "data: [DONE]\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(data));
        await stream.WriteDoneAsync(CancellationToken.None);
        string[] frames = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, frames.Length);
        using var first = JsonDocument.Parse(frames[0]);
        Assert.Equal("hello", first.RootElement.GetProperty("response").GetString());
        using var terminal = JsonDocument.Parse(frames[^1]);
        AssertTerminal(terminal.RootElement, "stop", expectedCount);
        Assert.Equal(2, terminal.RootElement.GetProperty("prompt_eval_cached_count").GetInt32());
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, null)]
    public async Task A_later_total_does_not_repair_a_positive_unbound_reasoning_subset(int reasoning, int? expectedCount)
    {
        using var output = new MemoryStream();
        using var stream = new OllamaStreamTranslator(output, Model, true, false, false, null);
        string data = "data: {\"choices\":[{\"index\":0,\"delta\":" + Visible + "}]}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"stop\"}]}\n\n"
            + "data: {\"choices\":[],\"usage\":{\"completion_tokens_details\":{\"reasoning_tokens\":" + reasoning + "}}}\n\n"
            + "data: {\"choices\":[],\"usage\":" + Usage(3) + "}\n\n"
            + "data: [DONE]\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(data));
        await stream.WriteDoneAsync(CancellationToken.None);
        string[] frames = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var terminal = JsonDocument.Parse(frames[^1]);
        AssertTerminal(terminal.RootElement, "stop", expectedCount);
    }

    private static string Usage(int? completion) => completion is int n
        ? "{\"prompt_tokens\":7,\"completion_tokens\":" + n + ",\"total_tokens\":" + (n + 7) + "}"
        : "{\"prompt_tokens\":7,\"completion_tokens\":null}";

    private static void AssertTerminal(JsonElement root, string finish, int? completion)
    {
        Assert.True(root.GetProperty("done").GetBoolean());
        Assert.Equal(finish, root.GetProperty("done_reason").GetString());
        Assert.Equal(7, root.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(completion.HasValue, root.TryGetProperty("eval_count", out var observed));
        if (completion is int expected) Assert.Equal(expected, observed.GetInt32());
    }
}
