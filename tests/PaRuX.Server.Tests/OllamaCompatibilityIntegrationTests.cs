using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Exercises the public Ollama-compatible HTTP routes through the actual ASP.NET application and
/// the OpenAI-compatible provider seam. The provider response is deterministic; no model process
/// or network dependency is involved.
/// </summary>
public sealed class OllamaCompatibilityIntegrationTests : IClassFixture<ApiSecurityTests.PaRuXFactory>,
    IClassFixture<OllamaCompatibilityIntegrationTests.RejectedRequestsFixture>
{
    private readonly ApiSecurityTests.PaRuXFactory _factory;
    private readonly RejectedRequestsFixture _rejected;

    public OllamaCompatibilityIntegrationTests(ApiSecurityTests.PaRuXFactory factory, RejectedRequestsFixture rejected)
    {
        _factory = factory;
        _rejected = rejected;
    }

    [Fact]
    public async Task Ps_endpoint_returns_ok_and_models_array_over_http()
    {
        using var provider = new RecordingProviderHandler("{}", "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.GetAsync("/api/ps");
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument output = JsonDocument.Parse(payload);
        Assert.True(output.RootElement.TryGetProperty("models", out JsonElement models));
        Assert.Equal(JsonValueKind.Array, models.ValueKind);
    }

    [Theory]
    [InlineData("{\"model\":\"parux-main\"}")]
    [InlineData("{\"name\":\"parux-main\"}")]
    [InlineData("{\"name\":\"PARUX-MAIN\",\"model\":\"parux-main\"}")]
    public async Task Show_endpoint_includes_required_sdk_metadata_without_inventing_alias_parameters(string selector)
    {
        using HttpClient client = CreateAuthenticatedClient(_factory);
        using HttpResponseMessage response = await client.PostAsync("/api/show", JsonBody(selector));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement info = payload.RootElement.GetProperty("model_info");
        Assert.Equal(JsonValueKind.Object, info.ValueKind);
        Assert.Empty(info.EnumerateObject());
        Assert.Equal("parux", payload.RootElement.GetProperty("details").GetProperty("family").GetString());
        Assert.True(payload.RootElement.TryGetProperty("capabilities", out JsonElement capabilities));
        Assert.Equal(JsonValueKind.Array, capabilities.ValueKind);
        Assert.Contains(capabilities.EnumerateArray(), c => c.GetString() == "completion");
    }

    [Theory]
    [InlineData("""{"model":"parux-main","name":"","system":"","template":"","verbose":false,"options":null}""", null)]
    [InlineData("""{"model":"parux-main","verbose":true}""", "verbose")]
    [InlineData("""{"model":"parux-main","runner":"fixture-value"}""", "runner")]
    [InlineData("""{"model":"parux-main","all_manifests":true}""", "all_manifests")]
    public async Task Show_http_preserves_normal_Go_metadata_and_refuses_unavailable_modes(string body, string? field)
    {
        using HttpClient client = CreateAuthenticatedClient(_factory);
        using HttpResponseMessage response = await client.PostAsync("/api/show", JsonBody(body));
        using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        if (field is null)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(payload.RootElement.GetProperty("model_info").EnumerateObject());
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("unsupported Ollama show option: " + field, payload.RootElement.GetProperty("error").GetString());
            Assert.False(payload.RootElement.TryGetProperty("model_info", out _));
        }
    }

    [Theory]
    [InlineData("/api/generate", """{"prompt":"test","stream":false,"stream":true}""")]
    [InlineData("/api/chat", """{"messages":[{"role":"user","content":"first","content":"second"}]}""")]
    [InlineData("/api/generate", """{"prompt":"test","options":{"seed":8,"see\u0064":9}}""")]
    [InlineData("/api/generate", """{"prompt":"test","format":{"type":"object","properties":{"name":{"type":"string","type":"number"}}}}""")]
    public async Task Completion_requests_reject_duplicate_members_before_provider_dispatch(string route, string body)
    {
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(route, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid request body", reply.RootElement.GetProperty("error").GetString());
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Fact]
    public async Task Unknown_well_formed_selector_is_not_advertised_as_a_supported_model()
    {
        using HttpClient client = CreateAuthenticatedClient(_factory);
        using var response = await client.PostAsync("/api/show", JsonBody("{\"model\":\"parux-test-absent-model\"}"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Tags_does_not_invent_inventory_timestamps_digests_or_sizes_for_logical_routes()
    {
        using HttpClient client = CreateAuthenticatedClient(_factory);
        using var response = await client.GetAsync("/api/tags");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var tags = document.RootElement.GetProperty("models").EnumerateArray().ToArray();
        Assert.Contains(tags, model => model.GetProperty("name").GetString() == "parux-main");
        Assert.All(tags, model =>
        {
            Assert.Equal(model.GetProperty("name").GetString(), model.GetProperty("model").GetString());
            Assert.False(model.TryGetProperty("modified_at", out _));
            Assert.False(model.TryGetProperty("digest", out _));
            Assert.False(model.TryGetProperty("size", out _));
            Assert.Equal("parux", model.GetProperty("details").GetProperty("family").GetString());
        });
    }

    [Fact]
    public async Task Tags_and_show_agree_on_the_local_embedding_container_over_http()
    {
        using HttpClient client = CreateAuthenticatedClient(_factory);
        using var list = await client.GetAsync("/api/tags");
        using var show = await client.PostAsync("/api/show",
            JsonBody(JsonSerializer.Serialize(new { model = LocalApiEmbeddingsService.ModelId })));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, show.StatusCode);
        using var tags = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        using var detail = JsonDocument.Parse(await show.Content.ReadAsStringAsync());
        var embedding = Assert.Single(tags.RootElement.GetProperty("models").EnumerateArray(),
            model => model.GetProperty("name").GetString() == LocalApiEmbeddingsService.ModelId);
        Assert.Equal("onnx", embedding.GetProperty("details").GetProperty("format").GetString());
        Assert.Equal(detail.RootElement.GetProperty("details").GetProperty("format").GetString(),
            embedding.GetProperty("details").GetProperty("format").GetString());
    }

    [Fact]
    public void Process_row_keeps_actual_file_size_but_not_synthetic_expiry_digest_or_vram()
    {
        var fixture = Directory.CreateTempSubdirectory("parux-ps-row-");
        try
        {
            string modelPath = Path.Combine(fixture.FullName, "fixture.gguf");
            File.WriteAllBytes(modelPath, new byte[7]);
            var row = OllamaCompatibilityEndpoints.DescribeRunningModel("local-default", modelPath);
            Assert.Equal("local-default", row["name"]);
            Assert.Equal("local-default", row["model"]);
            Assert.DoesNotContain("fixture", JsonSerializer.Serialize(row), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(7L, row["size"]);
            Assert.DoesNotContain("digest", row.Keys);
            Assert.DoesNotContain("expires_at", row.Keys);
            Assert.DoesNotContain("size_vram", row.Keys);
            Assert.DoesNotContain(fixture.FullName, JsonSerializer.Serialize(row), StringComparison.OrdinalIgnoreCase);
            File.Delete(modelPath);
            Assert.DoesNotContain("size", OllamaCompatibilityEndpoints.DescribeRunningModel("local-default", modelPath).Keys);
        }
        finally { fixture.Delete(true); }
    }

    [Fact]
    public async Task Embeddings_endpoint_rejects_missing_prompt_over_http()
    {
        using var provider = new RecordingProviderHandler("{}", "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/embeddings", JsonBody("{}"));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("prompt is required", payload, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A real client (or a fuzzer) can send any JSON value. Non-object bodies and wrong-typed
    /// fields used to surface as an empty HTTP 500; every Ollama route must reject them as an
    /// explicit 400 before any model work.</summary>
    [Theory]
    [InlineData("/api/chat", "[]")]
    [InlineData("/api/chat", "null")]
    [InlineData("/api/chat", "7")]
    [InlineData("/api/chat", "{\"model\": ")]
    [InlineData("/api/generate", "[]")]
    [InlineData("/api/generate", "\"text\"")]
    [InlineData("/api/show", "[]")]
    [InlineData("/api/show", "")]
    [InlineData("/api/show", "{}")]
    [InlineData("/api/show", "{\"model\":null}")]
    [InlineData("/api/show", "{\"model\":\"\\uD800\"}")]
    [InlineData("/api/show", "{\"model\":5,\"name\":\"parux-main\"}")]
    [InlineData("/api/show", "{\"model\":\"   \"}")]
    [InlineData("/api/show", "{\"model\":\"parux-main\",\"name\":\"another-model\"}")]
    [InlineData("/api/show", "{\"model\":\"parux-main\",\"model\":\"parux-main\"}")]
    [InlineData("/api/show", "{\"model\": ")]
    [InlineData("/api/embed", "[]")]
    [InlineData("/api/embed", "{\"model\":5,\"input\":\"x\"}")]
    [InlineData("/api/embed", "{\"model\":\"\",\"input\":\"x\"}")]
    [InlineData("/api/embeddings", "[]")]
    [InlineData("/api/embeddings", "null")]
    [InlineData("/api/embed", "{\"input\":\"x\"}")]
    [InlineData("/api/embed", "{\"model\":null,\"input\":\"x\"}")]
    [InlineData("/api/embed", "{\"model\":\"embeddinggemma\",\"model\":\"parux-embedding\",\"input\":\"x\"}")]
    [InlineData("/api/embeddings", "{\"prompt\":\"x\"}")]
    [InlineData("/api/embeddings", "{\"model\":\"parux-embedding\",\"prompt\":5}")]
    [InlineData("/api/embeddings", "{\"model\":\"embeddinggemma\",\"model\":\"parux-embedding\",\"prompt\":\"x\"}")]
    public async Task Malformed_request_bodies_are_rejected_with_400_never_500(string route, string body)
    {
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(route, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData("/api/generate", """{"model":"parux-main","stream":false,"prompt":"\uD800"}""")]
    [InlineData("/api/generate", """{"model":"pa\uDC00rux-main","stream":true,"prompt":"test"}""")]
    [InlineData("/api/generate", """{"model":"parux-main","stream":false,"prompt":"test","system":"\uD800A"}""")]
    [InlineData("/api/generate", """{"model":"parux-main","stream":true,"prompt":"test","options":{"stop":["\uD83Dx"]}}""")]
    [InlineData("/api/generate", """{"model":"parux-main","stream":false,"prompt":"test","format":"\uDC01"}""")]
    [InlineData("/api/generate", """{"model":"parux-main","stream":true,"pro\uD800mpt":"test"}""")]
    [InlineData("/api/chat", """{"model":"parux-main","stream":true,"messages":[{"role":"user","content":"\uD800"}]}""")]
    [InlineData("/api/chat", """{"model":"parux-main","stream":false,"messages":[{"role":"\uD800","content":"test"}]}""")]
    [InlineData("/api/chat", """{"model":"parux-main","stream":false,"messages":[{"role":"user","content":"test"}],"options":{"stop":"\uDC01"}}""")]
    [InlineData("/api/chat", """{"model":"parux-main","stream":true,"messages":[{"role":"user","co\uD800ntent":"test"}]}""")]
    public async Task Undecodable_request_strings_return_native_json_400_without_provider_calls(string route, string body)
    {
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(route, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var wire = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid request body", wire.RootElement.GetProperty("error").GetString());
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData("/api/generate", """{"model":"parux-main","stream":false,"prompt":"test \uD83D\uDE00"}""")]
    [InlineData("/api/chat", """{"model":"parux-main","stream":false,"messages":[{"role":"user","content":"test \uD83D\uDE00"}]}""")]
    public async Task Valid_supplementary_character_preserves_original_content(string route, string body)
    {
        const string answer = """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"controlled answer"}}]}""";
        using var provider = new RecordingProviderHandler(answer, "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        using HttpResponseMessage response = await client.PostAsync(route, JsonBody(body));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var request = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal("test 😀", request.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"parux-main","stream":false,"messages":[{"role":"user","content":"test"}]}""", """{"choices":[{"message":{"content":"partial private output"},"Finish_Reason":"content_filter"}],"usage":{"completion_tokens":9}}""")]
    [InlineData("/api/generate", """{"model":"parux-main","stream":false,"prompt":"test"}""", """{"choices":[{"message":{"content":"partial private output"},"finish_reason":false}],"usage":{"completion_tokens":9}}""")]
    public async Task Malformed_buffered_terminal_reports_native_502_without_partial_success(string route, string body, string providerBody)
    {
        using var provider = new RecordingProviderHandler(providerBody, "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        using HttpResponseMessage response = await client.PostAsync(route, JsonBody(body));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(provider.LastRequestBody);
        using JsonDocument wire = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("local model returned a malformed buffered finish reason", wire.RootElement.GetProperty("error").GetString());
        Assert.False(wire.RootElement.TryGetProperty("done", out _));
        Assert.False(wire.RootElement.TryGetProperty("eval_count", out _));
        Assert.False(wire.RootElement.TryGetProperty("response", out _));
        Assert.False(wire.RootElement.TryGetProperty("message", out _));
    }

    [Theory]
    [InlineData("/api/embed", "input")]
    [InlineData("/api/embeddings", "prompt")]
    public async Task Ollama_embedding_routes_return_404_instead_of_substituting_another_model(
        string route, string textField)
    {
        int callsBefore = _rejected.ProviderCalls;
        string body = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["model"] = "embeddinggemma",
            [textField] = "Why is the sky blue?"
        });
        using HttpResponseMessage response = await _rejected.PostAsync(route, body);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("parux-embedding", payload.RootElement.GetProperty("error").GetString());
        Assert.False(payload.RootElement.TryGetProperty("embedding", out _));
        Assert.False(payload.RootElement.TryGetProperty("embeddings", out _));
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Fact]
    public async Task Text_only_provider_image_rejection_is_reported_as_explicit_400_for_buffered_and_streamed_chat()
    {
        const string providerError = "{\"error\":{\"code\":500,\"message\":\"image input is not supported - hint: if this is unexpected, you may need to provide the mmproj\",\"type\":\"server_error\"}}";
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aX1EAAAAASUVORK5CYII=";
        foreach (bool stream in new[] { false, true })
        {
            using var provider = new RecordingProviderHandler(providerError, "application/json", HttpStatusCode.InternalServerError);
            using var providerHttp = new HttpClient(provider);
            using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
            using HttpClient client = CreateAuthenticatedClient(appFactory);

            using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody(
                "{\"model\":\"parux-main\",\"stream\":" + (stream ? "true" : "false")
                + ",\"messages\":[{\"role\":\"user\",\"content\":\"describe\",\"images\":[\"" + png + "\"]}]}"));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("image input is not supported", await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData(500, "image input is not supported", 400)]
    [InlineData(500, "IMAGE INPUT IS NOT SUPPORTED - hint", 400)]
    [InlineData(500, "out of memory", 500)]
    [InlineData(503, "image input is not supported", 503)]
    [InlineData(400, "bad", 400)]
    public void ClientFacingStatus_only_reclassifies_the_provider_vision_capability_error(int status, string body, int expected) =>
        Assert.Equal(expected, OllamaCompatibilityEndpoints.ClientFacingStatus(status, body));

    [Fact]
    public async Task Embed_endpoint_rejects_missing_input_over_http()
    {
        using var provider = new RecordingProviderHandler("{}", "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/embed", JsonBody("{}"));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("input is required", payload, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Responses_compatibility_route_normalizes_and_returns_chat_completion_over_http()
    {
        const string providerResponse = """
        {"id":"chatcmpl-responses","choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"local answer"}}],"usage":{"prompt_tokens":4,"completion_tokens":2}}
        """;
        using var provider = new RecordingProviderHandler(providerResponse, "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/v1/responses",
            JsonBody("{\"model\":\"parux-main\",\"input\":\"hello\",\"max_output_tokens\":24}"));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument output = JsonDocument.Parse(payload);
        Assert.Equal("completed", output.RootElement.GetProperty("status").GetString());
        Assert.Equal("local answer", output.RootElement.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal("hello", forwarded.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal(24, forwarded.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task Anthropic_compatibility_route_normalizes_and_returns_message_over_http()
    {
        const string providerResponse = """
        {"id":"chatcmpl-anthropic","choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"local answer"}}],"usage":{"prompt_tokens":4,"completion_tokens":2}}
        """;
        using var provider = new RecordingProviderHandler(providerResponse, "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/v1/messages",
            JsonBody("{\"model\":\"parux-main\",\"max_tokens\":24,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}"));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument output = JsonDocument.Parse(payload);
        Assert.Equal("message", output.RootElement.GetProperty("type").GetString());
        Assert.Equal("end_turn", output.RootElement.GetProperty("stop_reason").GetString());
        Assert.Equal("local answer", output.RootElement.GetProperty("content")[0].GetProperty("text").GetString());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal("hello", forwarded.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal(24, forwarded.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Theory]
    [InlineData("/v1/responses", "{\"input\":\"hello\",\"future_field\":true}")]
    [InlineData("/v1/messages", "{\"model\":\"parux-main\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"future_field\":true}")]
    public async Task Compatibility_routes_reject_unmapped_fields_before_calling_provider(string path, string body)
    {
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(path, body);
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("future_field", payload, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData(true, false, "\"model\":\" parux-main  \",", "parux-main", "standard")]
    [InlineData(false, true, "\"model\":\" parux-main \",", "parux-main", "standard")]
    [InlineData(false, false, "\"model\":\" parux-coding  \",", "parux-coding", "coding")]
    [InlineData(true, true, "\"model\":\" parux-reasoning \",", "parux-reasoning", "reasoning")]
    [InlineData(true, false, "\"model\":\"PARUX-CODING\",", "PARUX-CODING", "coding")]
    [InlineData(false, true, "\"model\":\"parux-reasoning\",", "parux-reasoning", "reasoning")]
    public async Task Completion_receipts_carry_the_same_logical_selector_as_routing(
        bool generate, bool stream, string modelField, string logicalSelector, string role)
    {
        const string buffered = """
            {"model":"provider-private-name","choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"answer"}}],"usage":{"completion_tokens":2}}
            """;
        const string streamed = "data: {\"model\":\"provider-private-name\",\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"completion_tokens\":2}}\n\n" +
            "data: [DONE]\n\n";
        using var provider = new RecordingProviderHandler(stream ? streamed : buffered, stream ? "text/event-stream" : "application/json");
        using var providerHttp = new HttpClient(provider);
        var router = new FakeRoleRouter { Succeed = true };
        using var appFactory = CreateConfiguredFactory(router, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string input = generate ? "\"prompt\":\"test\"" : "\"messages\":[{\"role\":\"user\",\"content\":\"test\"}]";
        string body = "{" + modelField + input + ",\"stream\":" + (stream ? "true" : "false") + "}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await client.PostAsync(generate ? "/api/generate" : "/api/chat", JsonBody(body), deadline.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(role, Assert.Single(router.Calls).Request.Role);
        string[] lines = (await response.Content.ReadAsStringAsync(deadline.Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(stream ? 2 : 1, lines.Length);
        using JsonDocument first = JsonDocument.Parse(lines[0]);
        Assert.Equal(logicalSelector, first.RootElement.GetProperty("model").GetString());
        Assert.Equal("answer", generate ? first.RootElement.GetProperty("response").GetString()
            : first.RootElement.GetProperty("message").GetProperty("content").GetString());
        using JsonDocument terminal = JsonDocument.Parse(lines[^1]);
        Assert.Equal(logicalSelector, terminal.RootElement.GetProperty("model").GetString());
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.RootElement.GetProperty("done_reason").GetString());
        Assert.Equal(2, terminal.RootElement.GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData("/api/generate", """{"prompt":"test","stream":false}""")]
    [InlineData("/api/generate", """{"model":null,"prompt":"test","stream":true}""")]
    [InlineData("/api/chat", """{"model":"  ","messages":[{"role":"user","content":"test"}],"stream":false}""")]
    [InlineData("/api/chat", """{"model":" unknown ","messages":[{"role":"user","content":"test"}],"stream":true}""")]
    public async Task Native_selector_label_does_not_change_gateway_admission(string path, string body)
    {
        int callsBefore = _rejected.ProviderCalls;
        using var response = await _rejected.PostAsync(path, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(payload.RootElement.TryGetProperty("model", out _));
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","tools":[]""")]
    [InlineData(""","tools":[{"function":{"name":"Weather"}}]""")]
    public async Task Buffered_chat_refuses_provider_proposals_outside_the_offered_set(string toolField)
    {
        const string upstream = """
            {"choices":[{"finish_reason":"tool_calls","message":{"content":"private fixture text","tool_calls":[
                {"type":"function","function":{"name":"weather","arguments":"{}"}}
            ]}}]}
            """;
        using var provider = new RecordingProviderHandler(upstream, "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string request = """{"model":"parux-main","stream":false,"messages":[{"role":"user","content":"Weather"}]""" + toolField + "}";

        using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody(request));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.NotNull(provider.LastRequestBody);
        using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("offered", payload.RootElement.GetProperty("error").GetString()!);
        Assert.False(payload.RootElement.TryGetProperty("done", out _));
        Assert.False(payload.RootElement.TryGetProperty("message", out _));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Offered_tools_over_http_preserve_length_only_without_unconfirmed_proposals(bool stream, bool proposes)
    {
        string item = """[{"id":"fixture_call","index":0,"type":"function","function":{"name":"weather","arguments":"{}"}}]""";
        string request = """{"model":"parux-main","stream":$stream,"think":false,"options":{"num_predict":3},"messages":[{"role":"user","content":"Weather"}],"tools":[{"function":{"name":"weather"}}]}"""
            .Replace("$stream", stream ? "true" : "false", StringComparison.Ordinal);
        string output = proposes ? """{"content":"","tool_calls":$calls}""".Replace("$calls", item, StringComparison.Ordinal)
            : """{"content":"limited text"}""";
        string providerBody = stream
            ? "data: " + """{"choices":[{"delta":$output,"finish_reason":"length"}]}""".Replace("$output", output, StringComparison.Ordinal)
                + "\n\ndata: [DONE]\n\n"
            : """{"choices":[{"message":$output,"finish_reason":"length"}]}""".Replace("$output", output, StringComparison.Ordinal);
        using var provider = new RecordingProviderHandler(providerBody, stream ? "text/event-stream" : "application/json");
        using var providerHttp = new HttpClient(provider);
        using var factory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using var client = CreateAuthenticatedClient(factory);
        using var response = await client.PostAsync("/api/chat", JsonBody(request));
        string wire = await response.Content.ReadAsStringAsync();
        if (proposes)
        {
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Contains("\"error\"", wire);
            Assert.DoesNotContain("fixture_call", wire);
            Assert.DoesNotContain("\"tool_calls\"", wire);
            Assert.DoesNotContain("\"done\":true", wire);
            return;
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string[] frames = wire.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var terminal = JsonDocument.Parse(frames[^1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("length", terminal.RootElement.GetProperty("done_reason").GetString());
        Assert.Contains("limited text", wire);
        Assert.DoesNotContain("\"tool_calls\"", wire);
        using var forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal(3, forwarded.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task Buffered_chat_translates_vision_schema_tools_and_returns_tool_usage_over_http()
    {
        const string providerResponse = """
        {
          "id":"chatcmpl-ollama-buffered",
          "choices":[{
            "finish_reason":"tool_calls",
            "message":{"role":"assistant","content":"","tool_calls":[
              {"id":"call_weather","type":"function","function":{"name":"weather","arguments":"{\"city\":\"Turin\"}"}}
            ]}
          }],
          "usage":{"prompt_tokens":13,"completion_tokens":5}
        }
        """;
        using var provider = new RecordingProviderHandler(providerResponse, "application/json");
        using var providerHttp = new HttpClient(provider);
        var router = new FakeRoleRouter { Succeed = true };
        using var appFactory = CreateConfiguredFactory(router, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        const string image = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl8mWQAAAAASUVORK5CYII=";
        const string requestBody = """
        {
          "model":"parux-coding",
          "stream":false,
          "think":true,
          "options":{"temperature":0.2,"top_p":0.7,"seed":19,"stop":["END"],"num_predict":80},
          "messages":[{"role":"user","content":"Inspect this and check weather","images":["IMAGE_PLACEHOLDER"]}],
          "tools":[{"type":"function","function":{"name":"weather","description":"Look up weather","parameters":{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}}}]
        }
        """;
        string body = requestBody.Replace("IMAGE_PLACEHOLDER", image, StringComparison.Ordinal);

        using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody(body));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument actual = JsonDocument.Parse(payload);
        JsonElement root = actual.RootElement;
        Assert.Equal("parux-coding", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("done").GetBoolean());
        Assert.Equal("tool_calls", root.GetProperty("done_reason").GetString());
        Assert.Equal(13, root.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(5, root.GetProperty("eval_count").GetInt32());
        JsonElement returnedCall = root.GetProperty("message").GetProperty("tool_calls")[0];
        Assert.Equal("weather", returnedCall.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("Turin", returnedCall.GetProperty("function").GetProperty("arguments").GetProperty("city").GetString());

        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        JsonElement upstream = forwarded.RootElement;
        Assert.Equal("local-default", upstream.GetProperty("model").GetString());
        Assert.Equal(0.2, upstream.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(0.7, upstream.GetProperty("top_p").GetDouble(), 3);
        Assert.Equal(19, upstream.GetProperty("seed").GetInt32());
        Assert.Equal(80, upstream.GetProperty("max_tokens").GetInt32());
        Assert.True(upstream.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.Equal("weather", upstream.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        JsonElement parts = upstream.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("Inspect this and check weather", parts[0].GetProperty("text").GetString());
        Assert.Equal("data:image/png;base64," + image,
            parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("coding", Assert.Single(router.Calls).Request.Role);
    }

    [Fact]
    public async Task Streaming_chat_returns_valid_ndjson_with_thinking_finish_reason_and_real_usage()
    {
        const string firstEvent = "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\n";
        const string remainingEvents =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"plan\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":9,\"completion_tokens\":2}}\n\n" +
            "data: [DONE]\n\n";
        using var provider = new GatedSseProviderHandler(firstEvent, remainingEvents);
        using var providerHttp = new HttpClient(provider);
        var router = new FakeRoleRouter { Succeed = true };
        using var appFactory = CreateConfiguredFactory(router, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        const string requestBody = """
        {"model":"parux-reasoning","messages":[{"role":"user","content":"solve"}],"stream":true,"think":true}
        """;

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat") { Content = JsonBody(requestBody) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        HttpResponseMessage? response = null;
        var lines = new List<string>();
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
            Stream resultStream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var reader = new StreamReader(resultStream, Encoding.UTF8, leaveOpen: true);
            string firstFrame = Assert.IsType<string>(
                await reader.ReadLineAsync(deadline.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            lines.Add(firstFrame);
            using (JsonDocument first = JsonDocument.Parse(firstFrame))
                Assert.Equal("answer", first.RootElement.GetProperty("message").GetProperty("content").GetString());

            // The provider cannot finish until the client observes the first frame. If the
            // adapter buffers completion before writing, only the failing test's cleanup opens the gate.
            await provider.UpstreamReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
            provider.ReleaseRemainingEvents();
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
                if (!string.IsNullOrWhiteSpace(line)) lines.Add(line);
        }
        finally
        {
            // Own teardown even if headers, the first frame, or EOF fail. Unblock the fake
            // before disposing the response/TestServer, including on an assertion failure.
            Task cancel = deadline.CancelAsync();
            provider.ReleaseRemainingEvents();
            try { await cancel; }
            finally { response?.Dispose(); }
        }

        Assert.Equal(3, lines.Count);
        JsonDocument[] parsedFrames = lines.Select(line => JsonDocument.Parse(line)).ToArray();
        Assert.Contains(parsedFrames, frame => frame.RootElement.TryGetProperty("message", out JsonElement message)
            && message.TryGetProperty("thinking", out JsonElement thinking) && thinking.GetString() == "plan");
        foreach (JsonDocument frame in parsedFrames)
            Assert.True(frame.RootElement.TryGetProperty("done", out _), "Every streamed Ollama frame must be valid JSON with a done flag.");

        JsonElement terminal = parsedFrames[^1].RootElement;
        Assert.True(terminal.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.GetProperty("done_reason").GetString());
        Assert.Equal(9, terminal.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, terminal.GetProperty("eval_count").GetInt32());
        // 4997daec7: the whole request is measured; no other duration is invented.
        Assert.True(terminal.GetProperty("total_duration").GetInt64() > 0);
        Assert.False(terminal.TryGetProperty("eval_duration", out _));
        foreach (JsonDocument frame in parsedFrames) frame.Dispose();
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.True(forwarded.RootElement.GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData("/api/chat", false)]
    [InlineData("/api/generate", true)]
    public async Task Framed_done_finishes_ollama_stream_before_upstream_http_body_closes(string path, bool generate)
    {
        string done = generate ? "data:[DONE]\r\r" : ": heartbeat\r\nid: 7\r\nevent: message\r\ndata: [DONE]\r\n\r\n";
        string terminalEvents =
            "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":9,\"completion_tokens\":2}}\n\n" +
            done;
        // It is impossible to read the next upstream chunk or reach physical EOF unless cleanup
        // releases the gate. The terminator is fragmented across upstream reads, not idealized EOF.
        const string postTerminal = "data: {\"choices\":[{\"delta\":{\"content\":\"must not escape\"}}]}\n\n";
        using var provider = new GatedSseProviderHandler(terminalEvents, postTerminal);
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonBody(OllamaStreamBody(generate))
        };
        HttpResponseMessage? response = null;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

            using JsonDocument first = JsonDocument.Parse(Assert.IsType<string>(
                await reader.ReadLineAsync(deadline.Token)));
            Assert.False(first.RootElement.GetProperty("done").GetBoolean());
            Assert.Equal("answer", generate
                ? first.RootElement.GetProperty("response").GetString()
                : first.RootElement.GetProperty("message").GetProperty("content").GetString());

            using JsonDocument terminal = JsonDocument.Parse(Assert.IsType<string>(
                await reader.ReadLineAsync(deadline.Token)));
            Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
            Assert.Equal("stop", terminal.RootElement.GetProperty("done_reason").GetString());
            Assert.Equal(9, terminal.RootElement.GetProperty("prompt_eval_count").GetInt32());
            Assert.Equal(2, terminal.RootElement.GetProperty("eval_count").GetInt32());
            Assert.Null(await reader.ReadLineAsync(deadline.Token));
            Assert.True(provider.UpstreamDisposed.Task.IsCompletedSuccessfully);
            Assert.False(provider.UpstreamReadBlocked.Task.IsCompleted);
        }
        finally
        {
            // Ensure the old implementation fails on its deadline, never hangs the whole suite.
            Task cancel = deadline.CancelAsync();
            provider.ReleaseRemainingEvents();
            try { await cancel; }
            finally { response?.Dispose(); }
        }
    }

    [Theory]
    [InlineData("/api/chat", false, "data: [DONE]")]
    [InlineData("/api/generate", true, "data: [DONE] extra\n\n")]
    [InlineData("/api/chat", false, "data: [DONE]\ndata: x\n\n")]
    [InlineData("/api/generate", true, "data: [DONE]\n")]
    [InlineData("/api/chat", false, "data\ndata: [DONE]\n\n")]
    [InlineData("/api/generate", true, "event: custom\ndata: [DONE]\n\n")]
    [InlineData("/api/chat", false, "data: [DONE] \n\n")]
    [InlineData("/api/generate", true, "data:  [DONE]\n\n")]
    [InlineData("/api/chat", false, "data: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n")]
    [InlineData("/api/generate", true, "event: custom\ndata: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\n")]
    [InlineData("/api/chat", false, "data:\ndata: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\n")]
    public async Task An_incomplete_or_inexact_ollama_terminal_event_never_becomes_a_success(string path, bool generate, string marker)
    {
        using var provider = new RecordingProviderHandler(
            "data: {\"choices\":[{\"delta\":{\"content\":\"partial answer\"}}]}\n\n" + marker, "text/event-stream");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using HttpResponseMessage response = await client.PostAsync(path, JsonBody(OllamaStreamBody(generate)), deadline.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // answer already started
        string[] lines = (await response.Content.ReadAsStringAsync(deadline.Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using JsonDocument first = JsonDocument.Parse(lines[0]);
        Assert.False(first.RootElement.GetProperty("done").GetBoolean());
        using JsonDocument terminal = JsonDocument.Parse(lines[1]);
        Assert.Equal("error", terminal.RootElement.GetProperty("done_reason").GetString());
        Assert.Contains("before the model finished", terminal.RootElement.GetProperty("error").GetString());
    }

    private static string OllamaStreamBody(bool generate) => generate
        ? """{"model":"parux-reasoning","prompt":"test","stream":true}"""
        : """{"model":"parux-reasoning","messages":[{"role":"user","content":"test"}],"stream":true}""";

    [Fact]
    public async Task Closing_a_partial_ollama_response_cancels_the_blocked_upstream_body()
    {
        const string firstEvent = "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\n";
        using var provider = new GatedSseProviderHandler(firstEvent, "data: [DONE]\n\n");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/generate")
        {
            Content = JsonBody("""{"model":"parux-reasoning","prompt":"test","stream":true}""")
        };
        HttpResponseMessage? response = null;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token), Encoding.UTF8, leaveOpen: true);
            using JsonDocument frame = JsonDocument.Parse(Assert.IsType<string>(await reader.ReadLineAsync(deadline.Token)));
            Assert.Equal("answer", frame.RootElement.GetProperty("response").GetString());
            Assert.False(frame.RootElement.GetProperty("done").GetBoolean());
            await provider.UpstreamReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);

            // The read is still gated. Only disposing the downstream response can cancel it.
            response.Dispose();
            response = null;
            await provider.UpstreamCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
        }
        finally
        {
            provider.ReleaseRemainingEvents();
            response?.Dispose();
        }
    }

    [Fact]
    public async Task Gated_SSE_fixture_preserves_partial_segments_and_waits_for_release()
    {
        using var stream = new GatedSseStream("abcde", "fghij");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] buffer = new byte[2];
        Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty, deadline.Token));
        Assert.Equal(2, await stream.ReadAsync(buffer.AsMemory(), deadline.Token));
        Assert.Equal("ab", Encoding.UTF8.GetString(buffer));
        Assert.Equal(2, await stream.ReadAsync(buffer.AsMemory(), deadline.Token));
        Assert.Equal("cd", Encoding.UTF8.GetString(buffer));
        Assert.Equal(1, await stream.ReadAsync(buffer.AsMemory(), deadline.Token));
        Assert.Equal((byte)'e', buffer[0]);

        try
        {
            Task<int> pending = stream.ReadAsync(buffer.AsMemory(), deadline.Token).AsTask();
            await stream.UpstreamReadBlocked.Task.WaitAsync(deadline.Token);
            Assert.False(pending.IsCompleted);
            stream.ReleaseRemainingEvents();
            Assert.Equal(2, await pending.WaitAsync(deadline.Token));
            Assert.Equal("fg", Encoding.UTF8.GetString(buffer));
            Assert.Equal(2, await stream.ReadAsync(buffer.AsMemory(), deadline.Token));
            Assert.Equal("hi", Encoding.UTF8.GetString(buffer));
            Assert.Equal(1, await stream.ReadAsync(buffer.AsMemory(), deadline.Token));
            Assert.Equal((byte)'j', buffer[0]);
            Assert.Equal(0, await stream.ReadAsync(buffer.AsMemory(), deadline.Token));
        }
        finally
        {
            stream.ReleaseRemainingEvents();
        }
    }

    [Fact]
    public async Task Streaming_chat_keeps_both_text_chunks_and_finish_but_omits_stale_partial_usage()
    {
        const string upstream = "data: {\"choices\":[]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"first\"}}],\"usage\":{\"prompt_tokens\":null,\"completion_tokens\":4}}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\" second\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":\"unknown\",\"completion_tokens\":-1}}\n\n" +
            "data: [DONE]\n\n";
        using var provider = new RecordingProviderHandler(upstream, "text/event-stream");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody(
            """{"model":"parux-main","messages":[{"role":"user","content":"one phrase"}],"stream":true}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string[] rows = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, rows.Length);
        using JsonDocument first = JsonDocument.Parse(rows[0]);
        using JsonDocument second = JsonDocument.Parse(rows[1]);
        using JsonDocument terminal = JsonDocument.Parse(rows[2]);
        Assert.Equal("first", first.RootElement.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(" second", second.RootElement.GetProperty("message").GetProperty("content").GetString());
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.RootElement.GetProperty("done_reason").GetString());
        Assert.False(terminal.RootElement.TryGetProperty("eval_count", out _));
        Assert.False(terminal.RootElement.TryGetProperty("prompt_eval_count", out _));
    }

    [Fact]
    public async Task Streaming_chat_refuses_a_malformed_selected_choice_instead_of_reporting_success()
    {
        // 69c18b27f: a null selected choice is not a heartbeat.
        using var provider = new RecordingProviderHandler(
            "data: {\"choices\":[null]}\n\ndata: [DONE]\n\n", "text/event-stream");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody(
            """{"model":"parux-main","messages":[{"role":"user","content":"one phrase"}],"stream":true}"""));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Fact]
    public async Task Json_schema_chat_roundtrips_the_exact_schema_and_structured_answer_over_http()
    {
        const string schema = "{\"type\":\"object\",\"properties\":{\"answer\":{\"type\":\"string\"}},\"required\":[\"answer\"],\"additionalProperties\":false}";
        const string providerResponse = """
        {"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"{\"answer\":\"forty-two\"}"}}]}
        """;
        using var provider = new RecordingProviderHandler(providerResponse, "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string requestBody = "{\"model\":\"parux-main\",\"stream\":false,\"format\":" + schema
            + ",\"messages\":[{\"role\":\"user\",\"content\":\"Answer as JSON\"}]}";

        using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody(requestBody));
        using JsonDocument actual = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string ollamaContent = actual.RootElement.GetProperty("message").GetProperty("content").GetString()!;
        using JsonDocument returnedStructuredAnswer = JsonDocument.Parse(ollamaContent);
        Assert.Equal("forty-two", returnedStructuredAnswer.RootElement.GetProperty("answer").GetString());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        JsonElement schemaFormat = forwarded.RootElement.GetProperty("response_format");
        Assert.Equal("json_schema", schemaFormat.GetProperty("type").GetString());
        JsonElement forwardedSchema = schemaFormat.GetProperty("json_schema").GetProperty("schema");
        Assert.Equal("object", forwardedSchema.GetProperty("type").GetString());
        Assert.Equal("string", forwardedSchema.GetProperty("properties").GetProperty("answer").GetProperty("type").GetString());
        Assert.Equal("answer", forwardedSchema.GetProperty("required")[0].GetString());
        Assert.False(forwardedSchema.GetProperty("additionalProperties").GetBoolean());
    }

    private const string ProviderLogprobs = """
        {"content":[{"id":1337,"token":"Hi","logprob":-0.25,"bytes":[72,105],
          "top_logprobs":[{"token":"Hey","logprob":-1.75,"bytes":null}]}]}
        """;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Native_chat_and_generate_translate_requested_probability_rows(bool generate, bool stream)
    {
        string scores = ProviderLogprobs.Replace("\n", "", StringComparison.Ordinal);
        string upstream = stream
            ? "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"},\"logprobs\":" + scores +
              "}]}\n\ndata: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
            : "{\"choices\":[{\"message\":{\"content\":\"Hi\"},\"finish_reason\":\"stop\",\"logprobs\":" + scores + "}]}";
        using var provider = new RecordingProviderHandler(upstream, stream ? "text/event-stream" : "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        var request = new System.Text.Json.Nodes.JsonObject
        {
            ["model"] = "parux-main", ["stream"] = stream, ["logprobs"] = true, ["top_logprobs"] = 1
        };
        if (generate) request["prompt"] = "Say hi";
        else request["messages"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"role":"user","content":"Say hi"}]""");
        using HttpResponseMessage response = await client.PostAsync(generate ? "/api/generate" : "/api/chat", JsonBody(request.ToJsonString()));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string[] frames = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(stream ? 2 : 1, frames.Length);
        using JsonDocument actual = JsonDocument.Parse(frames[0]);
        JsonElement frame = actual.RootElement;
        Assert.Equal("Hi", (generate ? frame.GetProperty("response") : frame.GetProperty("message").GetProperty("content")).GetString());
        JsonElement row = Assert.Single(frame.GetProperty("logprobs").EnumerateArray());
        Assert.Equal("Hi", row.GetProperty("token").GetString());
        Assert.Equal(-0.25, row.GetProperty("logprob").GetDouble());
        Assert.Equal(new[] { 72, 105 }, row.GetProperty("bytes").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        Assert.False(row.TryGetProperty("id", out _));
        JsonElement alternative = Assert.Single(row.GetProperty("top_logprobs").EnumerateArray());
        Assert.Equal("Hey", alternative.GetProperty("token").GetString());
        Assert.Equal(-1.75, alternative.GetProperty("logprob").GetDouble());
        Assert.False(alternative.TryGetProperty("bytes", out _));
        using JsonDocument terminal = JsonDocument.Parse(frames[^1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.RootElement.GetProperty("done_reason").GetString());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.True(forwarded.RootElement.GetProperty("logprobs").GetBoolean());
        Assert.Equal(1, forwarded.RootElement.GetProperty("top_logprobs").GetInt32());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Missing_requested_probabilities_fail_explicitly_but_unrequested_payload_is_ignored(bool stream, bool requested)
    {
        string upstream = stream
            ? "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"},\"logprobs\":null}]}\n\ndata: [DONE]\n\n"
            : """{"choices":[{"message":{"content":"Hi"},"logprobs":null}]}""";
        using var provider = new RecordingProviderHandler(upstream, stream ? "text/event-stream" : "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string body = "{\"model\":\"parux-main\",\"prompt\":\"Say hi\",\"stream\":" + (stream ? "true" : "false")
            + ",\"logprobs\":" + (requested ? "true" : "false") + "}";
        using HttpResponseMessage response = await client.PostAsync("/api/generate", JsonBody(body));
        string payload = await response.Content.ReadAsStringAsync();
        Assert.Equal(requested ? HttpStatusCode.BadGateway : HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(requested ? "token log probabilities" : "Hi", payload);
        Assert.DoesNotContain("\"logprobs\"", payload);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Zero_alternatives_without_logprobs_is_a_native_no_op(bool generate, bool explicitFalse)
    {
        const string upstream = """{"choices":[{"message":{"content":"Hi"},"finish_reason":"stop"}]}""";
        using var provider = new RecordingProviderHandler(upstream, "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        var request = new System.Text.Json.Nodes.JsonObject
        {
            ["model"] = "parux-main", ["stream"] = false, ["top_logprobs"] = 0
        };
        if (generate) request["prompt"] = "Say hi";
        else request["messages"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"role":"user","content":"Say hi"}]""");
        if (explicitFalse) request["logprobs"] = false;
        using HttpResponseMessage response = await client.PostAsync(generate ? "/api/generate" : "/api/chat", JsonBody(request.ToJsonString()));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument frame = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(frame.RootElement.GetProperty("done").GetBoolean());
        Assert.False(frame.RootElement.TryGetProperty("logprobs", out _));
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.False(forwarded.RootElement.TryGetProperty("top_logprobs", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requested_probabilities_without_supported_content_evidence_fail_for_thinking_or_tools(bool think)
    {
        string upstream = think
            ? "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Thinking\"}}]}\n\ndata: [DONE]\n\n"
            : """
              {"choices":[{"finish_reason":"tool_calls","message":{"content":"","tool_calls":[
                {"type":"function","function":{"name":"weather","arguments":"{}"}}]}}]}
              """;
        using var provider = new RecordingProviderHandler(upstream, think ? "text/event-stream" : "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string request = think
            ? """{"model":"parux-main","prompt":"Say hi","stream":true,"think":true,"logprobs":true}"""
            : """{"model":"parux-main","messages":[{"role":"user","content":"Weather"}],"stream":false,"logprobs":true,"tools":[{"function":{"name":"weather"}}]}""";

        using HttpResponseMessage response = await client.PostAsync(think ? "/api/generate" : "/api/chat", JsonBody(request));
        Assert.Equal(think ? HttpStatusCode.OK : HttpStatusCode.BadGateway, response.StatusCode);
        string[] frames = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(think ? 2 : 1, frames.Length);
        if (think) Assert.Contains("Thinking", frames[0]);
        using JsonDocument error = JsonDocument.Parse(frames[^1]);
        Assert.Contains("token log probabilities", error.RootElement.GetProperty("error").GetString()!);
        if (think) Assert.Equal("error", error.RootElement.GetProperty("done_reason").GetString());
    }

    [Fact]
    public async Task Malformed_stream_probabilities_after_valid_output_send_an_error_not_normal_completion()
    {
        string score = ProviderLogprobs.Replace("\n", "", StringComparison.Ordinal);
        string first = "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"},\"logprobs\":" + score + "}]}\n\n";
        string bad = "data: {\"choices\":[{\"delta\":{\"content\":\"Do not publish\"},\"logprobs\":"
            + score.Replace("105", "256", StringComparison.Ordinal) + "}]}\n\ndata: [DONE]\n\n";
        using var provider = new RecordingProviderHandler(first + bad, "text/event-stream");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/generate", JsonBody(
            """{"model":"parux-main","prompt":"Say hi","stream":true,"logprobs":true,"top_logprobs":1}"""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string[] frames = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, frames.Length);
        Assert.Contains("Hi", frames[0]);
        Assert.DoesNotContain("Do not publish", frames[1]);
        using JsonDocument error = JsonDocument.Parse(frames[1]);
        Assert.Equal("error", error.RootElement.GetProperty("done_reason").GetString());
        Assert.Contains("token log probabilities", error.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Buffered_generate_translates_system_and_prompt_and_returns_generate_shape()
    {
        const string providerResponse = """
        {"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"Hello from the local model."}}],"usage":{"prompt_tokens":6,"completion_tokens":5}}
        """;
        using var provider = new RecordingProviderHandler(providerResponse, "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/generate", JsonBody(
            "{\"model\":\"parux-main\",\"system\":\"Be concise\",\"prompt\":\"Say hello\",\"stream\":false}"));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument actual = JsonDocument.Parse(payload);
        Assert.Equal("Hello from the local model.", actual.RootElement.GetProperty("response").GetString());
        Assert.Equal("stop", actual.RootElement.GetProperty("done_reason").GetString());
        Assert.Equal(6, actual.RootElement.GetProperty("prompt_eval_count").GetInt32());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal("system", forwarded.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("Be concise", forwarded.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("Say hello", forwarded.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Client_cancellation_is_forwarded_to_the_streaming_provider_request()
    {
        using var provider = new CancellationObservingProviderHandler();
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = JsonBody("{\"model\":\"parux-main\",\"messages\":[{\"role\":\"user\",\"content\":\"wait\"}],\"stream\":true}")
        };
        using var cancellation = new CancellationTokenSource();

        Task<HttpResponseMessage> pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
        await provider.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));   // generous: the full suite runs thousands of tests in parallel
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await provider.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData("{\"model\":\"parux-main\",\"messages\":[{\"role\":\"user\",\"content\":\"x\"}],\"keep_alive\":\"5m\"}", "keep_alive")]
    [InlineData("{\"model\":\"parux-main\",\"stream\":\"false\",\"messages\":[{\"role\":\"user\",\"content\":\"x\"}]}", "stream' must be a boolean")]
    [InlineData("{\"model\":\"parux-main\",\"messages\":[{\"role\":\"user\",\"content\":\"x\"}],\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"weather\"},\"vendor_extension\":true}]}", "tool field 'vendor_extension'")]
    [InlineData("{\"model\":\"parux-main\",\"messages\":[{\"role\":\"user\",\"content\":\"x\",\"vendor_extension\":true}]}", "message field 'vendor_extension'")]
    [InlineData("{not-json", "invalid request body")]
    public async Task Unsupported_or_malformed_requests_fail_explicitly_without_calling_provider(string body, string expected)
    {
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync("/api/chat", body);
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expected, payload, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    private const string ChatMsg = "\"messages\":[{\"role\":\"user\",\"content\":\"x\"}]";

    [Theory]
    // /api/chat: every dropped-field candidate is rejected explicitly, never ignored.
    [InlineData("/api/chat", "{\"model\":\"parux-main\"," + ChatMsg + ",\"options\":{\"num_ctx\":4096}}", "option 'num_ctx'")]
    [InlineData("/api/chat", "{\"model\":\"parux-main\"," + ChatMsg + ",\"options\":{\"mirostat\":2}}", "option 'mirostat'")]
    [InlineData("/api/chat", "{\"model\":\"parux-main\"," + ChatMsg + ",\"format\":\"yaml\"}", "format 'yaml'")]
    [InlineData("/api/chat", "{\"model\":\"parux-main\"," + ChatMsg + ",\"think\":\"high\"}", "think level")]
    [InlineData("/api/chat", "{\"model\":\"parux-main\"," + ChatMsg + ",\"keep_alive\":0}", "keep_alive")]
    [InlineData("/api/chat", "{\"model\":\"parux-main\"," + ChatMsg + ",\"truncate\":false}", "request field 'truncate'")]
    [InlineData("/api/chat", "{\"model\":\"parux-main\"," + ChatMsg + ",\"template\":\"x\"}", "request field 'template'")]
    // /api/generate
    [InlineData("/api/generate", "{\"model\":\"parux-main\",\"prompt\":\"x\",\"suffix\":\"y\"}", "suffix")]
    [InlineData("/api/generate", "{\"model\":\"parux-main\",\"prompt\":\"x\",\"raw\":true}", "raw prompt mode")]
    [InlineData("/api/generate", "{\"model\":\"parux-main\",\"prompt\":\"x\",\"keep_alive\":\"10m\"}", "keep_alive")]
    [InlineData("/api/generate", "{\"model\":\"parux-main\",\"prompt\":\"x\",\"options\":{\"num_gpu\":1}}", "option 'num_gpu'")]
    [InlineData("/api/generate", "{\"model\":\"parux-main\",\"prompt\":\"x\",\"tools\":[]}", "request field 'tools'")]
    [InlineData("/api/generate", "{\"model\":\"parux-main\",\"prompt\":\"x\",\"context\":[1,2]}", "request field 'context'")]
    [InlineData("/api/generate", "{\"model\":\"parux-main\",\"prompt\":\"x\",\"images\":\"notanarray\"}", "images")]
    // /api/embed and /api/embeddings
    [InlineData("/api/embed", "{\"model\":\"parux-embedding\",\"input\":\"x\",\"truncate\":\"false\"}", "truncate")]
    [InlineData("/api/embeddings", "{\"model\":\"parux-embedding\",\"prompt\":\"x\",\"truncate\":false}", "truncate")]
    [InlineData("/api/embed", "{\"model\":\"parux-embedding\",\"input\":\"x\",\"keep_alive\":\"5m\"}", "keep_alive")]
    [InlineData("/api/embed", "{\"model\":\"parux-embedding\",\"input\":\"x\",\"options\":{\"num_ctx\":8}}", "options")]
    [InlineData("/api/embed", "{\"model\":\"parux-embedding\",\"input\":\"x\",\"dimensions\":-1}", "dimensions")] // 80773046b: smaller positive sizes are now honoured
    [InlineData("/api/embed", "{\"model\":\"parux-embedding\",\"input\":\"x\",\"dimensions\":1000000}", "dimensions")]
    [InlineData("/api/embed", "{\"model\":\"parux-embedding\",\"input\":\"x\",\"vendor\":1}", "request field 'vendor'")]
    [InlineData("/api/embeddings", "{\"model\":\"parux-embedding\",\"prompt\":\"x\",\"keep_alive\":\"5m\"}", "keep_alive")]
    [InlineData("/api/embeddings", "{\"model\":\"parux-embedding\",\"prompt\":\"x\",\"options\":{\"num_ctx\":8}}", "options")]
    public async Task Ollama_surfaces_reject_each_unhonoured_field_with_an_ollama_shaped_400(
        string route, string body, string expected)
    {
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(route, body);
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument error = JsonDocument.Parse(payload);
        // Ollama error shape: {"error": "<string>"}.
        Assert.Equal(JsonValueKind.String, error.RootElement.GetProperty("error").ValueKind);
        Assert.Contains(expected, payload, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData("/api/chat", true, 0)]
    [InlineData("/api/chat", false, 128)]
    [InlineData("/api/generate", true, 131072)]
    [InlineData("/api/generate", false, null)]
    public async Task Native_repeat_window_reaches_the_provider_without_changing_other_options(
        string route, bool stream, int? window)
    {
        const string sse = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        const string json = """{"choices":[{"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";
        using var provider = new RecordingProviderHandler(stream ? sse : json, stream ? "text/event-stream" : "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string content = route == "/api/chat" ? ChatMsg : "\"prompt\":\"test\"";
        string options = JsonSerializer.Serialize(new { repeat_last_n = window, repeat_penalty = 1.15, num_predict = 4 });
        string request = $$"""{"model":"parux-main",{{content}},"stream":{{(stream ? "true" : "false")}},"options":{{options}} }""";
        using HttpResponseMessage response = await client.PostAsync(route, JsonBody(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string[] lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using JsonDocument terminal = JsonDocument.Parse(lines[^1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal(window.HasValue, forwarded.RootElement.TryGetProperty("repeat_last_n", out var value));
        if (window.HasValue) Assert.Equal(window.Value, value.GetInt32());
        Assert.Equal(1.15, forwarded.RootElement.GetProperty("repeat_penalty").GetDouble());
        Assert.Equal(4, forwarded.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(stream, forwarded.RootElement.GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData("/api/chat", true, 0.125)]
    [InlineData("/api/chat", false, 1.0)]
    [InlineData("/api/generate", true, 1.0)]
    [InlineData("/api/generate", false, 0.875)]
    [InlineData("/api/generate", false, null)]
    public async Task Native_typical_p_reaches_only_the_existing_owned_provider_without_changing_request_mode(
        string route, bool stream, double? typical)
    {
        const string sse = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        const string json = """{"choices":[{"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";
        using var provider = new RecordingProviderHandler(stream ? sse : json, stream ? "text/event-stream" : "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string content = route == "/api/chat" ? ChatMsg : "\"prompt\":\"test\"";
        string options = JsonSerializer.Serialize(new { typical_p = typical, top_p = 0.75, num_predict = 4 });
        string request = $$"""{"model":"parux-main",{{content}},"stream":{{(stream ? "true" : "false")}},"options":{{options}}}""";
        using HttpResponseMessage response = await client.PostAsync(route, JsonBody(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string[] lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using JsonDocument terminal = JsonDocument.Parse(lines[^1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal(typical.HasValue, forwarded.RootElement.TryGetProperty("typical_p", out var value));
        if (typical.HasValue) Assert.Equal(typical.Value, value.GetDouble());
        Assert.Equal(0.75, forwarded.RootElement.GetProperty("top_p").GetDouble());
        Assert.Equal(4, forwarded.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(stream, forwarded.RootElement.GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData("/api/chat", """{"typical_p":0}""")]
    [InlineData("/api/generate", """{"typical_p":1.1}""")]
    [InlineData("/api/chat", """{"typical_p":0.5,"typical_p":0.75}""")]
    public async Task Unsupported_typical_p_returns_a_typed_400_before_provider_dispatch(string route, string options)
    {
        string content = route == "/api/chat" ? ChatMsg : "\"prompt\":\"test\"";
        string request = $$"""{"model":"parux-main",{{content}},"options":{{options}}}""";
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(route, request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.String, reply.RootElement.GetProperty("error").ValueKind);
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData("/api/chat", "-1")]
    [InlineData("/api/generate", "131073")]
    [InlineData("/api/chat", "1.25")]
    [InlineData("/api/generate", "\"64\"")]
    public async Task Unsupported_repeat_window_returns_400_before_provider_dispatch(string route, string window)
    {
        string content = route == "/api/chat" ? ChatMsg : "\"prompt\":\"test\"";
        string request = $$"""{"model":"parux-main",{{content}},"options":{"repeat_last_n":{{window}} } }""";
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(route, request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("options.repeat_last_n must be an integer from 0 to 131072",
            reply.RootElement.GetProperty("error").GetString());
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData("/api/chat", false, "-0.001")]
    [InlineData("/api/chat", true, "1.001")]
    [InlineData("/api/generate", false, "1.001")]
    [InlineData("/api/generate", true, "-0.001")]
    public async Task Out_of_range_top_p_returns_a_typed_400_before_provider_dispatch(
        string route, bool stream, string topP)
    {
        string content = route == "/api/chat" ? ChatMsg : "\"prompt\":\"test\"";
        string body = $$"""{"model":"parux-main",{{content}},"stream":{{(stream ? "true" : "false")}},"options":{"top_p":{{topP}} } }""";
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(route, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("options.top_p must be a finite number from 0 to 1", reply.RootElement.GetProperty("error").GetString());
        Assert.Equal(1, reply.RootElement.GetProperty("parux_ollama_compatibility").GetInt32());
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData("/api/chat", 0.0)]
    [InlineData("/api/chat", 0.21)]
    [InlineData("/api/generate", 1.0)]
    [InlineData("/api/generate", 0.43)]
    public async Task Native_stream_keeps_the_explicit_min_p_in_the_provider_request(string route, double minP)
    {
        const string sse = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        using var provider = new RecordingProviderHandler(sse, "text/event-stream");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string content = route == "/api/chat" ? ChatMsg : "\"prompt\":\"test\"";
        string body = $$"""{"model":"parux-main",{{content}},"stream":true,"options":{{JsonSerializer.Serialize(new { min_p = minP })}} }""";

        using HttpResponseMessage response = await client.PostAsync(route, JsonBody(body));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
        string[] lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using JsonDocument terminal = JsonDocument.Parse(lines[^1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal(minP, forwarded.RootElement.GetProperty("min_p").GetDouble());
        Assert.True(forwarded.RootElement.GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData("/api/chat", "-0.01")]
    [InlineData("/api/generate", "1.01")]
    public async Task Invalid_streamed_min_p_returns_a_typed_400_before_provider_dispatch(string route, string minP)
    {
        string content = route == "/api/chat" ? ChatMsg : "\"prompt\":\"test\"";
        string body = $$"""{"model":"parux-main",{{content}},"stream":true,"options":{"min_p":{{minP}} } }""";
        int callsBefore = _rejected.ProviderCalls;
        using HttpResponseMessage response = await _rejected.PostAsync(route, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("options.min_p must be a finite number from 0 to 1", reply.RootElement.GetProperty("error").GetString());
        Assert.Equal(1, reply.RootElement.GetProperty("parux_ollama_compatibility").GetInt32());
        Assert.Equal(callsBefore, _rejected.ProviderCalls);
    }

    [Theory]
    [InlineData("{\"model\":\"parux-main\"," + ChatMsg + ",\"options\":{\"temperature\":0.1,\"top_p\":0.5,\"seed\":7,\"num_predict\":33,\"stop\":[\"END\"]}}", "\"temperature\":0.1", "\"stop\":[\"END\"]")]
    [InlineData("{\"model\":\"parux-main\"," + ChatMsg + ",\"format\":\"json\"}", "response_format", "json_object")]
    [InlineData("{\"model\":\"parux-main\"," + ChatMsg + ",\"think\":false}", "enable_thinking", "false")]
    [InlineData("{\"model\":\"parux-main\"," + ChatMsg + ",\"keep_alive\":null,\"options\":null}", "\"messages\"", "\"messages\"")]
    public async Task Ollama_chat_forwards_each_supported_field_to_the_provider(
        string body, string expectedA, string expectedB)
    {
        // 81c6970d2: a structured request only succeeds with a complete JSON answer, so the fake returns one.
        using var provider = new RecordingProviderHandler(
            "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"{}\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1}}",
            "application/json");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody(Fixup(body)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expectedA, provider.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains(expectedB, provider.LastRequestBody!, StringComparison.Ordinal);
    }

    private static string Fixup(string body)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(body)!.AsObject();
        node["stream"] = false;
        return node.ToJsonString();
    }

    [Fact]
    public async Task Generate_route_translates_prompt_and_streaming_error_is_not_hidden()
    {
        using var provider = new RecordingProviderHandler(
            "{\"error\":{\"message\":\"provider rejected request\"}}", "application/json", HttpStatusCode.ServiceUnavailable);
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        const string body = """
        {"model":"parux-main","prompt":"write a greeting","stream":true}
        """;

        using HttpResponseMessage response = await client.PostAsync("/api/generate", JsonBody(body));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("provider rejected request", payload, StringComparison.OrdinalIgnoreCase);
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.Equal("write a greeting", forwarded.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.True(forwarded.RootElement.GetProperty("stream").GetBoolean());
    }

    private const string ProviderToolStream =
        "data: {\"choices\":[{\"delta\":{\"content\":\"Reading \"}}]}\n\n" +
        "data: {\"choices\":[{\"delta\":{\"content\":\"it.\"}}]}\n\n" +
        "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"Read\",\"arguments\":\"{\\\"path\\\":\"}}]}}]}\n\n" +
        "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"a.txt\\\"}\"}}]}}]}\n\n" +
        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
        "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":40,\"completion_tokens\":9,\"total_tokens\":49}}\n\n" +
        "data: [DONE]\n\n";

    [Fact]
    public async Task Anthropic_streaming_is_encoded_live_from_the_provider_stream_over_http()
    {
        using var provider = new RecordingProviderHandler(ProviderToolStream, "text/event-stream");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/v1/messages", JsonBody(
            "{\"model\":\"parux-code\",\"max_tokens\":4000,\"stream\":true,\"thinking\":{\"type\":\"adaptive\"}," +
            "\"tools\":[{\"name\":\"Read\",\"input_schema\":{\"type\":\"object\"}}],\"messages\":[{\"role\":\"user\",\"content\":\"read a.txt\"}]}"));
        string sse = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/event-stream", response.Content.Headers.ContentType!.ToString());
        Assert.Contains("\"text\":\"Reading \"", sse);                                               // provider deltas, not one buffered block
        Assert.Contains("\"text\":\"it.\"", sse);
        Assert.Contains("\"partial_json\":\"{\\u0022path\\u0022:\\u0022a.txt\\u0022}\"", sse);
        Assert.Contains("\"stop_reason\":\"tool_use\"", sse);
        Assert.Contains("\"input_tokens\":40", sse);
        Assert.EndsWith("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n", sse);
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(provider.LastRequestBody));
        Assert.True(forwarded.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(forwarded.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(forwarded.RootElement.TryGetProperty("chat_template_kwargs", out _));             // thinking requested: kept
    }

    [Fact]
    public async Task Responses_streaming_is_encoded_live_and_continues_with_previous_response_id()
    {
        using var provider = new RecordingProviderHandler(ProviderToolStream.Replace(
            "\"total_tokens\":49", "\"total_tokens\":49,\"prompt_tokens_details\":{\"cached_tokens\":8},\"completion_tokens_details\":{\"reasoning_tokens\":2}",
            StringComparison.Ordinal), "text/event-stream");
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/v1/responses", JsonBody(
            "{\"model\":\"parux-code\",\"stream\":true,\"tools\":[{\"type\":\"function\",\"name\":\"Read\",\"parameters\":{\"type\":\"object\"}}],\"input\":\"read a.txt\"}"));
        string sse = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(sse, "event: response.output_text.delta").Count);
        Assert.Contains("\"call_id\":\"call_1\"", sse);
        Assert.DoesNotContain("[DONE]", sse);
        string completedLine = sse.Split('\n').Last(line => line.StartsWith("data: {\"type\":\"response.completed\"", StringComparison.Ordinal));
        using JsonDocument completed = JsonDocument.Parse(completedLine[6..]);
        JsonElement final = completed.RootElement.GetProperty("response");
        // d993b0803: usage is published only for a text reply whose id and model are witnessed;
        // this unidentified tool stream must report it as unknown, not as partial numbers.
        Assert.Equal(JsonValueKind.Null, final.GetProperty("usage").ValueKind);
        string id = final.GetProperty("id").GetString()!;

        // The streamed turn (text + tool call) is the continuation state for the next request.
        using var next = new RecordingProviderHandler(
            "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"done\"}}]}", "application/json");
        using var nextHttp = new HttpClient(next);
        using var nextFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, nextHttp);
        using HttpClient nextClient = CreateAuthenticatedClient(nextFactory);
        using HttpResponseMessage followUp = await nextClient.PostAsync("/v1/responses", JsonBody(
            "{\"model\":\"parux-code\",\"previous_response_id\":\"" + id + "\",\"input\":[{\"type\":\"function_call_output\",\"call_id\":\"call_1\",\"output\":\"hello\"}]}"));
        Assert.Equal(HttpStatusCode.OK, followUp.StatusCode);
        using JsonDocument buffered = JsonDocument.Parse(await followUp.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, buffered.RootElement.GetProperty("usage").ValueKind);
        Assert.Equal("done", buffered.RootElement.GetProperty("output_text").GetString());
        using JsonDocument forwarded = JsonDocument.Parse(Assert.IsType<string>(next.LastRequestBody));
        JsonElement messages = forwarded.RootElement.GetProperty("messages");
        Assert.Contains(messages.EnumerateArray(), m => m.TryGetProperty("tool_calls", out JsonElement calls)
            && calls[0].GetProperty("id").GetString() == "call_1");
    }

    [Theory]
    [InlineData("claude-sonnet-4-5")]
    [InlineData("parux-fast")]
    public async Task Count_tokens_returns_a_labelled_estimate_without_starting_or_reassigning_a_model(string selector)
    {
        using var provider = new RecordingProviderHandler("{}", "application/json");
        using var providerHttp = new HttpClient(provider);
        var router = new FakeRoleRouter { Succeed = true };
        using var appFactory = CreateConfiguredFactory(router, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);
        string body = new JsonObject
        {
            ["model"] = selector,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hello there" })
        }.ToJsonString();
        using HttpResponseMessage response = await client.PostAsync("/v1/messages/count_tokens", JsonBody(body));
        using JsonDocument data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(data.RootElement.GetProperty("input_tokens").GetInt32() > 0);
        Assert.False(data.RootElement.GetProperty("exact").GetBoolean());
        Assert.Equal("estimated", response.Headers.GetValues("X-PaRuX-Token-Count").Single());
        Assert.Empty(router.Calls);
        Assert.Null(provider.LastRequestBody);
    }

    [Fact]
    public async Task Upstream_timeout_reports_elapsed_time_and_resolved_model()
    {
        using var provider = new TimingOutProviderHandler();
        using var providerHttp = new HttpClient(provider) { Timeout = TimeSpan.FromMilliseconds(50) };
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody("{\"model\":\"parux-main\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"stream\":false}"));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("timed out", payload, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("parux-main", payload, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Mid_stream_backend_failure_emits_typed_ndjson_error_frame()
    {
        var stream = new PartialThenFailingStream();
        using var provider = new StreamProviderHandler(stream);
        using var providerHttp = new HttpClient(provider);
        using var appFactory = CreateConfiguredFactory(new FakeRoleRouter { Succeed = true }, providerHttp);
        using HttpClient client = CreateAuthenticatedClient(appFactory);

        using HttpResponseMessage response = await client.PostAsync("/api/chat", JsonBody("{\"model\":\"parux-main\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"stream\":true}"));
        string payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"done\":true", payload.Replace(" ", ""));
        Assert.Contains("\"done_reason\":\"error\"", payload.Replace(" ", ""));
    }

    private WebApplicationFactory<global::Program> CreateConfiguredFactory(FakeRoleRouter router, HttpClient providerHttp) =>
        CreateConfiguredFactory(_factory, router, providerHttp);

    private static WebApplicationFactory<global::Program> CreateConfiguredFactory(
        ApiSecurityTests.PaRuXFactory root, FakeRoleRouter router, HttpClient providerHttp) =>
        root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IRoleRouter>();
            services.AddSingleton<IRoleRouter>(router);
            services.AddSingleton(providerHttp);
            services.RemoveAll<LocalApiServerService>();
            services.AddSingleton(services => new LocalApiServerService(
                services.GetRequiredService<LocalRuntimeService>(), router, providerHttp,
                ownsRuntime: () => true));
        }));

    private static HttpClient CreateAuthenticatedClient(WebApplicationFactory<global::Program> factory)
    {
        HttpClient client = factory.CreateClient();
        ServerState state = factory.Services.GetRequiredService<ServerState>();
        client.DefaultRequestHeaders.Add("X-PaRuX-Token", state.Token);
        return client;
    }

    private static StringContent JsonBody(string body) => new(body, Encoding.UTF8, "application/json");

    // These serial theories all assert refusal before provider work, with identical DI.
    // Reuse only their authenticated host, never the independent stream, timeout, or continuation cases.
    public sealed class RejectedRequestsFixture : IDisposable
    {
        private readonly ApiSecurityTests.PaRuXFactory _root = new();
        private readonly UnexpectedProviderHandler _handler = new();
        private readonly HttpClient _provider;
        private readonly WebApplicationFactory<global::Program> _app;
        private readonly Lazy<HttpClient> _client;

        public RejectedRequestsFixture()
        {
            _provider = new HttpClient(_handler);
            _app = CreateConfiguredFactory(_root, new FakeRoleRouter { Succeed = true }, _provider);
            _client = new(() => CreateAuthenticatedClient(_app));
        }

        internal int ProviderCalls => Volatile.Read(ref _handler.Calls);

        internal async Task<HttpResponseMessage> PostAsync(string route, string body)
        {
            using StringContent content = JsonBody(body);
            return await _client.Value.PostAsync(route, content);
        }

        public void Dispose()
        {
            if (_client.IsValueCreated) _client.Value.Dispose();
            _app.Dispose();
            _root.Dispose();
            _provider.Dispose();
        }

        private sealed class UnexpectedProviderHandler : HttpMessageHandler
        {
            internal int Calls;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Calls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonBody("{}")
                });
            }
        }
    }

    private sealed class RecordingProviderHandler : HttpMessageHandler
    {
        private readonly string _payload;
        private readonly string _contentType;
        private readonly HttpStatusCode _statusCode;

        public RecordingProviderHandler(string payload, string contentType, HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            _payload = payload;
            _contentType = contentType;
            _statusCode = statusCode;
        }

        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_payload, Encoding.UTF8, _contentType)
            };
        }
    }

    private sealed class CancellationObservingProviderHandler : HttpMessageHandler
    {
        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The test provider should remain pending until cancellation.");
            }
            catch (OperationCanceledException)
            {
                CancellationObserved.TrySetResult();
                throw;
            }
        }
    }

    private sealed class GatedSseProviderHandler : HttpMessageHandler
    {
        private readonly GatedSseStream _stream;

        public GatedSseProviderHandler(string firstEvent, string remainingEvents) =>
            _stream = new GatedSseStream(firstEvent, remainingEvents, maxBytesPerRead: 7);

        public TaskCompletionSource UpstreamReadBlocked => _stream.UpstreamReadBlocked;
        public TaskCompletionSource UpstreamCancellationObserved => _stream.UpstreamCancellationObserved;
        public TaskCompletionSource UpstreamDisposed => _stream.UpstreamDisposed;
        public string? LastRequestBody { get; private set; }
        public void ReleaseRemainingEvents() => _stream.ReleaseRemainingEvents();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var content = new StreamContent(_stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class GatedSseStream : Stream
    {
        private readonly byte[] _firstEvent;
        private readonly byte[] _remainingEvents;
        private readonly int _maxBytesPerRead;
        private int _firstOffset;
        private int _remainingOffset;

        public GatedSseStream(string firstEvent, string remainingEvents, int maxBytesPerRead = int.MaxValue)
        {
            _firstEvent = Encoding.UTF8.GetBytes(firstEvent);
            _remainingEvents = Encoding.UTF8.GetBytes(remainingEvents);
            _maxBytesPerRead = maxBytesPerRead;
        }

        public TaskCompletionSource UpstreamReadBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource UpstreamCancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource UpstreamDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseRemainingEvents() => Release.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            if (_firstOffset < _firstEvent.Length)
                return Copy(_firstEvent, ref _firstOffset, buffer);

            if (_remainingOffset == _remainingEvents.Length) return 0;
            if (!Release.Task.IsCompleted)
            {
                UpstreamReadBlocked.TrySetResult();
                try { await Release.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    UpstreamCancellationObserved.TrySetResult();
                    throw;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return Copy(_remainingEvents, ref _remainingOffset, buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Copy(byte[] source, ref int offset, Memory<byte> destination)
        {
            int count = Math.Min(Math.Min(source.Length - offset, destination.Length), _maxBytesPerRead);
            source.AsMemory(offset, count).CopyTo(destination);
            offset += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) UpstreamDisposed.TrySetResult();
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use asynchronous SSE reads.");
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TimingOutProviderHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StreamProviderHandler : HttpMessageHandler
    {
        private readonly Stream _stream;
        public StreamProviderHandler(Stream stream) => _stream = stream;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(_stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class PartialThenFailingStream : Stream
    {
        private readonly byte[] _initialChunk = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"partial answer\"}}]}\n\n");
        private bool _sent;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                int count = Math.Min(_initialChunk.Length, buffer.Length);
                _initialChunk.AsMemory(0, count).CopyTo(buffer);
                return count;
            }
            await Task.Yield();
            throw new IOException("Simulated mid-stream backend termination");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
