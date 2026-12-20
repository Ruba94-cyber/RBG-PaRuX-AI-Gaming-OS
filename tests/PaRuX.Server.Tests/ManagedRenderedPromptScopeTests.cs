using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedRenderedPromptScopeTests
{
    private const string Endpoint = "http://127.0.0.1:23456";

    [Theory]
    [InlineData("resident-model", false)]
    [InlineData("local-default", false)]
    [InlineData("resident-model", true)]
    public async Task Exact_single_model_accepts_the_same_ordinary_or_tool_payload_through_the_real_parser(string alias, bool tools)
    {
        TextLaunchBinding launch = Launch();
        JsonObject payload = Payload(alias);
        if (tools) payload["tools"] = new JsonArray(new JsonObject { ["type"] = "function" });
        var scope = Assert.IsType<ManagedRenderedPromptScope>(
            ManagedRenderedPromptScope.Capture(Endpoint, Endpoint, payload, launch));
        using var handler = new InertCountHandler(scope, tools, alias);
        using var client = new HttpClient(handler);
        var counter = new RuntimeTokenCounter(client);
        int? count = await scope.CountAsync(payload, selected => ReferenceEquals(selected.Launch, launch),
            async (exact, body, current, ct) =>
            {
                Assert.True(current());
                Assert.Same(launch, exact.Launch);
                return await counter.CountRenderedChatPromptCoreAsync(Endpoint, body, ct);
            }, CancellationToken.None);
        Assert.Equal(121, count);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData("no-launch")]
    [InlineData("unknown-descriptor")]
    [InlineData("wrong-named-model")]
    [InlineData("untyped-model")]
    [InlineData("different-port")]
    [InlineData("noncanonical-host")]
    [InlineData("noncanonical-query")]
    [InlineData("vision")]
    public void Unsupported_or_legacy_scope_cannot_authorize_an_exact_count(string scenario)
    {
        TextLaunchBinding? launch = Launch();
        JsonObject payload = Payload("resident-model");
        string endpoint = Endpoint, managed = Endpoint;
        switch (scenario)
        {
            case "no-launch": launch = null; break;
            case "unknown-descriptor": launch = new(launch.Identity, null); break;
            case "wrong-named-model": payload["model"] = "another-model"; break;
            case "untyped-model": payload["model"] = 17; break;
            case "different-port": endpoint = "http://127.0.0.1:45678"; break;
            case "noncanonical-host": endpoint = managed = "http://localhost:23456"; break;
            case "noncanonical-query": endpoint = managed = Endpoint + "?setting=1"; break;
            case "vision":
                launch = new(launch.Identity, launch.Descriptor, vision: new(
                    launch.Descriptor!.ModelPath, "synthetic-projector.gguf", "resident-model", 23456));
                break;
        }
        Assert.Null(ManagedRenderedPromptScope.Capture(endpoint, managed, payload, launch));
    }

    [Fact]
    public async Task Exact_endpoint_without_an_admitted_launch_uses_no_optional_provider_call()
    {
        using var handler = new InertCountHandler(null, false, "resident-model");
        using var client = new HttpClient(handler);
        string managed = LocalRuntimeService.CurrentManagedProviderEndpoint;
        int? count = await new RuntimeTokenCounter(client).TryCountRenderedChatPromptAsync(
            managed, Payload("resident-model"), CancellationToken.None);
        Assert.Null(count);
        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after-count")]
    [InlineData("new-launch-same-pid")]
    [InlineData("changed-alias")]
    [InlineData("policy-gone")]
    public async Task Exact_receipt_is_not_reapplied_after_a_launch_alias_or_policy_changes(string scenario)
    {
        TextLaunchBinding original = Launch(), visible = original;
        JsonObject payload = Payload("resident-model");
        var scope = ManagedRenderedPromptScope.Capture(Endpoint, Endpoint, payload, original)!;
        bool policy = true;
        int calls = 0;
        if (scenario == "before") visible = Launch();
        int? measured = await scope.CountAsync(payload, review => policy && ReferenceEquals(review.Launch, visible),
            (review, body, current, ct) =>
            {
                Assert.True(current());
                calls++;
                switch (scenario)
                {
                    case "after-count": visible = Launch(9); break;
                    case "new-launch-same-pid": visible = new(original.Identity, original.Descriptor); break;
                    case "changed-alias": body["model"] = "another-model"; break;
                    case "policy-gone": policy = false; break;
                }
                Assert.False(current());
                return Task.FromResult<int?>(121);
            }, CancellationToken.None);
        Assert.Null(measured);
        Assert.Equal(scenario == "before" ? 0 : 1, calls);
    }

    [Fact]
    public async Task Cancellation_is_not_a_valid_null_measurement()
    {
        TextLaunchBinding actual = Launch();
        JsonObject payload = Payload("resident-model");
        var scope = ManagedRenderedPromptScope.Capture(Endpoint, Endpoint, payload, actual)!;
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.CountAsync(payload, _ => true,
            (_, _, _, _) => { cts.Cancel(); return Task.FromResult<int?>(121); }, cts.Token));
    }

    [Fact]
    public void Socket_scope_never_matches_an_alternate_loopback_address_or_port()
    {
        var scope = ManagedRenderedPromptScope.Capture(Endpoint, Endpoint, Payload("resident-model"), Launch())!;
        Assert.True(scope.OwnsSocket(new(IPAddress.Loopback, 23456)));
        Assert.False(scope.OwnsSocket(new(IPAddress.Loopback, 23455)));
        Assert.False(scope.OwnsSocket(new(IPAddress.IPv6Loopback, 23456)));
    }

    private static JsonObject Payload(string alias) => new()
    {
        ["model"] = alias,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "fixture" })
    };

    private static TextLaunchBinding Launch(int pid = 7)
    {
        string path = Path.Combine(Path.GetTempPath(), "fixture-weights.gguf");
        var descriptor = TextLaunchDescriptor.Create("text-cuda",
            ["--model", path, "--alias", "resident-model", "--host", "127.0.0.1", "--port", "23456"],
            new Dictionary<string, string>()).Descriptor;
        Assert.NotNull(descriptor);
        return new(new(pid, 744, "owned"), descriptor);
    }

    private sealed class InertCountHandler(ManagedRenderedPromptScope? scope, bool tools, string alias) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.NotNull(scope);
            Assert.Equal("/v1/chat/completions/input_tokens", request.RequestUri!.AbsolutePath);
            Assert.Equal(scope.Endpoint.Port, request.RequestUri.Port);
            JsonObject body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            Assert.Equal(alias, body["model"]?.GetValue<string>());
            Assert.Equal(tools, body.ContainsKey("tools"));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"input_tokens\":121}", Encoding.UTF8, "application/json")
            };
        }
    }
}
