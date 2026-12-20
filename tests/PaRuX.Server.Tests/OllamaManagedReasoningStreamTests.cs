using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaManagedReasoningStreamTests
{
    private const string Alias = "reasoning-fixture";
    private const string Logical = "parux-reasoning";
    private const string Id = "chatcmpl-fixture";
    private const string Done = "data: [DONE]\n\n";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exact_stream_keeps_requested_reasoning_separate_and_only_then_emits_native_done(bool think)
    {
        string wire = Delta(Alias, Id, """{"role":"assistant","reasoning_content":"previous computation","content":"answer"}""")
            + Delta(Alias, Id, "{}", "stop") + Usage(Alias, Id) + Done;
        using var upstream = Response(wire);
        using var client = new MemoryStream();
        var translator = new OllamaStreamTranslator(client, Logical, generate: false, includeThinking: think);
        LocalApiCompletionResult result = await Observe(upstream, translator);
        Assert.Equal(200, result.StatusCode);
        await translator.WriteDoneAsync(CancellationToken.None);
        JsonElement[] frames = Frames(client);
        Assert.Equal(think ? 3 : 2, frames.Length);
        Assert.All(frames, f => Assert.Equal(Logical, f.GetProperty("model").GetString()));
        if (think)
        {
            Assert.Equal("previous computation", frames[0].GetProperty("message").GetProperty("thinking").GetString());
            Assert.Equal(string.Empty, frames[0].GetProperty("message").GetProperty("content").GetString());
        }
        else Assert.DoesNotContain("previous computation", Encoding.UTF8.GetString(client.ToArray()));
        Assert.Equal("answer", frames[^2].GetProperty("message").GetProperty("content").GetString());
        Assert.True(frames[^1].GetProperty("done").GetBoolean());
        Assert.Equal("stop", frames[^1].GetProperty("done_reason").GetString());
        Assert.Equal(31, frames[^1].GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, frames[^1].GetProperty("eval_count").GetInt32());
        Assert.DoesNotContain(Id, Encoding.UTF8.GetString(client.ToArray()));
        Assert.DoesNotContain(Alias, Encoding.UTF8.GetString(client.ToArray()));
        // A stock client collects the streamed message fields into the next history turn.
        var priorAssistant = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = frames[^2].GetProperty("message").GetProperty("content").GetString()
        };
        if (think) priorAssistant["thinking"] = frames[0].GetProperty("message").GetProperty("thinking").GetString();
        var nativeFollowup = new JsonObject
        {
            ["model"] = Logical,
            ["stream"] = true,
            ["messages"] = new JsonArray(priorAssistant, new JsonObject { ["role"] = "user", ["content"] = "Continue" })
        };
        var next = JsonNode.Parse(OllamaCompatibilityEndpoints.TranslateCompletionRequest(nativeFollowup, Logical,
            generate: false, allowManagedReasoningReplay: true, out bool needsExactRuntime))!;
        Assert.Equal(think, needsExactRuntime);
        Assert.Equal("answer", next["messages"]![0]!["content"]!.GetValue<string>());
        Assert.Equal(think ? "previous computation" : null, next["messages"]![0]!["reasoning_content"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("wrong-first-model", 0)]
    [InlineData("missing-model", 0)]
    [InlineData("aliased-model", 0)]
    [InlineData("duplicate-id", 0)]
    [InlineData("missing-id", 0)]
    [InlineData("different-id", 1)]
    [InlineData("different-model", 1)]
    [InlineData("foreign-usage", 1)]
    [InlineData("missing-done", 1)]
    [InlineData("unterminated-done", 1)]
    [InlineData("done-without-finish", 1)]
    [InlineData("done-only", 0)]
    [InlineData("finish-only", 0)]
    [InlineData("after-finish-delta", 1)]
    [InlineData("unsupported-reason", 0)]
    [InlineData("wrong-content-type", 0)]
    [InlineData("wrong-charset", 0)]
    [InlineData("range-header", 0)]
    [InlineData("partial-http", 0)]
    [InlineData("two-choices", 0)]
    [InlineData("invalid-utf8", 0)]
    public async Task A_changed_or_incomplete_witness_never_reports_a_successful_terminal(string scenario, int expectedEmitted)
    {
        string token = Delta(Alias, Id, """{"content":"owned response"}""");
        string finish = Delta(Alias, Id, "{}", "stop");
        string wire = scenario switch
        {
            "wrong-first-model" => Delta("another", Id, """{"content":"foreign"}""") + finish + Done,
            "missing-model" => token.Replace("\"model\":\"" + Alias + "\",", "") + finish + Done,
            "aliased-model" => token.Replace("\"model\"", "\"Model\"") + finish + Done,
            "duplicate-id" => token.Replace("\"id\":", "\"id\":\"another\",\"id\":") + finish + Done,
            "missing-id" => token.Replace("\"id\":\"" + Id + "\",", "") + finish + Done,
            "different-id" => token + Delta(Alias, "different-turn", """{"content":"foreign"}""") + finish + Done,
            "different-model" => token + Delta("different-model", Id, """{"content":"foreign"}""") + finish + Done,
            "foreign-usage" => token + finish + Usage("other-model", Id) + Done,
            "missing-done" => token + finish,
            "unterminated-done" => token + finish + Done.TrimEnd('\n'),
            "done-without-finish" => token + Done,
            "done-only" => Done,
            "finish-only" => finish + Done,
            "after-finish-delta" => token + finish + Delta(Alias, Id, """{"content":"foreign"}""") + Done,
            "unsupported-reason" => Delta(Alias, Id, "{}", "tool_calls") + Done,
            "two-choices" => token.Replace("}]}","},{\"index\":1,\"delta\":{\"content\":\"second\"}}]}") + finish + Done,
            _ => token + finish + Done
        };
        using var upstream = Response(wire);
        switch (scenario)
        {
            case "wrong-content-type": upstream.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain"); break;
            case "wrong-charset": upstream.Content.Headers.ContentType!.CharSet = "utf-16"; break;
            case "range-header": upstream.Content.Headers.TryAddWithoutValidation("Content-Range", "invalid value"); break;
            case "partial-http": upstream.StatusCode = HttpStatusCode.PartialContent; break;
            case "invalid-utf8":
                upstream.Content.Dispose();
                byte[] original = Encoding.UTF8.GetBytes(wire);
                original[Array.IndexOf(original, (byte)'o')] = 255;
                upstream.Content = new ByteArrayContent(original);
                upstream.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                break;
        }
        using var downstream = new MemoryStream();
        var translator = new OllamaStreamTranslator(downstream, Logical, generate: false, includeThinking: true);
        LocalApiCompletionResult reply = await Observe(upstream, translator);
        Assert.Equal(502, reply.StatusCode);
        Assert.DoesNotContain("foreign", reply.Body);
        Assert.False(translator.ManagedReplayWitnessComplete);
        JsonElement[] frames = Frames(downstream);
        Assert.Equal(expectedEmitted, frames.Length);
        Assert.All(frames, f => Assert.False(f.GetProperty("done").GetBoolean()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retiring_the_exact_route_before_projection_or_final_flush_never_certifies_completion(bool afterRead)
    {
        string wire = Delta(Alias, Id, """{"content":"answer"}""") + Delta(Alias, Id, "{}", "stop") + Done;
        using var upstream = Response(wire);
        using var downstream = new MemoryStream();
        var translator = new OllamaStreamTranslator(downstream, Logical, generate: false);
        int reads = 0;
        bool current = true;
        var reply = await Observe(upstream, translator, () => current && (afterRead || ++reads < 2));
        if (afterRead)
        {
            Assert.Equal(200, reply.StatusCode);
            current = false;
            await Assert.ThrowsAsync<OllamaStreamTranslator.ReplayWitnessUnavailableException>(
                () => translator.WriteDoneAsync(CancellationToken.None));
        }
        else Assert.Equal(502, reply.StatusCode);
        Assert.All(Frames(downstream), frame => Assert.False(frame.GetProperty("done").GetBoolean()));
    }

    [Theory]
    [InlineData(3, 0)]
    [InlineData(4, 1)]
    public async Task Retirement_just_before_output_preserves_the_honest_unstarted_status_or_only_the_confirmed_fragment(
        int retireAt, int published)
    {
        string wire = Delta(Alias, Id, """{"reasoning_content":"thinking","content":"answer"}""")
            + Delta(Alias, Id, "{}", "stop") + Done;
        using var upstream = Response(wire);
        using var downstream = new MemoryStream();
        var translator = new OllamaStreamTranslator(downstream, Logical, generate: false, includeThinking: true);
        int reads = 0;
        var response = await Observe(upstream, translator, () => ++reads < retireAt);
        Assert.Equal(502, response.StatusCode);
        Assert.Equal(published != 0, translator.WroteAnyContent);
        Assert.Equal(published, Frames(downstream).Length);
        Assert.DoesNotContain("answer", Encoding.UTF8.GetString(downstream.ToArray()));
    }

    private static Task<LocalApiCompletionResult> Observe(HttpResponseMessage upstream, OllamaStreamTranslator downstream,
        Func<bool>? stillCurrent = null) =>
        LocalApiServerService.ObserveOllamaReasoningReplayStreamAsync(upstream, downstream, Logical, Alias,
            stillCurrent ?? (() => true), CancellationToken.None);

    private static HttpResponseMessage Response(string wire) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(wire, Encoding.UTF8, "text/event-stream")
    };

    private static string Delta(string model, string id, string delta, string? reason = null) =>
        "data: {\"id\":\"" + id + "\",\"model\":\"" + model + "\",\"choices\":[{\"index\":0,\"delta\":" + delta
        + (reason is null ? string.Empty : ",\"finish_reason\":\"" + reason + "\"") + "}]}\n\n";

    private static string Usage(string model, string id) =>
        "data: {\"id\":\"" + id + "\",\"model\":\"" + model
        + "\",\"choices\":[],\"usage\":{\"prompt_tokens\":31,\"completion_tokens\":2}}\n\n";

    private static JsonElement[] Frames(MemoryStream destination) =>
        Encoding.UTF8.GetString(destination.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
}
