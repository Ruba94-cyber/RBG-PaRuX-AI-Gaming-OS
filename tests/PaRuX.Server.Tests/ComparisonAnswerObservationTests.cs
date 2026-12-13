using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComparisonAnswerObservationTests
{
    private const string Visible = """data: {"model":"local-compare","choices":[{"index":0,"delta":{"content":"visible"}}]}""";
    private const string Reasoning = """data: {"model":"local-compare","choices":[{"index":0,"delta":{"reasoning_content":"private"}}]}""";
    private const string Role = """data: {"model":"local-compare","choices":[{"index":0,"delta":{"role":"assistant"}}]}""";
    private const string Done = "data: [DONE]";
    private const string Proof = "0123456789ABCDEF0123456789ABCDEF";
    private const string BaseRoute = """
        {"parux_event":"model_routed","selectedModel":"fixture.gguf","mode":"auto","autoProfile":"balanced",
          "overrideMode":"automatic","provider":"local","locality":"local","engineId":"llama.cpp","manualLock":false,
          "fellBackToStandard":false,"fallbackTrace":[]}
        """;

    [Theory]
    [InlineData("visible", true)]
    [InlineData("multiline", false)]
    [InlineData("role-then-visible", true)]
    [InlineData("reasoning-then-visible", true)]
    [InlineData("visible-then-eof", true)]
    [InlineData("only-reasoning", false)]
    [InlineData("empty", false)]
    [InlineData("error", false)]
    [InlineData("error-event", false)]
    [InlineData("named-nonmessage", false)]
    [InlineData("error-then-visible", false)]
    [InlineData("missing-model-then-visible", false)]
    [InlineData("foreign-model", false)]
    [InlineData("foreign-prelude", false)]
    [InlineData("wrong-index", false)]
    [InlineData("duplicate-model", false)]
    [InlineData("case-alias", false)]
    [InlineData("invalid-json", false)]
    [InlineData("tool-only", false)]
    [InlineData("whitespace", false)]
    [InlineData("finish-only", false)]
    [InlineData("done-first", false)]
    [InlineData("undispatched", false)]
    [InlineData("overlong-prelude", false)]
    [InlineData("stale-launch", false)]
    public async Task Verified_selection_requires_same_visible_dispatch_and_forwards_original_events(string scenario, bool expected)
    {
        string foreign = Visible.Replace("local-compare", "foreign", StringComparison.Ordinal);
        string body = scenario switch
        {
            "multiline" => "data: {\"model\":\"local-compare\",\r\ndata: \"choices\":[{\"index\":0,\"delta\":{\"content\":\"visible\"}}]}",
            "role-then-visible" => Role + "\n\n" + Visible,
            "reasoning-then-visible" => Reasoning + "\n\n" + Visible,
            "only-reasoning" => Reasoning,
            "error" => """data: {"error":{"message":"failure"}}""",
            "error-event" => "event: error\n" + Visible,
            "named-nonmessage" => "event: ignored\n" + Visible,
            "error-then-visible" => """data: {"error":{"message":"failure"}}""" + "\n\n" + Visible,
            "missing-model-then-visible" => Visible.Replace("\"model\":\"local-compare\",", "", StringComparison.Ordinal) + "\n\n" + Visible,
            "foreign-model" => foreign,
            "foreign-prelude" => foreign.Replace("visible", " ", StringComparison.Ordinal) + "\n\n" + Visible,
            "wrong-index" => Visible.Replace("\"index\":0", "\"index\":1", StringComparison.Ordinal),
            "duplicate-model" => Visible.Replace("\"model\":", "\"model\":\"foreign\",\"model\":", StringComparison.Ordinal),
            "case-alias" => Visible.Replace("\"model\":", "\"Model\":\"foreign\",\"model\":", StringComparison.Ordinal),
            "invalid-json" => "data: {bad json\n\n" + Visible,
            "tool-only" => """data: {"model":"local-compare","choices":[{"index":0,"delta":{"tool_calls":[{"id":"ignored"}]}}]}""",
            "whitespace" => Visible.Replace("visible", "  ", StringComparison.Ordinal),
            "finish-only" => """data: {"model":"local-compare","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            "done-first" => Done + "\n\n" + Visible,
            "overlong-prelude" => string.Concat(Enumerable.Repeat(": ping\n", 513)) + Visible,
            _ => Visible
        };
        string input = scenario switch
        {
            "undispatched" => body + "\n",
            "visible-then-eof" => body + "\n\n",
            "empty" => "",
            _ => body + "\n\n" + Done + "\n\n"
        };

        using var output = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = output;
        using var reader = new OneCharacterReader(input);
        int checks = 0;
        await ChatProxyService.PumpComparisonAnswerAsync(reader, context.Response, JsonNode.Parse(BaseRoute)!.AsObject(), Proof, () =>
        {
            checks++;
            return scenario != "stale-launch";
        }, default);
        string forwarded = Encoding.UTF8.GetString(output.ToArray());
        var evidence = forwarded.Split('\n').Where(line => line.Contains("\"selectionBasis\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(expected ? 1 : 0, evidence.Length);
        Assert.Equal(expected || scenario == "stale-launch" ? 1 : 0, checks);
        if (expected)
        {
            string eventLine = Assert.Single(evidence);
            Assert.Contains(ChatModelSelectionBasisWire.VerifiedReplyEvent, eventLine, StringComparison.Ordinal);
            Assert.True(forwarded.IndexOf("visible", StringComparison.Ordinal) < forwarded.IndexOf(eventLine, StringComparison.Ordinal));
            forwarded = forwarded.Replace(eventLine + "\n\n", "", StringComparison.Ordinal);
        }
        Assert.Equal(input.Replace("\r\n", "\n", StringComparison.Ordinal), forwarded);
    }

    [Fact]
    public async Task Cancellation_before_the_first_dispatched_visible_chunk_never_publishes_comparison_evidence()
    {
        using var cancelled = new CancellationTokenSource();
        using var output = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = output;
        int reads = 0;
        using var reader = new OneCharacterReader(Visible + "\n\n" + Done, _ =>
        {
            if (++reads == Visible.Length + 2) cancelled.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChatProxyService.PumpComparisonAnswerAsync(reader, context.Response, JsonNode.Parse(BaseRoute)!.AsObject(),
                Proof, () => throw new InvalidOperationException("No dispatch on cancelled reply"), cancelled.Token));
        Assert.DoesNotContain("selectionBasis", Encoding.UTF8.GetString(output.ToArray()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("other-nonce", false)]
    [InlineData("missing-nonce", false)]
    [InlineData("missing-announcement", false)]
    [InlineData("different-model", false)]
    [InlineData("different-route-evidence", false)]
    [InlineData("ambiguous-proof", false)]
    [InlineData("legacy-event", false)]
    public void Desktop_requires_the_Core_header_and_the_exact_ordinary_route(string scenario, bool expected)
    {
        var upgrade = JsonNode.Parse(BaseRoute)!.AsObject();
        upgrade["parux_event"] = scenario == "legacy-event" ? "model_routed" : ChatModelSelectionBasisWire.VerifiedReplyEvent;
        upgrade["selectionBasis"] = ChatModelSelectionBasisWire.VerifiedLocalComparison;
        upgrade["routeProof"] = scenario == "other-nonce" ? new string('A', 32) : Proof;
        if (scenario == "different-model") upgrade["selectedModel"] = "other.gguf";
        if (scenario == "different-route-evidence") upgrade["tokensPerSecond"] = 100;
        string data = upgrade.ToJsonString();
        if (scenario == "ambiguous-proof") data = "{\"routeProof\":\"other\"," + data[1..];
        var parsed = ChatModelRouteInfo.TryParseVerifiedUpgrade(data,
            scenario == "missing-announcement" ? null : BaseRoute, scenario == "missing-nonce" ? null : Proof);
        Assert.Equal(expected, parsed?.HasVerifiedLocalComparison == true);
    }

    [Fact]
    public void Header_requires_exactly_one_canonical_hex_nonce()
    {
        Assert.Equal(Proof, ChatModelRouteInfo.ReadVerifiedReplyHeader([Proof]));
        Assert.Null(ChatModelRouteInfo.ReadVerifiedReplyHeader(null));
        Assert.Null(ChatModelRouteInfo.ReadVerifiedReplyHeader([]));
        Assert.Null(ChatModelRouteInfo.ReadVerifiedReplyHeader([Proof, Proof]));
        Assert.Null(ChatModelRouteInfo.ReadVerifiedReplyHeader([Proof + "," + Proof]));
        Assert.Null(ChatModelRouteInfo.ReadVerifiedReplyHeader([Proof[1..]]));
        Assert.Null(ChatModelRouteInfo.ReadVerifiedReplyHeader(["G" + Proof[1..]]));
    }

    [Fact]
    public async Task Proof_upgrade_does_not_reset_already_observed_usage()
    {
        using var text = new StringReader("data: {\"usage\":{\"prompt_tokens\":12}}\n\n"
            + "data: {\"parux_event\":\"" + ChatModelSelectionBasisWire.VerifiedReplyEvent + "\"}\n\n"
            + "data: {\"usage\":{\"completion_tokens\":9}}\n\n" + Done + "\n\n");
        var stream = new ChatReplyStreamReader(text);
        while (await stream.ReadPayloadAsync(default) is not null) { }
        Assert.Equal(12, stream.CompletedUsage?.PromptTokens);
        Assert.Equal(9, stream.CompletedUsage?.CompletionTokens);
    }

    [Fact]
    public void The_live_chat_path_announces_normal_route_then_rechecks_exact_bound_launch_at_first_answer()
    {
        string? root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "PaRuX.sln"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root, "src", "PaRuX.Server", "ChatProxyService.cs"));
        Assert.Contains("pendingVerifiedRoute is not null && SameComparisonDispatch()", source, StringComparison.Ordinal);
        Assert.Contains("routedEvent.Remove(\"selectionBasis\");", source, StringComparison.Ordinal);
        Assert.Contains("routeProof, SameComparisonDispatch, cancellationToken);", source, StringComparison.Ordinal);
        Assert.Contains("VerifiedTextModelDigestForLaunch(current)", source, StringComparison.Ordinal);
        string desktop = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "Services", "ChatClient.cs"));
        Assert.Contains("resp.Headers.TryGetValues(ChatModelSelectionBasisWire.VerifiedReplyHeader", desktop, StringComparison.Ordinal);
        Assert.Contains("modelRoute = modelRoute.WithoutTurnBoundSelection();", desktop, StringComparison.Ordinal);
        Assert.Contains("TryParseVerifiedUpgrade(data, announcedRoute, routeProof)", desktop, StringComparison.Ordinal);
    }

    private sealed class OneCharacterReader(string text, Action<char>? onRead = null) : TextReader
    {
        private int _position;
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (_position >= text.Length) return ValueTask.FromResult(0);
            char next = text[_position++];
            buffer.Span[0] = next;
            onRead?.Invoke(next);
            return ValueTask.FromResult(1);
        }
    }
}
