using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaStreamToolProposalTests
{
    private static readonly MethodInfo Pump = typeof(LocalApiServerService).GetMethod(
        "PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
    private const string First = """{"choices":[{"index":0,"delta":{"content":"Checking","tool_calls":[{"index":0,"id":"call_one","type":"function","function":{"name":"wea","arguments":"{\"city\":"}}]}}]}""";
    private const string Last = """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"ther","arguments":"\"Turin\"}"}}]},"finish_reason":"tool_calls"}]}""";
    private const string Finish = """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""";
    private const string Done = "data: [DONE]\n\n";

    [Fact]
    public async Task Assembled_offered_proposal_appears_only_in_confirmed_terminal_frame()
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        await Feed(Dispatch(First) + Dispatch(Last) + Done, translator);
        string beforeTerminal = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains("Checking", beforeTerminal);
        Assert.DoesNotContain("tool_calls", beforeTerminal);

        await translator.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var terminal = JsonDocument.Parse(lines[^1]);
        JsonElement root = terminal.RootElement;
        Assert.True(root.GetProperty("done").GetBoolean());
        Assert.Equal("tool_calls", root.GetProperty("done_reason").GetString());
        JsonElement function = root.GetProperty("message").GetProperty("tool_calls")[0].GetProperty("function");
        Assert.Equal(0, function.GetProperty("index").GetInt32());
        Assert.Equal("weather", function.GetProperty("name").GetString());
        Assert.Equal("Turin", function.GetProperty("arguments").GetProperty("city").GetString());
    }

    [Theory]
    [InlineData("", false)] // Finish without a dispatched DONE.
    [InlineData("data: [DONE]\n", false)] // Undispatched DONE.
    [InlineData("data: [DONE]\n\n", true)] // Tail tries to supply proposal bytes after finish.
    public async Task An_unconfirmed_or_late_tool_attempt_never_publishes_any_proposal(string tail, bool late)
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        string stream = Dispatch(First) + Dispatch(Last) +
            (late ? Dispatch(Last) : string.Empty) + tail;
        await Assert.ThrowsAsync<IOException>(() => Feed(stream, translator));
        await Assert.ThrowsAsync<IOException>(() => translator.WriteDoneAsync(CancellationToken.None));
        Assert.DoesNotContain("tool_calls", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Theory]
    [InlineData("browser", "{}", 0)]
    [InlineData("Weather", "{}", 0)]
    [InlineData("weather", "{", 0)]
    [InlineData("weather", "{\"city\":1,\"city\":2}", 0)]
    [InlineData("weather", "{}", 1)]
    public async Task Unoffered_malformed_or_gapped_call_is_not_published(string name, string args, int index)
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        string fragment = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { delta = new { tool_calls = new[] { new { index, function = new { name, arguments = args } } } } }
            }
        });
        await Assert.ThrowsAsync<IOException>(() => Feed(Dispatch(fragment) + Dispatch(Finish) + Done, translator));
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public async Task Cancellation_before_the_done_separator_does_not_publish_proposal()
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        using var cancellation = new CancellationTokenSource();
        await translator.WriteAsync(Encoding.UTF8.GetBytes(Dispatch(First) + Dispatch(Last) + "data: [DONE]\n"));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            translator.WriteSseLineAsync("", cancellation.Token).AsTask());
        Assert.DoesNotContain("tool_calls", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task Even_explicit_think_false_cannot_replay_an_unexpected_reasoning_body()
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        const string reasoning = """{"choices":[{"delta":{"reasoning_content":"not replayable"}}]}""";
        await Assert.ThrowsAsync<IOException>(() => Feed(Dispatch(reasoning) + Dispatch(First) + Dispatch(Last) + Done, translator));
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public void Stream_requires_explicit_think_false_and_distinct_exact_translated_names()
    {
        const string translated = """{"tools":[{"function":{"name":"weather"}}]}""";
        const string duplicate = """{"tools":[{"function":{"name":"weather"}},{"function":{"name":"weather"}}]}""";
        var noThinking = new JsonObject { ["think"] = false };
        Assert.Equal("weather", Assert.Single(OllamaCompatibilityEndpoints.ReadOfferedStreamTools(translated, noThinking, false)!));
        Assert.Null(OllamaCompatibilityEndpoints.ReadOfferedStreamTools("{}", new JsonObject(), false));
        Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() =>
            OllamaCompatibilityEndpoints.ReadOfferedStreamTools(translated, new JsonObject(), false));
        Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() =>
            OllamaCompatibilityEndpoints.ReadOfferedStreamTools(translated, new JsonObject { ["think"] = true }, false));
        Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() =>
            OllamaCompatibilityEndpoints.ReadOfferedStreamTools(translated, noThinking, true));
        Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() =>
            OllamaCompatibilityEndpoints.ReadOfferedStreamTools(duplicate, noThinking, false));
    }

    [Fact]
    public async Task Tool_only_invalid_stream_does_not_commit_response_headers()
    {
        using var output = new ObservedOutput();
        using var translator = New(output);
        string toolOnly = First.Replace("\"content\":\"Checking\",", "", StringComparison.Ordinal);
        await Assert.ThrowsAsync<IOException>(() => Feed(Dispatch(toolOnly) + Dispatch(Last), translator));
        Assert.Equal(0, output.Flushes);
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public async Task Aggregate_argument_budget_is_enforced_before_completion()
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        string oversized = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { delta = new { tool_calls = new[] { new { index = 0, function = new { arguments = new string('a', 128 * 1024) } } } } }
            }
        });
        await Assert.ThrowsAsync<IOException>(() => Feed(Dispatch(First) + Dispatch(oversized) + Dispatch(Last) + Done, translator));
        Assert.DoesNotContain("tool_calls", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task Repeated_index_inside_one_event_is_not_a_valid_fragment_sequence()
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        const string repeated = """
        {"choices":[{"delta":{"tool_calls":[
          {"index":0,"function":{"name":"wea","arguments":"{"}},
          {"index":0,"function":{"name":"ther","arguments":"}"}}
        ]},"finish_reason":"tool_calls"}]}
        """;
        string singleEvent = repeated.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
        await Assert.ThrowsAsync<IOException>(() => Feed(Dispatch(singleEvent) + Done, translator));
        Assert.Empty(output.ToArray());
    }

    [Theory]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls","Finish_Reason":"stop"}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls"}],"Choices":[]}""")]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls","delta":{},"Delta":null}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls","index":0,"Index":1}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls"}],"Error":{"message":"private payload"}}""")]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls"}],"error":{"message":"private payload"}}""")]
    public async Task Protocol_alias_or_payload_error_refuses_tool_completion(string terminal)
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        string beforeTerminal = Last.Replace(",\"finish_reason\":\"tool_calls\"", "", StringComparison.Ordinal);
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            Feed(Dispatch(First) + Dispatch(beforeTerminal) + Dispatch(terminal) + Done, translator));
        Assert.DoesNotContain("private payload", failure.Message);
        Assert.DoesNotContain("tool_calls", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task Safe_vendor_metadata_does_not_change_exact_tool_completion()
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        string vendor = Last.Replace("{\"choices\":", "{\"model_vendor_hint\":\"local\",\"choices\":", StringComparison.Ordinal);
        await Feed(Dispatch(First) + Dispatch(vendor) + Done, translator);
        await translator.WriteDoneAsync(CancellationToken.None);
        Assert.Contains("weather", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("length")]
    public async Task Offered_tools_do_not_require_a_call_for_a_fully_dispatched_text_turn(string reason)
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        string finish = """{"choices":[{"index":0,"delta":{},"finish_reason":"$reason"}]}"""
            .Replace("$reason", reason, StringComparison.Ordinal);
        await Feed(Dispatch("""{"choices":[{"index":0,"delta":{"content":"visible text","tool_calls":[]}}]}""")
            + Dispatch(finish)
            + Dispatch("""{"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3}}""") + Done, translator);
        await translator.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var text = JsonDocument.Parse(lines[0]);
        Assert.False(text.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("visible text", text.RootElement.GetProperty("message").GetProperty("content").GetString());
        using var terminal = JsonDocument.Parse(lines[1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal(reason, terminal.RootElement.GetProperty("done_reason").GetString());
        Assert.Equal(12, terminal.RootElement.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(3, terminal.RootElement.GetProperty("eval_count").GetInt32());
        Assert.DoesNotContain("tool_calls", string.Join('\n', lines));
    }

    [Theory]
    [InlineData(false, "data: [DONE]\n\n")]
    [InlineData(true, "data: [DONE]\n\n")]
    [InlineData(false, "data: [DONE]\n")]
    [InlineData(false, "")]
    public async Task Length_does_not_confirm_unsealed_proposals_or_an_undispatched_terminator(bool completeArguments, string done)
    {
        using var output = new MemoryStream();
        using var translator = New(output);
        const string length = """{"choices":[{"delta":{},"finish_reason":"length"}]}""";
        string beforeTerminal = done == Done
            ? completeArguments
                ? Dispatch(First) + Dispatch(Last.Replace(",\"finish_reason\":\"tool_calls\"", "", StringComparison.Ordinal))
                : Dispatch(First)
            : Dispatch("""{"choices":[{"delta":{"content":"visible text"}}]}""");
        await Assert.ThrowsAsync<IOException>(() => Feed(beforeTerminal + Dispatch(length) + done, translator));
        await Assert.ThrowsAsync<IOException>(() => translator.WriteDoneAsync(CancellationToken.None));
        Assert.DoesNotContain("tool_calls", Encoding.UTF8.GetString(output.ToArray()));
        Assert.DoesNotContain("\"done\":true", Encoding.UTF8.GetString(output.ToArray()));
    }

    private sealed class ObservedOutput : MemoryStream
    {
        internal int Flushes { get; private set; }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return base.FlushAsync(cancellationToken);
        }
    }

    private static OllamaStreamTranslator New(Stream output) =>
        new(output, "local-default", false, false, false, null, new HashSet<string>(StringComparer.Ordinal) { "weather" });

    private static async Task Feed(string input, Stream output)
    {
        using var body = new StringContent(input, Encoding.UTF8, "text/event-stream");
        await (Task)Pump.Invoke(null, new object[] { body, output, "local-default", true, CancellationToken.None })!;
    }

    private static string Dispatch(string message) => "data: " + message + "\n\n";
}
