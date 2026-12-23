using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaManagedReasoningReplayTests
{
    [Fact]
    public void Ordinary_native_assistant_reply_replays_reasoning_as_separate_managed_input()
    {
        var method = typeof(OllamaCompatibilityEndpoints).GetMethod(
            "FrameFromOpenAi", BindingFlags.NonPublic | BindingFlags.Static)!;
        const string reply = """{"choices":[{"message":{"role":"assistant","content":"visible answer","reasoning_content":"prior reasoning"},"finish_reason":"stop"}]}""";
        string native = Assert.IsType<string>(method.Invoke(null, ["parux-main", "fixture", reply, false, true, false, null, null]));
        JsonNode assistant = JsonNode.Parse(native)!["message"]!.DeepClone();
        var request = Request();
        request["messages"]!.AsArray()[1] = assistant;

        string forward = Translate(request, out bool requiresManagedReplay);
        Assert.True(requiresManagedReplay);
        JsonNode upstreamAssistant = JsonNode.Parse(forward)!["messages"]![1]!;
        Assert.Equal("visible answer", upstreamAssistant["content"]!.GetValue<string>());
        Assert.Equal("prior reasoning", upstreamAssistant["reasoning_content"]!.GetValue<string>());
        Assert.Null(upstreamAssistant["thinking"]);
        Assert.Null(upstreamAssistant["tool_calls"]);
    }

    [Theory]
    [InlineData("tools")]
    [InlineData("streaming-tools")]
    [InlineData("streaming-images")]
    [InlineData("images")]
    [InlineData("non-assistant")]
    [InlineData("over-budget")]
    public void Unsupported_history_is_not_mixed_into_text_or_tools(string scenario)
    {
        var request = Request();
        var messages = request["messages"]!.AsArray();
        switch (scenario)
        {
            case "streaming-tools": request["stream"] = true; goto case "tools";
            case "streaming-images": request["stream"] = true; goto case "images";
            case "tools": request["tools"] = JsonNode.Parse("""[{"type":"function","function":{"name":"tool","parameters":{"type":"object"}}}]"""); break;
            case "images": messages[0]!["images"] = JsonNode.Parse("""["iVBORw0KGgo="]"""); break;
            case "non-assistant": messages[1]!["role"] = "user"; break;
            case "over-budget": messages[1]!["thinking"] = new string('x', 128 * 1024 + 1); break;
        }
        Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() => Translate(request, out _));
    }

    [Theory]
    [InlineData("explicit-stream")]
    [InlineData("default-stream")]
    public void Go_and_python_streamed_history_uses_the_dedicated_reasoning_boundary(string requestMode)
    {
        var request = Request();
        if (requestMode == "explicit-stream") request["stream"] = true;
        else request.Remove("stream");
        JsonNode upstream = JsonNode.Parse(Translate(request, out bool replay))!;
        Assert.True(replay);
        Assert.Equal("visible answer", upstream["messages"]![1]!["content"]!.GetValue<string>());
        Assert.Equal("prior reasoning", upstream["messages"]![1]!["reasoning_content"]!.GetValue<string>());
        Assert.Null(upstream["messages"]![1]!["thinking"]);
    }

    [Fact]
    public void Empty_history_and_an_empty_tools_array_do_not_change_ordinary_chat()
    {
        var request = Request();
        request["tools"] = new JsonArray();
        request["messages"]![1]!["thinking"] = string.Empty;
        JsonNode translated = JsonNode.Parse(Translate(request, out bool requiresManagedReplay))!;
        Assert.False(requiresManagedReplay);
        Assert.Null(translated["messages"]![1]!["reasoning_content"]);
        Assert.Null(translated["tools"]);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("missing-binding", false)]
    [InlineData("missing-descriptor", false)]
    [InlineData("no-preserve", false)]
    [InlineData("different-route", false)]
    [InlineData("pool", false)]
    [InlineData("invalid-alias", false)]
    public void Only_a_proven_single_model_launch_with_the_replay_switch_offers_an_alias(string mode, bool expected)
    {
        string model = Path.Combine(Path.GetTempPath(), "fixture.gguf");
        string[] args = ["--host", "127.0.0.1", "--model", model, "--alias",
            mode == "invalid-alias" ? "bad/alias" : "reasoning-fixture", "--jinja"];
        if (mode != "no-preserve") args = [..args, "--reasoning-preserve"];
        var descriptor = TextLaunchDescriptor.Create("text-cuda", args, null).Descriptor;
        Assert.NotNull(descriptor);
        TextLaunchBinding? launch = mode == "missing-binding" ? null : new TextLaunchBinding(
            new ExpectedPeerIdentity(123, 123, "fixture.exe"),
            mode == "missing-descriptor" ? null : descriptor,
            mode == "pool" ? [new HotModelPoolCatalog.Entry(model, "reasoning-fixture", 1024, true)] : null);
        string path = mode == "different-route" ? Path.Combine(Path.GetTempPath(), "other.gguf") : model;
        Assert.Equal(expected, OllamaManagedReasoningReplay.TryGetAlias(launch, path, out string alias));
        Assert.Equal(expected ? "reasoning-fixture" : string.Empty, alias);
    }

    [Theory]
    [InlineData("missing-launch", "parux-main", false, 0)]
    [InlineData("missing-support", "parux-main", false, 0)]
    [InlineData("exact", "parux-auto", false, 0)]
    [InlineData("exact", "parux-code", false, 0)]
    [InlineData("exact", "parux-unknown", false, 0)]
    [InlineData("exact", "gpt-fixture", false, 0)]
    [InlineData("wrong-file", "parux-reasoning", false, 1)]
    [InlineData("exact", "parux-main", true, 1)]
    [InlineData("exact", "parux-reasoning", true, 1)]
    public void Replay_uses_only_the_explicit_read_only_assignment_for_a_supported_resident_launch(
        string scenario, string selector, bool expected, int reads)
    {
        string file = Path.Combine(Path.GetTempPath(), "fixture.gguf");
        string[] args = ["--host", "127.0.0.1", "--model", file, "--alias", "reasoning-fixture"];
        if (scenario != "missing-support") args = [..args, "--reasoning-preserve"];
        TextLaunchBinding? launch = scenario == "missing-launch" ? null
            : new TextLaunchBinding(new ExpectedPeerIdentity(123, 123, "fixture.exe"),
                TextLaunchDescriptor.Create("text-cuda", args, null).Descriptor);
        var readRoles = new List<string>();
        string ReadAssignment(string role)
        {
            readRoles.Add(role);
            return scenario == "wrong-file" ? Path.Combine(Path.GetTempPath(), "other.gguf") : file;
        }

        Assert.Equal(expected, OllamaManagedReasoningReplay.TryBindCurrent(
            launch, selector, ReadAssignment, out string alias, out string role));
        Assert.Equal(reads, readRoles.Count);
        Assert.Equal(expected ? "reasoning-fixture" : string.Empty, alias);
        Assert.Equal(expected ? Assert.Single(readRoles) : string.Empty, role);
    }

    [Fact]
    public async Task Actual_native_handler_exposes_thinking_then_refuses_unverified_replay_without_sending()
    {
        var method = typeof(OllamaCompatibilityEndpoints).GetMethod("AnswerAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var services = new ServiceCollection();
        using var requestServices = services.BuildServiceProvider();
        using var transport = new InertProvider();
        using var http = new HttpClient(transport);
        var runtime = new LocalRuntimeService(new HostingEnvironment { EnvironmentName = "Testing" },
            new LocalAiProcessManager(), new ExternalTextProviderService());
        var router = new FakeRoleRouter();
        var gateway = new LocalApiServerService(runtime, router, http, ownsRuntime: () => true);

        var firstRequest = Request();
        firstRequest["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "First" });
        var first = await Answer(firstRequest);
        Assert.True(first.Status == StatusCodes.Status200OK, first.Body);
        JsonNode assistant = JsonNode.Parse(first.Body)!["message"]!.DeepClone();
        Assert.Equal("fixture reasoning", assistant["thinking"]!.GetValue<string>());
        Assert.Equal(1, transport.Calls);

        var followUp = Request();
        followUp["messages"]!.AsArray()[1] = assistant;
        var refused = await Answer(followUp);
        Assert.Equal(StatusCodes.Status400BadRequest, refused.Status);
        Assert.Contains("current verified single-model local runtime", refused.Body);
        Assert.DoesNotContain("fixture reasoning", refused.Body);
        Assert.Equal(1, transport.Calls);
        Assert.Single(router.Calls); // The first ordinary turn is the only general routing decision.
        followUp["stream"] = true;
        refused = await Answer(followUp);
        Assert.Equal(StatusCodes.Status400BadRequest, refused.Status);
        Assert.Contains("current verified single-model local runtime", refused.Body);
        Assert.DoesNotContain("fixture reasoning", refused.Body);
        Assert.Single(router.Calls);
        Assert.Equal(1, transport.Calls);

        followUp["model"] = "parux-auto";
        var wrongSelector = await Answer(followUp);
        Assert.Equal(StatusCodes.Status400BadRequest, wrongSelector.Status);
        Assert.Single(router.Calls);
        Assert.Equal(1, transport.Calls);

        async Task<(int Status, string Body)> Answer(JsonObject body)
        {
            var context = new DefaultHttpContext { RequestServices = requestServices };
            using var stream = new MemoryStream();
            context.Response.Body = stream;
            await Assert.IsAssignableFrom<Task>(method.Invoke(null,
                [body.ToJsonString(), context.Response, gateway, false, CancellationToken.None,
                    OllamaRequestDuration.Start()]));
            stream.Position = 0;
            using var reader = new StreamReader(stream);
            return (context.Response.StatusCode, await reader.ReadToEndAsync());
        }
    }

    private sealed class InertProvider : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"role":"assistant","content":"visible answer","reasoning_content":"fixture reasoning"},"finish_reason":"stop"}]}""")
            });
        }
    }

    private static JsonObject Request() => JsonNode.Parse("""
        {"model":"parux-main","stream":false,"think":true,"messages":[{"role":"user","content":"First"},
        {"role":"assistant","content":"visible answer","thinking":"prior reasoning"},{"role":"user","content":"Next"}]}
        """)!.AsObject();

    private static string Translate(JsonObject request, out bool replay) =>
        OllamaCompatibilityEndpoints.TranslateCompletionRequest(request, "parux-main", generate: false,
            allowManagedReasoningReplay: true, out replay);
}
