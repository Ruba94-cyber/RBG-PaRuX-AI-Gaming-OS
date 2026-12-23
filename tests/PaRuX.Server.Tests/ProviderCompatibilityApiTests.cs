using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Request/response shapes of the OpenAI, Jina/Cohere and Ollama compatibility routes, over fakes.</summary>
public sealed class ProviderCompatibilityHandlerTests
{
    private sealed class FakeReranker(bool available, params float?[] scores) : IRetrievalRerankerProvider
    {
        public int Calls { get; private set; }
        public RetrievalRerankerIdentity Identity { get; } = new("fake", "fake-reranker", "1");
        public bool IsAvailable => available;
        public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents)
        {
            Calls++;
            return scores;
        }
    }

    private static async Task<(int Status, string? ContentType, byte[] Body)> Run(IResult result)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider()
        };
        var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, context.Response.ContentType, body.ToArray());
    }

    private static JsonNode Json(byte[] body) => JsonNode.Parse(Encoding.UTF8.GetString(body))!;

    [Fact]
    public async Task Rerank_orders_by_relevance_and_honours_top_n_and_return_documents()
    {
        var response = await Run(ProviderMediaEndpoints.HandleRerank(
            """{"model":"any","query":"q","documents":["a",{"text":"b"},"c"],"top_n":2,"return_documents":true}""",
            new FakeReranker(true, -2f, 3f, 0f), CancellationToken.None));

        Assert.Equal(200, response.Status);
        JsonNode root = Json(response.Body);
        Assert.Equal("fake-reranker", root["model"]!.GetValue<string>());
        JsonArray results = root["results"]!.AsArray();
        Assert.Equal(2, results.Count);
        Assert.Equal(1, results[0]!["index"]!.GetValue<int>());
        Assert.Equal("b", results[0]!["document"]!["text"]!.GetValue<string>());
        Assert.Equal(2, results[1]!["index"]!.GetValue<int>());
        Assert.Equal(0.5, results[1]!["relevance_score"]!.GetValue<double>(), 6);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("[]")]
    [InlineData("""{"documents":["a"]}""")]
    [InlineData("""{"query":"q","documents":[]}""")]
    [InlineData("""{"query":"q","documents":[1]}""")]
    [InlineData("""{"query":"q","documents":["a"],"top_n":0}""")]
    public async Task Invalid_rerank_requests_never_reach_the_engine(string body)
    {
        var reranker = new FakeReranker(true, 1f);
        var response = await Run(ProviderMediaEndpoints.HandleRerank(body, reranker, CancellationToken.None));

        Assert.Equal(400, response.Status);
        Assert.Equal("invalid_request_error", Json(response.Body)["error"]!["type"]!.GetValue<string>());
        Assert.Equal(0, reranker.Calls);
    }

    [Fact]
    public async Task Rerank_reports_a_missing_or_partial_engine_instead_of_inventing_scores()
    {
        const string body = """{"query":"q","documents":["a","b"]}""";
        var missing = await Run(ProviderMediaEndpoints.HandleRerank(body, new FakeReranker(false), CancellationToken.None));
        var partial = await Run(ProviderMediaEndpoints.HandleRerank(body, new FakeReranker(true, 1f, null), CancellationToken.None));

        Assert.Equal(503, missing.Status);
        Assert.Equal(503, partial.Status);
    }

    private static HttpRequest Multipart(string? format, byte[]? audio, string field = "file")
    {
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent("whisper-1"), "model");
        if (format != null) content.Add(new StringContent(format), "response_format");
        if (audio != null) content.Add(new ByteArrayContent(audio), field, "clip.mp3");
        var body = new MemoryStream();
        content.CopyTo(body, null, CancellationToken.None);
        body.Position = 0;
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = content.Headers.ContentType!.ToString();
        context.Request.ContentLength = body.Length;
        context.Request.Body = body;
        return context.Request;
    }

    [Theory]
    [InlineData(null, "application/json")]
    [InlineData("text", "text/plain")]
    public async Task Transcription_forwards_the_uploaded_audio_to_the_speech_service(string? format, string contentType)
    {
        TranscribeRequest? seen = null;
        var response = await Run(await ProviderMediaEndpoints.HandleTranscriptionAsync(Multipart(format, [1, 2, 3]),
            (request, _) =>
            {
                seen = request;
                return Task.FromResult(new TranscribeResponse { Text = "hello" });
            }, CancellationToken.None));

        Assert.Equal(200, response.Status);
        Assert.StartsWith(contentType, response.ContentType);
        Assert.Contains("hello", Encoding.UTF8.GetString(response.Body));
        Assert.Equal("clip.mp3", seen!.FileName);
        Assert.Equal(new byte[] { 1, 2, 3 }, Convert.FromBase64String(seen.AudioBase64));
    }

    [Theory]
    [InlineData("srt", "file", true)]
    [InlineData("verbose_json", "file", true)]
    [InlineData(null, "audio", true)]
    [InlineData(null, "file", false)]
    public async Task Unsupported_transcription_requests_are_refused_before_inference(string? format, string field, bool hasAudio)
    {
        var response = await Run(await ProviderMediaEndpoints.HandleTranscriptionAsync(
            Multipart(format, hasAudio ? [1] : null, field),
            (_, _) => throw new Xunit.Sdk.XunitException("inference must not run"), CancellationToken.None));

        Assert.Equal(400, response.Status);
    }

    [Fact]
    public async Task An_oversized_upload_is_refused_from_its_declared_length()
    {
        HttpRequest request = Multipart(null, [1]);
        request.ContentLength = ProviderMediaEndpoints.MaximumTranscriptionBodyBytes + 1;

        var response = await Run(await ProviderMediaEndpoints.HandleTranscriptionAsync(request,
            (_, _) => throw new Xunit.Sdk.XunitException("inference must not run"), CancellationToken.None));

        Assert.Equal(413, response.Status);
    }

    [Fact]
    public async Task Gaming_is_reported_in_the_openai_envelope()
    {
        var response = await Run(await ProviderMediaEndpoints.HandleTranscriptionAsync(Multipart(null, [1]),
            (_, _) => throw new SpeechUnavailableDuringGamingException("Gaming"), CancellationToken.None));

        Assert.Equal(409, response.Status);
        Assert.Equal("gaming_active", Json(response.Body)["error"]!["code"]!.GetValue<string>());
    }

    private static byte[] Wav(byte[] samples, int rate = 24000)
    {
        var wav = new byte[44 + samples.Length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + samples.Length);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), samples.Length);
        samples.CopyTo(wav.AsSpan(44));
        return wav;
    }

    [Theory]
    [InlineData("wav", "audio/wav", 48)]
    [InlineData("pcm", "audio/pcm", 4)]
    public async Task Speech_returns_audio_bytes_and_maps_openai_voice_names_to_the_default(string format, string type, int length)
    {
        SynthesizeRequest? seen = null;
        var response = await Run(await ProviderMediaEndpoints.HandleSpeechAsync(
            "{\"model\":\"tts-1\",\"input\":\"hi\",\"voice\":\"alloy\",\"response_format\":\"" + format + "\"}",
            (request, _) =>
            {
                seen = request;
                return Task.FromResult(new SynthesizeResponse { Base64Data = Convert.ToBase64String(Wav([1, 2, 3, 4])) });
            }, CancellationToken.None));

        Assert.Equal(200, response.Status);
        Assert.Equal(type, response.ContentType);
        Assert.Equal(length, response.Body.Length);
        Assert.Equal(string.Empty, seen!.Voice);
    }

    [Theory]
    [InlineData("""{"input":""}""")]
    [InlineData("""{"input":"hi","response_format":"mp3"}""")]
    [InlineData("""{"input":"hi","speed":1.5}""")]
    public async Task Unsupported_speech_requests_are_refused_before_synthesis(string body)
    {
        var response = await Run(await ProviderMediaEndpoints.HandleSpeechAsync(body,
            (_, _) => throw new Xunit.Sdk.XunitException("synthesis must not run"), CancellationToken.None));

        Assert.Equal(400, response.Status);
    }

    [Fact]
    public void Pcm_extraction_refuses_an_unexpected_sample_rate() =>
        Assert.Null(ProviderMediaEndpoints.ReadPcm16Mono24Khz(Wav([1, 2], rate: 16000)));

    [Fact]
    public async Task Images_return_base64_data_at_the_requested_size()
    {
        ImageGenerationRequest? seen = null;
        var response = await Run(await ProviderMediaEndpoints.HandleImageAsync(
            """{"prompt":"a cat","size":"768x512"}""",
            (request, _) =>
            {
                seen = request;
                return Task.FromResult(new ImageGenerationResponse { Base64Data = "AQID" });
            }, () => false, CancellationToken.None, CancellationToken.None));

        Assert.Equal(200, response.Status);
        Assert.Equal("AQID", Json(response.Body)["data"]![0]!["b64_json"]!.GetValue<string>());
        Assert.Equal((768, 512), (seen!.Width, seen.Height));
    }

    [Theory]
    [InlineData("""{"prompt":""}""")]
    [InlineData("""{"prompt":"x","n":2}""")]
    [InlineData("""{"prompt":"x","response_format":"url"}""")]
    [InlineData("""{"prompt":"x","size":"100x100"}""")]
    [InlineData("""{"prompt":"x","size":"4096x4096"}""")]
    public async Task Unsupported_image_requests_are_refused_before_generation(string body)
    {
        var response = await Run(await ProviderMediaEndpoints.HandleImageAsync(body,
            (_, _) => throw new Xunit.Sdk.XunitException("generation must not run"),
            () => false, CancellationToken.None, CancellationToken.None));

        Assert.Equal(400, response.Status);
    }

    [Theory]
    [InlineData("desktop", false, false, null)]
    [InlineData("apikey:1", false, false, null)]
    [InlineData("device:1", false, false, 403)]
    [InlineData("web:1", false, false, 403)]
    [InlineData("desktop", true, false, 403)]
    [InlineData("desktop", false, true, 409)]
    public async Task Image_admission_follows_owner_corporate_and_gaming_gates(string owner, bool corporate, bool gaming, int? status)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Items["PaRuXOwner"] = owner;

        IResult? refused = ProviderMediaEndpoints.RefuseImageCaller(context, _ => true, corporate, gaming);

        Assert.Equal(status, refused == null ? null : (int?)(await Run(refused)).Status);
    }

    private static HttpContext KeyCaller(string keyId)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Items["PaRuXOwner"] = "apikey:" + keyId;
        return context;
    }

    [Fact]
    public async Task A_new_key_cannot_generate_images_until_the_owner_enables_it()
    {
        string path = Path.Combine(Path.GetTempPath(), "parux-keyscope-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var keys = new ApiKeyService(path);
            string id = keys.Create("script").Id;
            IResult? Refusal() => ProviderMediaEndpoints.RefuseImageCaller(KeyCaller(id), keys.AllowsImageGeneration,
                corporate: false, gaming: false);

            Assert.False(Assert.Single(keys.List()).AllowImageGeneration);
            var denied = await Run(Refusal()!);
            Assert.Equal(403, denied.Status);
            JsonNode error = Json(denied.Body)["error"]!;
            Assert.Equal("image_generation_not_enabled", error["code"]!.GetValue<string>());
            Assert.Contains("Allow image generation", error["message"]!.GetValue<string>());

            Assert.True(keys.SetImageGeneration(id, true));
            Assert.Null(Refusal());
            Assert.Null(ProviderMediaEndpoints.RefuseImageCaller(KeyCaller(id),
                new ApiKeyService(path).AllowsImageGeneration, corporate: false, gaming: false));

            Assert.True(keys.SetImageGeneration(id, false));
            Assert.NotNull(Refusal());
            Assert.False(keys.SetImageGeneration("missing", true));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_stored_key_without_the_permission_field_reads_as_off()
    {
        string path = Path.Combine(Path.GetTempPath(), "parux-keyscope-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path,
                """{"keys":[{"id":"old1","name":"legacy","hash":"00","createdUtc":"2026-01-01T00:00:00Z"}]}""");
            var keys = new ApiKeyService(path);

            Assert.False(Assert.Single(keys.List()).AllowImageGeneration);
            Assert.False(keys.AllowsImageGeneration("old1"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task A_full_admission_gate_answers_429()
    {
        using var gate = new SemaphoreSlim(0, 1);
        var response = await Run(await ProviderMediaEndpoints.AdmitAsync(gate,
            () => throw new Xunit.Sdk.XunitException("work must not run")));

        Assert.Equal(429, response.Status);
    }

    [Theory]
    [InlineData("""{"model":"m.gguf"}""", "application/x-ndjson")]
    [InlineData("""{"name":"m.gguf:latest","stream":false}""", "application/json")]
    public async Task Pull_succeeds_only_for_an_installed_model(string body, string contentType)
    {
        var installed = await Run(OllamaModelManagementEndpoints.HandlePull(body, name => name == "m.gguf"));
        var absent = await Run(OllamaModelManagementEndpoints.HandlePull(body, _ => false));

        Assert.Equal(200, installed.Status);
        Assert.StartsWith(contentType, installed.ContentType);
        Assert.Contains("\"success\"", Encoding.UTF8.GetString(installed.Body));
        Assert.Equal(501, absent.Status);
        Assert.IsAssignableFrom<JsonValue>(Json(absent.Body)["error"]);
    }

    [Theory]
    [InlineData(ManagedModelDeleteStatus.Deleted, 200)]
    [InlineData(ManagedModelDeleteStatus.NotFound, 404)]
    [InlineData(ManagedModelDeleteStatus.Refused, 409)]
    [InlineData(ManagedModelDeleteStatus.Invalid, 400)]
    public async Task Delete_reports_the_guarded_deletion_result(ManagedModelDeleteStatus outcome, int status)
    {
        var response = await Run(await OllamaModelManagementEndpoints.HandleDeleteAsync("""{"model":"m.gguf"}""",
            _ => false, (_, _) => Task.FromResult(new ManagedModelDeleteResult { Status = outcome, Message = "why" }),
            CancellationToken.None));

        Assert.Equal(status, response.Status);
    }

    [Theory]
    [InlineData("""{"model":"parux-main"}""")]
    [InlineData("""{"model":"a.gguf","name":"b.gguf"}""")]
    [InlineData("{}")]
    public async Task Delete_never_acts_on_an_alias_or_an_ambiguous_selector(string body)
    {
        var response = await Run(await OllamaModelManagementEndpoints.HandleDeleteAsync(body,
            name => name == "parux-main", (_, _) => throw new Xunit.Sdk.XunitException("nothing may be deleted"),
            CancellationToken.None));

        Assert.Equal(400, response.Status);
    }
}

/// <summary>The same routes on the real host: authentication and ownership, with requests that stop at validation.</summary>
public sealed class ProviderCompatibilityRouteTests : IClassFixture<ApiSecurityTests.PaRuXFactory>
{
    private readonly ApiSecurityTests.PaRuXFactory _factory;

    public ProviderCompatibilityRouteTests(ApiSecurityTests.PaRuXFactory factory) => _factory = factory;

    private sealed class BodyDetection : Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private static HttpRequestMessage Request(string method, string path, string json) => new(new HttpMethod(method), path)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    [Theory]
    [InlineData("POST", "/api/pull")]
    [InlineData("DELETE", "/api/delete")]
    [InlineData("POST", "/api/copy")]
    [InlineData("POST", "/api/create")]
    [InlineData("POST", "/v1/rerank")]
    [InlineData("POST", "/v1/audio/speech")]
    [InlineData("POST", "/v1/images/generations")]
    public async Task Every_new_route_requires_a_credential(string method, string path)
    {
        using HttpClient anonymous = _factory.CreateClient();

        HttpResponseMessage response = await anonymous.SendAsync(Request(method, path, "{}"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/pull")]
    [InlineData("DELETE", "/api/delete")]
    [InlineData("POST", "/api/copy")]
    [InlineData("POST", "/api/create")]
    public async Task An_api_key_cannot_manage_models_and_gets_an_ollama_error(string method, string path)
    {
        ApiKeyService keys = _factory.Services.GetRequiredService<ApiKeyService>();
        ApiKeyCreated created = keys.Create("third-party app");
        try
        {
            using HttpClient client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Key);

            HttpResponseMessage response = await client.SendAsync(Request(method, path, """{"model":"m.gguf"}"""));

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.IsAssignableFrom<JsonValue>(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]);
        }
        finally { keys.Revoke(created.Id); }
    }

    [Theory]
    [InlineData("POST", "/api/pull")]
    [InlineData("DELETE", "/api/delete")]
    [InlineData("POST", "/api/copy")]
    [InlineData("POST", "/api/create")]
    [InlineData("POST", "/v1/rerank")]
    [InlineData("POST", "/v1/images/generations")]
    [InlineData("PUT", "/api/v1/apikeys/{id}/image-generation")]
    public async Task A_paired_device_is_refused_by_the_owner_gated_routes(string method, string path)
    {
        RouteEndpoint endpoint = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == path
                && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext { RequestServices = _factory.Services };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Items["PaRuXOwner"] = "device:paired-id";
        context.Request.RouteValues["id"] = "missing";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream("{}"u8.ToArray());
        context.Request.ContentLength = 2;
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>(new BodyDetection());
        context.Response.Body = new MemoryStream();

        await endpoint.RequestDelegate!(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/create", "{}", HttpStatusCode.NotImplemented)]
    [InlineData("POST", "/api/copy", "{}", HttpStatusCode.NotImplemented)]
    [InlineData("DELETE", "/api/delete", """{"model":"parux-main"}""", HttpStatusCode.BadRequest)]
    [InlineData("POST", "/v1/rerank", "{}", HttpStatusCode.BadRequest)]
    [InlineData("POST", "/v1/audio/speech", "{}", HttpStatusCode.BadRequest)]
    [InlineData("POST", "/v1/audio/transcriptions", "{}", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("POST", "/v1/audio/translations", "{}", HttpStatusCode.NotImplemented)]
    [InlineData("POST", "/v1/images/generations", "{}", HttpStatusCode.BadRequest)]
    public async Task The_desktop_reaches_each_route(string method, string path, string body, HttpStatusCode expected)
    {
        using HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-PaRuX-Token", _factory.Services.GetRequiredService<ServerState>().Token);

        HttpResponseMessage response = await client.SendAsync(Request(method, path, body));

        Assert.Equal(expected, response.StatusCode);
    }
}
