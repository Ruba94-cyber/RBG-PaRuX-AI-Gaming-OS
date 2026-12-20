using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedAnthropicPromptCountTests
{
    private static readonly string Resident = Path.GetFullPath("fixture-resident.gguf");
    private static readonly string Other = Path.GetFullPath("fixture-other.gguf");

    private static TextLaunchBinding Launch(string path, string alias = "served-exact", string backend = "text-vulkan",
        IReadOnlyList<HotModelPoolCatalog.Entry>? pool = null) =>
        new(new(1, 2, Path.GetFullPath("fixture-runtime")), new TextLaunchDescriptor(1, backend, [], [], "fixture", path)
            { ModelAlias = alias }, pool);

    private static JsonObject Request(string model = "parux-fast") => new()
    {
        ["model"] = model, ["stream"] = false,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Fixture prompt" }),
        ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "Lookup" } }),
        ["max_tokens"] = 64
    };

    [Theory]
    [InlineData("different role model")]
    [InlineData("unassigned")]
    [InlineData("cold")]
    [InlineData("automatic")]
    [InlineData("implicit vendor default")]
    [InlineData("runtime alias only")]
    [InlineData("measured coding role")]
    [InlineData("unverified alias")]
    [InlineData("non llama")]
    [InlineData("pooled generation")]
    [InlineData("image")]
    public void Does_not_bind_an_unproven_resident_tokenizer(string shape)
    {
        JsonObject request = Request(shape switch
        {
            "automatic" => "parux-auto", "implicit vendor default" => "claude-sonnet-4-5",
            "runtime alias only" => "local-default", "measured coding role" => "parux-code", _ => "parux-fast"
        });
        if (shape == "image")
            request["messages"]![0]!["content"] = new JsonArray(new JsonObject { ["type"] = "image_url" });
        TextLaunchBinding? launch = shape == "cold" ? null : Launch(Resident,
            shape == "unverified alias" ? "unsafe alias" : "served-exact",
            shape == "non llama" ? "text-vllm" : "text-vulkan",
            shape == "pooled generation" ? [new(Other, "pooled-fixture", 1, true)] : null);
        string? configuredRole = shape == "unassigned" ? null : shape == "different role model" ? Other : Resident;

        Assert.Null(ManagedAnthropicCountScope.Capture(request, launch, "parux-auto", _ => configuredRole));
    }

    [Theory]
    [InlineData("valid", 79, 3072)]
    [InlineData("no context proof", 79, null)]
    [InlineData("context smaller than reserve", 79, null)]
    [InlineData("stale before", null, null)]
    [InlineData("launch replaced during count", null, null)]
    [InlineData("role changed during count", null, null)]
    [InlineData("role changed during context", null, null)]
    [InlineData("different vendor role", null, null)]
    [InlineData("count unavailable", null, null)]
    public async Task Counts_the_exact_selected_render_payload_and_discards_stale_results(
        string shape, int? expectCount, int? expectCeiling)
    {
        var request = Request("claude-sonnet-4-5");
        string defaultRole = "parux-fast";
        TextLaunchBinding launch = Launch(Resident);
        string? role = Resident;
        var scope = Assert.IsType<ManagedAnthropicCountScope>(
            ManagedAnthropicCountScope.Capture(request, launch, defaultRole, selected =>
            {
                Assert.Equal("fast", selected);
                return role;
            }));
        if (shape == "stale before") role = Other;
        int counts = 0, props = 0;
        var result = await scope.MeasureAsync(request, () => scope.Matches(request, launch, defaultRole, _ => role),
            (payload, _) =>
            {
                counts++;
                Assert.Equal("served-exact", payload["model"]!.GetValue<string>());
                Assert.Equal(request["tools"]!.ToJsonString(), payload["tools"]!.ToJsonString());
                Assert.Equal(request["messages"]!.ToJsonString(), payload["messages"]!.ToJsonString());
                Assert.False(payload["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
                if (shape == "launch replaced during count") launch = Launch(Resident);
                if (shape == "role changed during count") role = Other;
                if (shape == "different vendor role") defaultRole = "parux-reasoning";
                return Task.FromResult<int?>(shape == "count unavailable" ? null : 79);
            },
            _ =>
            {
                props++;
                if (shape == "role changed during context") role = Other;
                return Task.FromResult<int?>(shape switch
                {
                    "no context proof" => null, "context smaller than reserve" => 512, _ => 4096
                });
            }, default);
        Assert.Equal(expectCount, result?.InputTokens);
        Assert.Equal(expectCeiling, result?.MaxInputTokens);
        Assert.Equal(shape == "stale before" ? 0 : 1, counts);
        Assert.Equal(expectCount is not null || shape == "role changed during context" ? 1 : 0, props);
        Assert.Equal("claude-sonnet-4-5", request["model"]!.GetValue<string>());
        Assert.False(request.ContainsKey("chat_template_kwargs"));
    }

    [Theory]
    [InlineData("""{"default_generation_settings":{"n_ctx":4096}}""", 4096)]
    [InlineData("""{"n_ctx":8192,"default_generation_settings":{"n_ctx":4096}}""", null)]
    [InlineData("""{"n_ctx":4096,"default_generation_settings":{"n_ctx":4096}}""", 4096)]
    [InlineData("""{"n_ctx":4096,"n_ctx":4096}""", null)]
    [InlineData("""{"default_generation_settings":{"n_Ctx":8192,"n_ctx":4096}}""", null)]
    [InlineData("""{"default_generation_settings":{"n_ctx":"4096"}}""", null)]
    [InlineData("""{"n_ctx":4096,"error":"not actually available"}""", null)]
    [InlineData("""{"n_ctx":4096,"Error":null}""", null)]
    public void Only_unambiguous_context_from_props_is_eligible_for_a_ceiling(string props, int? result) =>
        Assert.Equal(result, ManagedAnthropicCountScope.ParseContext(Encoding.UTF8.GetBytes(props)));

    [Theory]
    [InlineData("matched", 4096)]
    [InlineData("different model alias", null)]
    [InlineData("different model path", null)]
    [InlineData("not canonical", null)]
    public void Contradictory_props_model_evidence_cannot_certify_the_budget(string shape, int? expected)
    {
        var props = new JsonObject
        {
            ["n_ctx"] = 4096,
            [shape == "not canonical" ? "Model_alias" : "model_alias"] = shape == "different model alias" ? "other" : "served-exact",
            ["model_path"] = shape == "different model path" ? Other : Resident
        };
        Assert.Equal(expected, ManagedAnthropicCountScope.ParseContext(
            Encoding.UTF8.GetBytes(props.ToJsonString()), "served-exact", Resident));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, false, 0, 4096)]
    [InlineData(HttpStatusCode.PartialContent, false, 0, null)]
    [InlineData(HttpStatusCode.OK, true, 0, null)]
    [InlineData(HttpStatusCode.OK, false, 1, null)]
    public async Task Props_requires_whole_http_200_with_consistent_declared_bytes(
        HttpStatusCode status, bool range, int declarationDelta, int? expected)
    {
        using var client = new HttpClient(new PropsFixture(status, range, declarationDelta));
        Assert.Equal(expected, await ManagedAnthropicCountScope.ReadPropsAsync(client, "http://fixture.invalid", default));
    }

    private sealed class PropsFixture(HttpStatusCode status, bool range, int declarationDelta) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/props", request.RequestUri!.AbsolutePath);
            const string wire = """{"n_ctx":4096}""";
            var content = new StringContent(wire, Encoding.UTF8, "application/json");
            content.Headers.ContentLength = wire.Length + declarationDelta;
            if (range) content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-13/14");
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }
}
