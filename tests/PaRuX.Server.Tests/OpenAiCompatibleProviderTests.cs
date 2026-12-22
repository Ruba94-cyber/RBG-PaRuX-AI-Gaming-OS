using PaRuX.Intelligence;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// The generic local OpenAI-compatible provider: address rules, key handling, model listing, honest failure states
/// and chat streaming through the inference bridge. All servers are loopback fakes with synthetic content.
/// </summary>
public sealed class OpenAiCompatibleProviderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-oai-" + Guid.NewGuid().ToString("N"));
    private readonly List<FakeServer> _servers = new();

    public OpenAiCompatibleProviderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (FakeServer server in _servers) server.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private OpenAiCompatibleProviderService NewService() =>
        new(_dir, new ReversibleProtector(), resolver: null);

    private FakeServer Start(Func<HttpListenerContext, Task> handler)
    {
        var server = new FakeServer(handler);
        _servers.Add(server);
        return server;
    }

    private static Task Json(HttpListenerContext context, int status, string body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        context.Response.Close();
        return Task.CompletedTask;
    }

    private static async Task Sse(HttpListenerContext context, params string[] lines)
    {
        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/event-stream";
        foreach (string line in lines)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n\n");
            await context.Response.OutputStream.WriteAsync(bytes);
            await context.Response.OutputStream.FlushAsync();
        }
        context.Response.Close();
    }

    private const string ModelList = "{\"object\":\"list\",\"data\":[{\"id\":\"alpha-7b\"},{\"id\":\"beta-13b\"}]}";

    private static string Chunk(string field, string text) =>
        "data: {\"choices\":[{\"delta\":{\"" + field + "\":\"" + text + "\"}}]}";

    private static OpenAiCompatibleProviderRequest Request(string url, string? key = null, string? model = null, bool use = true) =>
        new() { DisplayName = "Fake", BaseUrl = url, ApiKey = key, SelectedModel = model, UseForChat = use };

    private static LocalInferenceRequest FixtureChat(string model) =>
        LocalInferenceChatBridge.BuildExternalProviderRequest(new ChatCompletionRequest
        {
            Messages = new List<ChatCompletionMessage>
            {
                new() { Role = "system", Content = "Be brief." },
                new() { Role = "user", Content = "Synthetic prompt only." }
            }
        }, model);

    [Theory]
    [InlineData("matched", true)]
    [InlineData("matched-eof", true)]
    [InlineData("wrong-id", false)]
    [InlineData("missing-model", false)]
    [InlineData("late-output", false)]
    [InlineData("duplicate", false)]
    [InlineData("range", false)]
    public async Task Direct_stream_relays_only_the_exact_observed_prompt_on_a_clean_matching_completed_turn(string scenario, bool expected)
    {
        int generations = 0;
        var server = Start(async context =>
        {
            if (context.Request.Url!.AbsolutePath == "/v1/models") { await Json(context, 200, ModelList); return; }
            Assert.Equal("/v1/chat/completions", context.Request.Url.AbsolutePath);
            Assert.Null(context.Request.Headers["Authorization"]);
            Interlocked.Increment(ref generations);
            string terminal = """data: {"id":"external-turn","model":"alpha-7b","choices":[],"usage":{"prompt_tokens":17,"completion_tokens":null,"prompt_tokens_details":{"cached_tokens":2}}}""";
            if (scenario == "wrong-id") terminal = terminal.Replace("external-turn", "other-turn", StringComparison.Ordinal);
            if (scenario == "missing-model") terminal = terminal.Replace("\"model\":\"alpha-7b\",", string.Empty, StringComparison.Ordinal);
            List<string> frames =
            [
                """data: {"id":"external-turn","model":"alpha-7b","choices":[{"index":0,"delta":{"content":"Visible answer"}}]}""",
                """data: {"id":"external-turn","model":"alpha-7b","choices":[{"index":0,"finish_reason":"stop","delta":{}}]}""",
                terminal
            ];
            if (scenario == "duplicate") frames.Add(terminal);
            if (scenario == "late-output") frames.Add(
                """data: {"id":"external-turn","model":"alpha-7b","choices":[{"index":0,"delta":{"content":" still visible"}}]}""");
            if (scenario != "matched-eof") frames.Add("data: [DONE]");
            if (scenario == "range")
            {
                context.Response.StatusCode = 206;
                context.Response.ContentType = "text/event-stream";
                byte[] body = Encoding.UTF8.GetBytes(string.Join("\n\n", frames) + "\n\n");
                context.Response.Headers["Content-Range"] = $"bytes 0-{body.Length - 1}/{body.Length + 100}";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
            else await Sse(context, frames.ToArray());
        });
        var service = NewService();
        service.Save(Request(server.Url, model: "alpha-7b"));
        var target = await service.ResolveChatTargetAsync(default);
        var downstream = new DefaultHttpContext().Response;
        using var buffer = new MemoryStream();
        downstream.Body = buffer;
        var outcome = await LocalInferenceChatBridge.StreamExternalProviderAsync(
            service.CreateEngine(target), FixtureChat(target.Model), downstream, default);
        Assert.True(outcome.Completed);
        string wire = Encoding.UTF8.GetString(buffer.ToArray());
        Assert.Contains("Visible answer", wire);
        if (scenario == "late-output") Assert.Contains("still visible", wire);
        Assert.Equal(1, generations);
        var reader = new ChatReplyStreamReader(new StringReader(wire));
        while (await reader.ReadPayloadAsync(default) is not null) { }
        if (!expected)
        {
            Assert.Null(reader.CompletedUsage);
            return;
        }
        var usage = Assert.IsType<ChatTokenUsage>(reader.CompletedUsage);
        Assert.Equal(17, usage.PromptTokens);
        Assert.Equal(2, usage.CachedPromptTokens);
        Assert.Null(usage.CompletionTokens);
        Assert.Null(usage.TotalTokens);
    }

    [Theory]
    [InlineData("over-modern", 2, 9, 3, 2, "prompt", true)]
    [InlineData("over-legacy-eof", null, 2, 3, 2, "prompt", false)]
    [InlineData("over-reasoning", 2, null, 3, 2, "prompt", true)]
    [InlineData("over-no-id", 2, null, 3, 2, "none", true)]
    [InlineData("over-no-terminal-model", 2, null, 3, 2, "none", true)]
    [InlineData("over-partial-http", 2, null, 3, 2, "none", true)]
    [InlineData("wrong-total", 2, null, 3, 2, "none", true)]
    [InlineData("over-wrong-id", 2, null, 3, 2, "none", true)]
    [InlineData("at-cap", 3, 2, 3, 3, "full", true)]
    [InlineData("below-cap", 6, null, 3, 6, "full", true)]
    [InlineData("uncapped", null, null, 3, null, "full", true)]
    [InlineData("prediction-valid", null, null, 3, null, "full", true)]
    [InlineData("prediction-overlap", null, null, 3, null, "prompt", true)]
    [InlineData("prediction-alias", null, null, 3, null, "prompt", true)]
    [InlineData("prediction-duplicate", null, null, 3, null, "none", true)]
    [InlineData("output-absent", 2, null, null, 2, "prompt", true)]
    public async Task External_stream_checks_usage_against_its_exact_dispatched_output_cap_without_changing_text(
        string scenario, int? modern, int? legacy, int? reported, int? wireCap, string expected, bool includeDone)
    {
        int generations = 0;
        JsonObject? sent = null;
        var server = Start(async context =>
        {
            if (context.Request.Url!.AbsolutePath == "/v1/models") { await Json(context, 200, ModelList); return; }
            Assert.Equal("/v1/chat/completions", context.Request.Url.AbsolutePath);
            using var reader = new StreamReader(context.Request.InputStream);
            sent = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
            Interlocked.Increment(ref generations);

            const string id = "\"id\":\"bound-turn\",";
            const string model = "\"model\":\"alpha-7b\",";
            string identity = scenario == "over-no-id" ? model : id + model;
            string terminalIdentity = scenario switch
            {
                "over-wrong-id" => identity.Replace("bound-turn", "other-turn", StringComparison.Ordinal),
                "over-no-terminal-model" => id,
                _ => identity
            };
            bool reasoning = scenario == "over-reasoning";
            string firstDelta = reasoning ? """{"content":"Visible answer","reasoning_content":"Visible reasoning"}"""
                : """{"content":"Visible answer"}""";
            int? total = reported is int count ? (scenario == "wrong-total" ? 99 : 17 + count) : null;
            var usage = new JsonObject
            {
                ["prompt_tokens"] = 17,
                ["completion_tokens"] = reported,
                ["total_tokens"] = total,
                ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = 2 }
            };
            if (reasoning)
                usage["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 1 };
            if (scenario is "prediction-valid" or "prediction-overlap" or "prediction-alias")
                usage["completion_tokens_details"] = new JsonObject
                {
                    [scenario == "prediction-alias" ? "Accepted_Prediction_Tokens" : "accepted_prediction_tokens"]
                        = scenario == "prediction-overlap" ? 4 : 3
                };
            string reportedUsage = usage.ToJsonString();
            if (scenario == "prediction-duplicate")
                reportedUsage = reportedUsage.Insert(1, "\"completion_tokens_details\":{\"accepted_prediction_tokens\":1,\"accepted_prediction_tokens\":2},");
            List<string> frames =
            [
                "data: {" + identity + "\"choices\":[{\"index\":0,\"delta\":" + firstDelta + "}]}",
                "data: {" + identity + """ "choices":[{"index":0,"finish_reason":"stop","delta":{}}]}""",
                "data: {" + terminalIdentity + "\"choices\":[],\"usage\":" + reportedUsage + "}"
            ];
            if (includeDone) frames.Add("data: [DONE]");
            if (scenario == "over-partial-http")
            {
                context.Response.StatusCode = 206;
                context.Response.ContentType = "text/event-stream";
                byte[] body = Encoding.UTF8.GetBytes(string.Join("\n\n", frames) + "\n\n");
                context.Response.Headers["Content-Range"] = $"bytes 0-{body.Length - 1}/{body.Length + 100}";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
            else await Sse(context, frames.ToArray());
        });
        var service = NewService();
        service.Save(Request(server.Url, model: "alpha-7b"));
        var target = await service.ResolveChatTargetAsync(default);
        var request = LocalInferenceChatBridge.BuildExternalProviderRequest(new ChatCompletionRequest
        {
            MaxTokens = legacy,
            MaxCompletionTokens = modern,
            Messages = [new() { Role = "user", Content = "Synthetic prompt only." }]
        }, target.Model);
        var downstream = new DefaultHttpContext().Response;
        using var buffer = new MemoryStream();
        downstream.Body = buffer;
        var outcome = await LocalInferenceChatBridge.StreamExternalProviderAsync(
            service.CreateEngine(target), request, downstream, default);

        Assert.Equal(1, generations);
        var exactWire = Assert.IsType<JsonObject>(sent);
        Assert.Equal(wireCap.HasValue, exactWire.ContainsKey("max_tokens"));
        Assert.Equal(wireCap, exactWire["max_tokens"]?.GetValue<int>());
        Assert.False(exactWire.ContainsKey("max_completion_tokens"));
        Assert.True(outcome.Completed);
        string wire = Encoding.UTF8.GetString(buffer.ToArray());
        Assert.Contains("Visible answer", wire);
        if (scenario == "over-reasoning") Assert.Contains("Visible reasoning", wire);
        var reportReader = new ChatReplyStreamReader(new StringReader(wire));
        while (await reportReader.ReadPayloadAsync(default) is not null) { }
        if (expected == "none")
        {
            Assert.Null(reportReader.CompletedUsage);
            return;
        }
        var measured = Assert.IsType<ChatTokenUsage>(reportReader.CompletedUsage);
        Assert.Equal(17, measured.PromptTokens);
        Assert.Equal(2, measured.CachedPromptTokens);
        Assert.Equal(expected == "full" ? reported : null, measured.CompletionTokens);
        Assert.Equal(expected == "full" ? 17 + reported : null, measured.TotalTokens);
    }

    [Fact]
    public async Task Opted_in_vllm_renders_the_exact_generation_payload_without_extra_inference()
    {
        string? rendered = null, generated = null, renderAuthorization = null;
        int generations = 0;
        var server = Start(async context =>
        {
            string path = context.Request.Url!.AbsolutePath;
            if (path == "/v1/models") { await Json(context, 200, ModelList); return; }
            using var reader = new StreamReader(context.Request.InputStream);
            string body = await reader.ReadToEndAsync();
            if (path == "/v1/chat/completions/render")
            {
                rendered = body;
                renderAuthorization = context.Request.Headers["Authorization"];
                await Json(context, 200, """{"token_ids":[100,200,300,0]}""");
                return;
            }
            Assert.Equal("/v1/chat/completions", path);
            Interlocked.Increment(ref generations);
            generated = body;
            await Sse(context, Chunk("content", "Answer"), "data: [DONE]");
        });
        var service = NewService();
        var config = Request(server.Url, key: "synthetic-vllm-key", model: "alpha-7b");
        config.UseVllmRenderTokenCount = true;
        Assert.True(service.Save(config).UseVllmRenderTokenCount);
        var target = await service.ResolveChatTargetAsync(CancellationToken.None);
        var request = FixtureChat(target.Model) with { MaxOutputTokens = 2 };

        Assert.Equal(4, await service.TryCountVllmRenderedPromptAsync(target, request, CancellationToken.None));
        Assert.Equal(0, generations);
        Assert.Equal("Bearer synthetic-vllm-key", renderAuthorization);
        await foreach (var _ in service.StreamChatAsync(target, request, CancellationToken.None)) { }
        Assert.Equal(1, generations);
        Assert.NotNull(rendered);
        Assert.Equal(rendered, generated);
        Assert.Equal(2, JsonNode.Parse(generated!)!["max_tokens"]!.GetValue<int>());
        Assert.True(JsonNode.Parse(generated!)!["stream_options"]!["include_usage"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Generic_gaming_or_reconfigured_provider_never_receives_a_render_prompt()
    {
        int renderCalls = 0;
        var server = Start(async context =>
        {
            if (context.Request.Url!.AbsolutePath == "/v1/models") { await Json(context, 200, ModelList); return; }
            Interlocked.Increment(ref renderCalls);
            await Json(context, 200, """{"token_ids":[1]}""");
        });
        var service = NewService();
        var config = Request(server.Url, model: "alpha-7b");
        service.Save(config);
        var generic = await service.ResolveChatTargetAsync(CancellationToken.None);
        Assert.Null(await service.TryCountVllmRenderedPromptAsync(generic, FixtureChat(generic.Model), CancellationToken.None));

        config.UseVllmRenderTokenCount = true;
        service.Save(config);
        var original = await service.ResolveChatTargetAsync(CancellationToken.None);
        service.GamingActive = () => true;
        Assert.Null(await service.TryCountVllmRenderedPromptAsync(original, FixtureChat(original.Model), CancellationToken.None));
        service.GamingActive = () => false;
        config.SelectedModel = "beta-13b";
        service.Save(config);
        Assert.Null(await service.TryCountVllmRenderedPromptAsync(original, FixtureChat(original.Model), CancellationToken.None));
        Assert.Equal(0, renderCalls);
    }

    [Theory]
    [InlineData(404, "{}")]
    [InlineData(200, """{"count":3}""")]
    [InlineData(200, """{"token_ids":[-1]}""")]
    [InlineData(200, """{"token_ids":[1],"token_ids":[2]}""")]
    public async Task Unsupported_or_invalid_render_never_returns_an_estimate_as_exact(int status, string body)
    {
        var server = Start(context => context.Request.Url!.AbsolutePath == "/v1/models"
            ? Json(context, 200, ModelList) : Json(context, status, body));
        var service = NewService();
        var config = Request(server.Url, model: "alpha-7b");
        config.UseVllmRenderTokenCount = true;
        service.Save(config);
        var target = await service.ResolveChatTargetAsync(CancellationToken.None);
        Assert.Null(await service.TryCountVllmRenderedPromptAsync(target, FixtureChat(target.Model), CancellationToken.None));
    }

    [Fact]
    public async Task Oversized_renderer_response_is_not_a_valid_exact_count()
    {
        string oversized = System.Text.Json.JsonSerializer.Serialize(new
        {
            token_ids = new[] { 1 }, padding = new string('x', OpenAiCompatibleProviderService.MaxRenderResponseBytes)
        });
        var server = Start(context => context.Request.Url!.AbsolutePath == "/v1/models"
            ? Json(context, 200, ModelList) : Json(context, 200, oversized));
        var service = NewService();
        var config = Request(server.Url, model: "alpha-7b");
        config.UseVllmRenderTokenCount = true;
        service.Save(config);
        var target = await service.ResolveChatTargetAsync(CancellationToken.None);
        Assert.Null(await service.TryCountVllmRenderedPromptAsync(target, FixtureChat(target.Model), CancellationToken.None));
    }

    [Theory]
    [InlineData("http://192.168.1.20:8000", true, "alpha-7b")]
    [InlineData("http://localhost:8000", true, "alpha-7b")]
    [InlineData("http://127.0.0.1:8000", true, null)]
    [InlineData("http://127.0.0.1:8000", false, "alpha-7b")]
    public void Render_count_opt_in_requires_literal_loopback_selected_model_and_chat_consent(string url, bool use, string? model)
    {
        var config = Request(url, model: model, use: use);
        config.UseVllmRenderTokenCount = true;
        Assert.Throws<InvalidDataException>(() => NewService().Save(config));
    }

    // ------------------------------------------------------------------ address rules

    [Theory]
    [InlineData("http://127.0.0.1:8000", "http://127.0.0.1:8000")]
    [InlineData("http://127.0.0.1:8000/v1", "http://127.0.0.1:8000")]
    [InlineData("http://localhost:5001/", "http://localhost:5001")]
    [InlineData("http://localhost:1234/V1/", "http://localhost:1234")]
    [InlineData("http://192.168.1.20:5000", "http://192.168.1.20:5000")]
    [InlineData("https://10.0.0.8:8443/v1", "https://10.0.0.8:8443")]
    [InlineData("http://[::1]:8000", "http://[::1]:8000")]
    public void Loopback_and_private_lan_addresses_are_accepted(string input, string expected)
    {
        Assert.True(OpenAiCompatibleProviderService.TryNormalizeBaseUrl(input, out string normalized, out string error), error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://127.0.0.1:21")]
    [InlineData("https://api.openai.com")]
    [InlineData("http://8.8.8.8:8000")]
    [InlineData("http://example.com:8000")]
    [InlineData("http://my-nas.local:8000")]
    [InlineData("http://user:secret@127.0.0.1:8000")]
    [InlineData("http://127.0.0.1:8000?key=abc")]
    [InlineData("http://127.0.0.1:8000/#frag")]
    [InlineData("http://127.0.0.1:8000/api/chat")]
    [InlineData("http://172.32.0.1:8000")]
    [InlineData("http://0.0.0.0:8000")]
    [InlineData("http://169.254.169.254")]
    [InlineData("http://169.254.1.20:8000")]
    [InlineData("http://[fe80::1]:8000")]
    public void Public_named_or_ambiguous_addresses_are_refused_with_a_reason(string input)
    {
        Assert.False(OpenAiCompatibleProviderService.TryNormalizeBaseUrl(input, out string normalized, out string error));
        Assert.Equal(string.Empty, normalized);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // ------------------------------------------------------------------ configuration and secrets

    [Fact]
    public void Save_stores_status_without_the_key_and_encrypts_it_on_disk()
    {
        OpenAiCompatibleProviderService service = NewService();
        OpenAiCompatibleProviderStatus status = service.Save(Request("http://127.0.0.1:8000/v1", key: "sk-test-123", model: "alpha-7b"));

        Assert.True(status.Configured);
        Assert.True(status.HasApiKey);
        Assert.False(status.IsLanHost);
        Assert.Equal("http://127.0.0.1:8000", status.BaseUrl);
        Assert.Equal("USER_MANAGED", status.Ownership);
        Assert.Equal("alpha-7b", status.SelectedModel);
        Assert.True(status.UseForChat);

        string disk = File.ReadAllText(Path.Combine(_dir, "openai-compatible-provider.json"));
        Assert.DoesNotContain("sk-test-123", disk);
        Assert.True(service.IsActiveForChat());
    }

    [Fact]
    public void Lan_address_is_reported_as_lan()
    {
        OpenAiCompatibleProviderStatus status = NewService().Save(Request("http://192.168.1.20:5000"));
        Assert.True(status.IsLanHost);
    }

    [Fact]
    public void Save_refuses_an_unsafe_address_and_stores_nothing()
    {
        OpenAiCompatibleProviderService service = NewService();
        Assert.Throws<InvalidDataException>(() => service.Save(Request("https://api.openai.com", key: "sk-x")));
        Assert.False(service.GetStatus().Configured);
        Assert.False(File.Exists(Path.Combine(_dir, "openai-compatible-provider.json")));
    }

    [Theory]
    [InlineData("two words")]
    [InlineData("bad\nkey")]
    public void Save_refuses_a_key_that_could_inject_headers(string key)
    {
        Assert.Throws<InvalidDataException>(() => NewService().Save(Request("http://127.0.0.1:8000", key: key)));
    }

    [Fact]
    public async Task Stored_key_is_kept_for_the_same_address_replaced_cleared_and_dropped_on_a_new_address()
    {
        string? seenAuth = null;
        FakeServer server = Start(ctx => { seenAuth = ctx.Request.Headers["Authorization"]; return Json(ctx, 200, ModelList); });
        OpenAiCompatibleProviderService service = NewService();

        service.Save(Request(server.Url, key: "sk-one"));
        service.Save(Request(server.Url, key: null));           // null keeps
        Assert.True(service.GetStatus().HasApiKey);
        await service.TestAsync(null, CancellationToken.None);
        Assert.Equal("Bearer sk-one", seenAuth);

        service.Save(Request(server.Url, key: "sk-two"));       // replaces
        await service.TestAsync(null, CancellationToken.None);
        Assert.Equal("Bearer sk-two", seenAuth);

        service.Save(Request(server.Url, key: ""));             // clears
        Assert.False(service.GetStatus().HasApiKey);

        service.Save(Request(server.Url, key: "sk-three"));
        service.Save(Request("http://127.0.0.1:59999", key: null)); // new address drops the old key
        Assert.False(service.GetStatus().HasApiKey);
    }

    [Fact]
    public void A_hand_edited_config_with_a_public_address_is_ignored()
    {
        File.WriteAllText(Path.Combine(_dir, "openai-compatible-provider.json"),
            "{\"displayName\":\"x\",\"baseUrl\":\"https://api.openai.com\",\"useForChat\":true}");
        OpenAiCompatibleProviderService service = NewService();
        Assert.False(service.GetStatus().Configured);
        Assert.False(service.IsActiveForChat());
    }

    [Fact]
    public void Clear_removes_the_provider_and_chat_stops_using_it()
    {
        OpenAiCompatibleProviderService service = NewService();
        service.Save(Request("http://127.0.0.1:8000", key: "sk-x"));
        service.Clear();
        Assert.False(service.GetStatus().Configured);
        Assert.False(service.IsActiveForChat());
        service.Clear(); // idempotent
    }

    [Fact]
    public void Chat_is_off_unless_the_user_turned_it_on()
    {
        OpenAiCompatibleProviderService service = NewService();
        service.Save(Request("http://127.0.0.1:8000", use: false));
        Assert.True(service.GetStatus().Configured);
        Assert.False(service.IsActiveForChat());
    }

    // ------------------------------------------------------------------ testing and listing

    [Fact]
    public async Task Test_lists_models_and_sends_the_key_only_to_the_configured_address()
    {
        string? auth = null;
        string? path = null;
        FakeServer server = Start(ctx => { auth = ctx.Request.Headers["Authorization"]; path = ctx.Request.Url!.AbsolutePath; return Json(ctx, 200, ModelList); });

        OpenAiCompatibleTestResult result = await NewService().TestAsync(Request(server.Url + "/v1", key: "sk-abc"), CancellationToken.None);

        Assert.Equal(OpenAiCompatibleStates.Ok, result.State);
        Assert.Equal(new[] { "alpha-7b", "beta-13b" }, result.Models);
        Assert.Equal("Bearer sk-abc", auth);
        Assert.Equal("/v1/models", path);
    }

    [Fact]
    public async Task Test_reports_unauthorized_with_and_without_a_key()
    {
        FakeServer server = Start(ctx => Json(ctx, 401, "{\"error\":\"nope\"}"));
        OpenAiCompatibleProviderService service = NewService();

        OpenAiCompatibleTestResult without = await service.TestAsync(Request(server.Url), CancellationToken.None);
        OpenAiCompatibleTestResult with = await service.TestAsync(Request(server.Url, key: "sk-bad"), CancellationToken.None);

        Assert.Equal(OpenAiCompatibleStates.Unauthorized, without.State);
        Assert.Contains("requires an API key", without.Message);
        Assert.Equal(OpenAiCompatibleStates.Unauthorized, with.State);
        Assert.Contains("rejected the API key", with.Message);
        Assert.DoesNotContain("sk-bad", with.Message);
    }

    [Fact]
    public async Task Test_reports_unreachable_when_nothing_listens()
    {
        int port = FreePort();
        OpenAiCompatibleTestResult result = await NewService().TestAsync(Request("http://127.0.0.1:" + port), CancellationToken.None);
        Assert.Equal(OpenAiCompatibleStates.Unreachable, result.State);
        Assert.Contains("Nothing answered", result.Message);
    }

    [Theory]
    [InlineData(404, "{}", OpenAiCompatibleStates.NotOpenAiCompatible)]
    [InlineData(200, "<html>hello</html>", OpenAiCompatibleStates.NotOpenAiCompatible)]
    [InlineData(200, "{\"models\":[]}", OpenAiCompatibleStates.NotOpenAiCompatible)]
    [InlineData(200, "{\"data\":[]}", OpenAiCompatibleStates.NoModels)]
    [InlineData(500, "{\"error\":{\"message\":\"boom\"}}", OpenAiCompatibleStates.ServerError)]
    public async Task Test_classifies_what_the_server_answered(int status, string body, string expected)
    {
        FakeServer server = Start(ctx => Json(ctx, status, body));
        OpenAiCompatibleTestResult result = await NewService().TestAsync(Request(server.Url), CancellationToken.None);
        Assert.Equal(expected, result.State);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Theory]
    [InlineData("""{"object":"list","data":[{"id":"wrong"}],"error":{"message":"synthetic private detail"}}""",
        OpenAiCompatibleStates.ServerError)]
    [InlineData("""{"object":"error","data":[{"id":"wrong"}]}""", OpenAiCompatibleStates.ServerError)]
    [InlineData("""{"data":[{"id":"wrong"}],"error":false}""", OpenAiCompatibleStates.ServerError)]
    [InlineData("""{"data":[{"id":"wrong"}],"ERROR":{"message":"synthetic private detail"}}""",
        OpenAiCompatibleStates.NotOpenAiCompatible)]
    [InlineData("""{"object":"model","data":[{"id":"wrong"}]}""", OpenAiCompatibleStates.NotOpenAiCompatible)]
    [InlineData("""{"object":"list","data":["not a row",9,[],null,{"id":true}]}""",
        OpenAiCompatibleStates.NotOpenAiCompatible)]
    [InlineData("""{"data":[{"id":"wrong","id":"other"}]}""", OpenAiCompatibleStates.NotOpenAiCompatible)]
    [InlineData("""{"data":[{"id":"wrong","ID":"other"}]}""", OpenAiCompatibleStates.NotOpenAiCompatible)]
    [InlineData("""{"data":[],"data":[{"id":"wrong"}]}""", OpenAiCompatibleStates.NotOpenAiCompatible)]
    public async Task An_invalid_success_status_catalog_cannot_admit_chat_or_pass_settings_test(
        string payload, string expectedState)
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        FakeServer server = Start(ctx =>
        {
            requests.Enqueue(ctx.Request.Url!.AbsolutePath);
            return Json(ctx, 200, payload);
        });
        OpenAiCompatibleProviderService service = NewService();
        service.Save(Request(server.Url));

        OpenAiCompatibleTestResult result = await service.TestAsync(null, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<OpenAiCompatibleProviderException>(
            () => service.ResolveChatTargetAsync(CancellationToken.None));

        Assert.Equal(expectedState, result.State);
        Assert.Empty(result.Models);
        Assert.Equal(expectedState, refused.State);
        Assert.Equal(StatusCodes.Status502BadGateway, refused.HttpStatus);
        Assert.DoesNotContain("synthetic private detail", result.Message);
        Assert.DoesNotContain("synthetic private detail", refused.Message);
        Assert.Equal(new[] { "/v1/models", "/v1/models" }, requests);
    }

    [Fact]
    public async Task A_valid_catalog_keeps_exact_order_and_selection_despite_unusable_rows_and_null_error()
    {
        const string payload = """
            {"object":"list","error":null,"data":[false,[],null,{"id":"invalid","ID":"ambiguous"},
               {"id":"Vendor/Alpha:7b","object":"model"},{"id":"Vendor/Alpha:7b"},{"id":12},
               {"id":"vendor/beta:13B","object":"model"}],"metadata":{"Error":"not evidence"}}
            """;
        FakeServer server = Start(ctx => Json(ctx, 200, payload));
        OpenAiCompatibleProviderService service = NewService();
        service.Save(Request(server.Url));

        OpenAiCompatibleTestResult result = await service.TestAsync(null, CancellationToken.None);

        Assert.Equal(OpenAiCompatibleStates.Ok, result.State);
        Assert.Equal(new[] { "Vendor/Alpha:7b", "vendor/beta:13B" }, result.Models);
        Assert.Equal("Vendor/Alpha:7b", (await service.ResolveChatTargetAsync(CancellationToken.None)).Model);
        service.Save(Request(server.Url, model: "vendor/beta:13B"));
        Assert.Equal("vendor/beta:13B", (await service.ResolveChatTargetAsync(CancellationToken.None)).Model);
    }

    [Fact]
    public async Task Test_does_not_follow_a_redirect()
    {
        int targetHits = 0;
        FakeServer target = Start(ctx => { targetHits++; return Json(ctx, 200, ModelList); });
        FakeServer redirector = Start(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.RedirectLocation = target.Url + "/v1/models";
            ctx.Response.Close();
            return Task.CompletedTask;
        });

        OpenAiCompatibleTestResult result = await NewService().TestAsync(Request(redirector.Url), CancellationToken.None);

        Assert.Equal(OpenAiCompatibleStates.NotOpenAiCompatible, result.State);
        Assert.Equal(0, targetHits);
    }

    [Fact]
    public async Task Test_flags_a_selected_model_the_server_does_not_list()
    {
        FakeServer server = Start(ctx => Json(ctx, 200, ModelList));
        OpenAiCompatibleTestResult result = await NewService().TestAsync(Request(server.Url, model: "missing"), CancellationToken.None);
        Assert.Equal(OpenAiCompatibleStates.ModelNotServed, result.State);
        Assert.Equal(2, result.Models.Count);
    }

    [Fact]
    public async Task Test_of_an_invalid_candidate_never_dials_out()
    {
        OpenAiCompatibleTestResult result = await NewService().TestAsync(Request("https://api.openai.com"), CancellationToken.None);
        Assert.Equal(OpenAiCompatibleStates.InvalidConfig, result.State);
    }

    [Fact]
    public async Task Test_with_nothing_configured_says_so()
    {
        OpenAiCompatibleTestResult result = await NewService().TestAsync(null, CancellationToken.None);
        Assert.Equal(OpenAiCompatibleStates.InvalidConfig, result.State);
    }

    [Fact]
    public async Task Test_can_be_cancelled()
    {
        var gate = new TaskCompletionSource();
        FakeServer server = Start(async ctx => { await gate.Task; ctx.Response.Close(); });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => NewService().TestAsync(Request(server.Url), cts.Token));
        gate.SetResult();
    }

    [Fact]
    public void Model_list_parser_is_bounded_and_tolerant()
    {
        Assert.Null(OpenAiCompatibleProviderService.ParseModels("not json"));
        Assert.Null(OpenAiCompatibleProviderService.ParseModels("[]"));
        Assert.Equal(new[] { "a" }, OpenAiCompatibleProviderService.ParseModels("{\"data\":[{\"id\":\"a\"},{\"id\":\"a\"},{\"x\":1},{\"id\":42},{\"id\":\"\"}]}"));
        string many = "{\"data\":[" + string.Join(",", Enumerable.Range(0, 500).Select(i => "{\"id\":\"m" + i + "\"}")) + "]}";
        Assert.Equal(200, OpenAiCompatibleProviderService.ParseModels(many)!.Count);
    }

    // ------------------------------------------------------------------ chat target

    [Fact]
    public async Task Chat_target_uses_the_selected_model_or_the_first_listed_one()
    {
        FakeServer server = Start(ctx => Json(ctx, 200, ModelList));
        OpenAiCompatibleProviderService service = NewService();

        service.Save(Request(server.Url));
        Assert.Equal("alpha-7b", (await service.ResolveChatTargetAsync(CancellationToken.None)).Model);

        service.Save(Request(server.Url, model: "beta-13b"));
        OpenAiCompatibleProviderService.ChatTarget target = await service.ResolveChatTargetAsync(CancellationToken.None);
        Assert.Equal("beta-13b", target.Model);
        Assert.False(target.IsLan);
    }

    [Fact]
    public async Task Chat_target_fails_honestly_when_the_model_server_or_key_is_wrong()
    {
        OpenAiCompatibleProviderService service = NewService();

        FakeServer ok = Start(ctx => Json(ctx, 200, ModelList));
        service.Save(Request(ok.Url, model: "gone"));
        var missing = await Assert.ThrowsAsync<OpenAiCompatibleProviderException>(() => service.ResolveChatTargetAsync(CancellationToken.None));
        Assert.Equal(OpenAiCompatibleStates.ModelNotServed, missing.State);
        Assert.Equal(StatusCodes.Status409Conflict, missing.HttpStatus);

        service.Save(Request("http://127.0.0.1:" + FreePort()));
        var down = await Assert.ThrowsAsync<OpenAiCompatibleProviderException>(() => service.ResolveChatTargetAsync(CancellationToken.None));
        Assert.Equal(OpenAiCompatibleStates.Unreachable, down.State);
        Assert.Equal(StatusCodes.Status502BadGateway, down.HttpStatus);

        FakeServer locked = Start(ctx => Json(ctx, 401, "{}"));
        service.Save(Request(locked.Url));
        var denied = await Assert.ThrowsAsync<OpenAiCompatibleProviderException>(() => service.ResolveChatTargetAsync(CancellationToken.None));
        Assert.Equal(OpenAiCompatibleStates.Unauthorized, denied.State);

        FakeServer empty = Start(ctx => Json(ctx, 200, "{\"data\":[]}"));
        service.Save(Request(empty.Url));
        var none = await Assert.ThrowsAsync<OpenAiCompatibleProviderException>(() => service.ResolveChatTargetAsync(CancellationToken.None));
        Assert.Equal(OpenAiCompatibleStates.NoModels, none.State);
    }

    [Fact]
    public async Task Chat_target_without_a_config_is_a_conflict_not_a_crash()
    {
        var ex = await Assert.ThrowsAsync<OpenAiCompatibleProviderException>(() => NewService().ResolveChatTargetAsync(CancellationToken.None));
        Assert.Equal(OpenAiCompatibleStates.InvalidConfig, ex.State);
    }

    // ------------------------------------------------------------------ streaming through the bridge

    private async Task<(string Sse, LocalInferenceChatStreamResult Result, string? RequestBody, string? Auth)> RunChat(
        Func<HttpListenerContext, Task> chatHandler, Action<OpenAiCompatibleProviderService>? tune = null,
        ChatCompletionRequest? chat = null, CancellationToken ct = default)
    {
        string? body = null;
        string? auth = null;
        FakeServer server = Start(async ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/v1/models") { await Json(ctx, 200, ModelList); return; }
            using var reader = new StreamReader(ctx.Request.InputStream);
            body = await reader.ReadToEndAsync();
            auth = ctx.Request.Headers["Authorization"];
            await chatHandler(ctx);
        });
        OpenAiCompatibleProviderService service = NewService();
        tune?.Invoke(service);
        service.Save(Request(server.Url, key: "sk-chat", model: "alpha-7b"));
        OpenAiCompatibleProviderService.ChatTarget target = await service.ResolveChatTargetAsync(ct);

        chat ??= new ChatCompletionRequest
        {
            Messages = new List<ChatCompletionMessage>
            {
                new() { Role = "system", Content = "Be brief." },
                new() { Role = "user", Content = "Say hello." }
            }
        };
        var http = new DefaultHttpContext();
        var buffer = new MemoryStream();
        http.Response.Body = buffer;
        LocalInferenceChatStreamResult result = await LocalInferenceChatBridge.StreamExternalProviderAsync(
            service.CreateEngine(target),
            LocalInferenceChatBridge.BuildExternalProviderRequest(chat, target.Model),
            http.Response, ct);
        return (Encoding.UTF8.GetString(buffer.ToArray()), result, body, auth);
    }

    private const string FinishFrame = """data: {"choices":[{"index":0,"finish_reason":"stop"}]}""";
    private const string UsageFrame = """data: {"choices":[],"usage":{"prompt_tokens":24,"completion_tokens":3,"total_tokens":27,"provider_debug":"unused"}}""";

    [Fact]
    public async Task Provider_usage_is_forwarded_as_numeric_fields_only_before_completion()
    {
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "Answer"), FinishFrame, UsageFrame, "data: [DONE]"));
        Assert.True(run.Result.Completed);
        int usage = run.Sse.IndexOf("\"prompt_tokens\":24", StringComparison.Ordinal);
        Assert.True(usage >= 0);
        Assert.True(usage < run.Sse.IndexOf("data: [DONE]", StringComparison.Ordinal));
        Assert.Contains("\"completion_tokens\":3", run.Sse);
        Assert.DoesNotContain("provider_debug", run.Sse);
        Assert.DoesNotContain("stream_options", run.RequestBody);

        string accounting = Assert.Single(run.Sse.Split('\n').Where(line => line.Contains("prompt_tokens", StringComparison.Ordinal)));
        var parsed = PaRuX.Intelligence.ChatTokenUsageParser.TryParse(accounting["data: ".Length..]);
        Assert.NotNull(parsed);
        Assert.Equal(24, parsed.PromptTokens);
        Assert.Equal(3, parsed.CompletionTokens);
    }

    [Theory]
    [InlineData(null, 2, true, false)]
    [InlineData(null, 2, false, false)]
    [InlineData(null, 0, true, true)]
    [InlineData("reasoning_content", 2, true, true)]
    [InlineData("reasoning", 2, false, true)]
    [InlineData("reasoning", 4, true, false)]
    public async Task Reported_reasoning_tokens_require_reasoning_relayed_in_this_reply(
        string? reasoningField, int counter, bool done, bool exact)
    {
        const string finish = """data: {"choices":[{"index":0,"finish_reason":"stop"}]}""";
        string report = UsageFrame.Replace("\"provider_debug\":\"unused\"",
            "\"completion_tokens_details\":" + System.Text.Json.JsonSerializer.Serialize(new { reasoning_tokens = counter }),
            StringComparison.Ordinal);
        var frames = new List<string> { Chunk("content", "Answer") };
        if (reasoningField != null) frames.Add(Chunk(reasoningField, "Relayed reasoning"));
        frames.Add(finish);
        frames.Add(report);
        if (done) frames.Add("data: [DONE]");
        var run = await RunChat(ctx => Sse(ctx, frames.ToArray()));

        Assert.True(run.Result.Completed);
        Assert.Contains("Answer", run.Sse);
        Assert.Equal(reasoningField != null, run.Sse.Contains("Relayed reasoning", StringComparison.Ordinal));
        Assert.Equal(exact, run.Sse.Contains("\"completion_tokens\":3", StringComparison.Ordinal));
        Assert.Contains("data: [DONE]", run.Sse);
    }

    [Theory]
    [InlineData("""data: {"choices":[],"usage":{"prompt_tokens":24,"completion_tokens":3,"total_tokens":26}}""")]
    [InlineData("""data: {"choices":[],"usage":{"prompt_tokens":24,"prompt_tokens":25,"completion_tokens":3,"total_tokens":27}}""")]
    [InlineData("""data: {"choices":[],"usage":{"prompt_tokens":"24","completion_tokens":3,"total_tokens":27}}""")]
    [InlineData("""data: {"choices":[],"usage":{"prompt_tokens":24,"completion_tokens":-1,"total_tokens":23}}""")]
    public async Task Malformed_report_is_not_forwarded_and_does_not_spoil_chat(string badUsage)
    {
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "Answer"), FinishFrame, badUsage, "data: [DONE]"));
        Assert.True(run.Result.Completed);
        Assert.Contains("Answer", run.Sse);
        Assert.DoesNotContain("prompt_tokens", run.Sse);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Incomplete_or_ambiguous_usage_never_reaches_the_client(bool completeWithDuplicate)
    {
        var run = await RunChat(ctx => completeWithDuplicate
            ? Sse(ctx, Chunk("content", "Answer"), FinishFrame, UsageFrame, UsageFrame, "data: [DONE]")
            : Sse(ctx, Chunk("content", "Answer"), UsageFrame));
        Assert.Equal(completeWithDuplicate, run.Result.Completed);
        Assert.DoesNotContain("prompt_tokens", run.Sse);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Unreadable_data_invalidates_accounting_in_either_order_without_dropping_text(
        bool badFrameFirst, bool notAnObject)
    {
        string invalid = notAnObject ? "data: []" : "data: {";
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "Answer"), FinishFrame,
            badFrameFirst ? invalid : UsageFrame,
            badFrameFirst ? UsageFrame : invalid, "data: [DONE]"));

        Assert.True(run.Result.Completed);
        Assert.Contains("Answer", run.Sse);
        Assert.DoesNotContain("prompt_tokens", run.Sse);
    }

    [Theory]
    [InlineData("\"alpha-7b\"", true)]
    [InlineData("\"another-model\"", false)]
    [InlineData("null", false)]
    public async Task Explicit_usage_model_identity_must_agree_with_the_selected_alias(string model, bool counted)
    {
        string usage = UsageFrame.Replace(
            "\"choices\":[],", "\"model\":" + model + ",\"choices\":[],", StringComparison.Ordinal);
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "Answer"), FinishFrame, usage));

        Assert.True(run.Result.Completed);
        Assert.Contains("Answer", run.Sse);
        Assert.Equal(counted, run.Sse.Contains("prompt_tokens", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("content", true)]
    [InlineData("content", false)]
    [InlineData("reasoning_content", true)]
    [InlineData("reasoning_content", false)]
    [InlineData("reasoning", true)]
    [InlineData("reasoning", false)]
    public async Task Output_after_usage_is_forwarded_but_cannot_certify_token_counts(string field, bool done)
    {
        const string finish = """data: {"choices":[{"finish_reason":"stop"}]}""";
        var run = await RunChat(ctx => done
            ? Sse(ctx, Chunk("content", "Answer"), finish, UsageFrame, Chunk(field, "Late"), "data: [DONE]")
            : Sse(ctx, Chunk("content", "Answer"), finish, UsageFrame, Chunk(field, "Late")));

        Assert.True(run.Result.Completed);
        Assert.Contains("Answer", run.Sse);
        Assert.Contains("Late", run.Sse);
        Assert.DoesNotContain("prompt_tokens", run.Sse);
    }

    [Fact]
    public async Task Empty_deltas_before_finish_and_metadata_after_usage_do_not_invalidate_counts()
    {
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "Answer"),
            Chunk("content", ""), Chunk("reasoning_content", ""),
            """data: {"choices":[{"delta":{"role":"assistant"},"finish_reason":"stop"}]}""",
            UsageFrame, """data: {"choices":[],"object":"chat.completion.chunk"}"""));

        Assert.True(run.Result.Completed);
        Assert.Contains("Answer", run.Sse);
        Assert.Contains("\"prompt_tokens\":24", run.Sse);
    }

    [Fact]
    public async Task An_empty_choice_after_terminal_usage_withholds_counts()
    {
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "Answer"), FinishFrame,
            UsageFrame, Chunk("content", ""), "data: [DONE]"));

        Assert.True(run.Result.Completed);
        Assert.Contains("Answer", run.Sse);
        Assert.DoesNotContain("prompt_tokens", run.Sse);
    }

    [Fact]
    public async Task Unterminated_done_does_not_confirm_provider_usage()
    {
        var run = await RunChat(async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            string text = Chunk("content", "Answer") + "\n\n" + UsageFrame + "\n\ndata: [DONE]";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
            ctx.Response.Close();
        });
        Assert.False(run.Result.Completed);
        Assert.DoesNotContain("prompt_tokens", run.Sse);
    }

    [Fact]
    public async Task An_oversized_external_frame_stops_with_a_bounded_error_and_no_usage()
    {
        string longComment = ": " + new string('x', BoundedSseLineReader.MaximumLineCharacters);
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "Answer"), UsageFrame, longComment, "data: [DONE]"));
        Assert.False(run.Result.Completed);
        Assert.Contains("frame larger than PaRuX accepts", run.Sse);
        Assert.DoesNotContain("prompt_tokens", run.Sse);
    }

    [Fact]
    public async Task Non_object_choices_and_deltas_do_not_interrupt_valid_text_but_withhold_exact_usage()
    {
        var run = await RunChat(ctx => Sse(ctx, """data: {"choices":[false]}""",
            """data: {"choices":[{"delta":"placeholder"}]}""",
            Chunk("content", "Answer"), FinishFrame, UsageFrame, "data: [DONE]"));
        Assert.True(run.Result.Completed);
        Assert.Contains("Answer", run.Sse);
        Assert.DoesNotContain("prompt_tokens", run.Sse);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("1", false)]
    [InlineData("\"  \"", false)]
    [InlineData("\"stop\"", true)]
    public async Task Clean_eof_needs_a_string_finish_reason_to_report_usage(string reason, bool completed)
    {
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "Answer"),
            """data: {"choices":[{"finish_reason":""" + reason + "}]}", UsageFrame));
        Assert.Equal(completed, run.Result.Completed);
        Assert.Equal(completed, run.Sse.Contains("prompt_tokens", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Chat_streams_content_and_reasoning_through_the_bridge_and_completes()
    {
        var run = await RunChat(ctx => Sse(ctx,
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":null}}]}",
            Chunk("reasoning_content", "think"),
            Chunk("content", "Hel"),
            Chunk("content", "lo"),
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}",
            "data: [DONE]"));

        Assert.True(run.Result.Completed);
        Assert.Contains("\"reasoning_content\":\"think\"", run.Sse);
        Assert.Contains("\"content\":\"Hel\"", run.Sse);
        Assert.Contains("\"content\":\"lo\"", run.Sse);
        Assert.EndsWith("data: [DONE]\n\n", run.Sse);
        Assert.Equal("Bearer sk-chat", run.Auth);
        Assert.Contains("\"model\":\"alpha-7b\"", run.RequestBody);
        Assert.Contains("\"stream\":true", run.RequestBody);
        Assert.Contains("Say hello.", run.RequestBody);
        // Nothing PaRuX-specific is imposed on another server's limits.
        Assert.DoesNotContain("max_tokens", run.RequestBody);
        Assert.DoesNotContain("temperature", run.RequestBody);
    }

    [Fact]
    public async Task Chat_forwards_only_the_sampling_values_the_caller_set()
    {
        var chat = new ChatCompletionRequest
        {
            Messages = new List<ChatCompletionMessage> { new() { Role = "user", Content = "hi" } },
            MaxTokens = 64,
            Temperature = 0.2
        };
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "x"), "data: [DONE]"), chat: chat);
        Assert.Contains("\"max_tokens\":64", run.RequestBody);
        Assert.Contains("\"temperature\":0.2", run.RequestBody);
    }

    [Fact]
    public async Task Chat_treats_a_finish_reason_without_done_as_complete()
    {
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "ok"),
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}"));
        Assert.True(run.Result.Completed);
        Assert.EndsWith("data: [DONE]\n\n", run.Sse);
    }

    [Fact]
    public async Task Chat_reports_a_cut_off_answer_instead_of_showing_it_as_finished()
    {
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "partial")));
        Assert.False(run.Result.Completed);
        Assert.Contains("\"content\":\"partial\"", run.Sse);
        Assert.Contains("openai_compatible_provider_error", run.Sse);
        Assert.Contains("ended the answer before finishing", run.Sse);
    }

    [Fact]
    public async Task Chat_surfaces_an_http_error_from_the_server_with_its_message()
    {
        var run = await RunChat(ctx => Json(ctx, 400, "{\"error\":{\"message\":\"context length exceeded\"}}"));
        Assert.False(run.Result.Completed);
        Assert.False(run.Result.CanFallbackToBaseline); // never silently answered by another model
        Assert.DoesNotContain("context length exceeded", run.Sse); // the server's text is not reflected to chat callers
        Assert.Contains("HTTP 400", run.Sse);
    }

    [Fact]
    public async Task Chat_surfaces_an_error_event_sent_inside_the_stream()
    {
        var run = await RunChat(ctx => Sse(ctx, Chunk("content", "a"), "data: {\"error\":{\"message\":\"out of memory\"}}"));
        Assert.False(run.Result.Completed);
        Assert.DoesNotContain("out of memory", run.Sse);
        Assert.Contains("reported an error", run.Sse);
    }

    [Fact]
    public async Task Chat_reports_a_stalled_server_after_the_idle_timeout()
    {
        var gate = new TaskCompletionSource();
        var run = await RunChat(async ctx =>
        {
            context_start(ctx);
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Chunk("content", "a") + "\n\n"));
            await ctx.Response.OutputStream.FlushAsync();
            await Task.WhenAny(gate.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            try { ctx.Response.Abort(); } catch { }
        }, tune: service => service.IdleTimeout = TimeSpan.FromMilliseconds(300));
        gate.TrySetResult();

        Assert.False(run.Result.Completed);
        Assert.Contains("stopped answering", run.Sse);

        static void context_start(HttpListenerContext c) { c.Response.StatusCode = 200; c.Response.ContentType = "text/event-stream"; }
    }

    [Fact]
    public async Task Chat_cancellation_propagates_and_stops_reading()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        Task<(string, LocalInferenceChatStreamResult, string?, string?)> chat = RunChat(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Chunk("content", "a") + "\n\n"));
            await ctx.Response.OutputStream.FlushAsync();
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10));
            try { ctx.Response.Abort(); } catch { }
        }, ct: cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat);
    }

    [Fact]
    public async Task Chat_reports_a_connection_lost_before_any_answer()
    {
        var run = await RunChat(ctx => { ctx.Response.Abort(); return Task.CompletedTask; });
        Assert.False(run.Result.Completed);
        Assert.Contains("openai_compatible_provider_error", run.Sse);
    }

    [Fact]
    public void Bridge_request_leaves_server_defaults_unless_set()
    {
        var chat = new ChatCompletionRequest { Messages = new List<ChatCompletionMessage> { new() { Role = "user", Content = "q" } } };
        LocalInferenceRequest request = LocalInferenceChatBridge.BuildExternalProviderRequest(chat, "m");
        Assert.Equal(0, request.MaxOutputTokens);
        Assert.True(double.IsNaN(request.Temperature));
        Assert.Equal("m", request.ModelVariantId);

        chat.MaxCompletionTokens = 10;
        chat.MaxTokens = 20;
        Assert.Equal(10, LocalInferenceChatBridge.BuildExternalProviderRequest(chat, "m").MaxOutputTokens);
    }

    [Fact]
    public void The_external_engine_is_not_part_of_the_auto_registry()
    {
        var registry = new LocalInferenceEngineRegistry();
        Assert.Null(registry.FindDescriptor(OpenAiCompatibleProviderService.EngineId));
    }

    // ------------------------------------------------------------------ helpers

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class FakeServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();

        public FakeServer(Func<HttpListenerContext, Task> handler)
        {
            int port = FreePort();
            Url = "http://127.0.0.1:" + port;
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch { return; }
                    _ = Task.Run(async () =>
                    {
                        try { await handler(context); }
                        catch { try { context.Response.Abort(); } catch { } }
                    });
                }
            });
        }

        public string Url { get; }

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener.Abort(); } catch { }
        }
    }

    private sealed class ReversibleProtector : ISecretProtector
    {
        public string Description => "test-only reversible encoding";

        public string Protect(string purpose, string plaintext) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(purpose + "\u0000" + plaintext));

        public string? Unprotect(string purpose, string blob)
        {
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(blob));
                string prefix = purpose + "\u0000";
                return decoded.StartsWith(prefix, StringComparison.Ordinal) ? decoded[prefix.Length..] : null;
            }
            catch (FormatException) { return null; }
        }
    }
}
