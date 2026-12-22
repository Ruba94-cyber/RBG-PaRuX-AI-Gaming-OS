using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaEmptyEmbeddingBatchTests
{
    [Theory]
    [InlineData("""{"model":"parux-embedding","input":[]}""", 200)]
    [InlineData("""{"model":"parux-embedding","input":""}""", 200)]
    [InlineData("""{"model":"parux-embedding","input":"","truncate":false,"dimensions":4,"options":{}}""", 200)]
    [InlineData("""{"model":"fixture-other","input":""}""", 404)]
    [InlineData("""{"model":"fixture-other","input":[40]}""", 404)]
    [InlineData("""{"model":"parux-embedding","input":"","keep_alive":0}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":"","dimensions":385}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":false}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":14}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":{"text":"query"}}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":["query",{}]}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":["query",null]}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":[["query"]]}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":[],"truncate":false,"dimensions":0,"options":{}}""", 200)]
    [InlineData("""{"model":"fixture-other","input":[]}""", 404)]
    [InlineData("""{"input":[]}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":[],"input":["fixture"]}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":[],"truncate":"false"}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":[],"dimensions":1}""", 200)]
    [InlineData("""{"model":"parux-embedding","input":[],"dimensions":385}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":[],"keep_alive":0}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":[],"options":{"num_ctx":2048}}""", 400)]
    [InlineData("""{"model":"parux-embedding","input":null}""", 400)]
    [InlineData("""{"model":"parux-embedding"}""", 400)]
    public async Task Modern_no_work_and_invalid_shapes_never_resolve_the_engine(string body, int expected)
    {
        int resolutions = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<LocalApiEmbeddingsService>(_ =>
        {
            resolutions++;
            throw new InvalidOperationException("The empty request must not resolve an embedding provider.");
        });
        builder.Services.AddSingleton<LocalApiServerService>(_ => throw new InvalidOperationException("No text provider"));
        builder.Services.AddSingleton<LocalAiProcessManager>(_ => throw new InvalidOperationException("No process manager"));
        await using var app = builder.Build();
        OllamaCompatibilityEndpoints.MapOllamaCompatibilityEndpoints(app);
        var route = FindRoute(app, "/api/embed");
        using var request = new MemoryStream(Encoding.UTF8.GetBytes(body));
        using var response = new MemoryStream();
        var context = Request(app, request, response, "/api/embed");
        await route.RequestDelegate!(context);
        Assert.Equal(expected, context.Response.StatusCode);
        Assert.Equal(0, resolutions);
        if (expected != 200) return;
        using var payload = JsonDocument.Parse(response.ToArray());
        var root = payload.RootElement;
        Assert.Equal(new[] { "model", "embeddings" }, root.EnumerateObject().Select(field => field.Name));
        Assert.Equal("parux-embedding", root.GetProperty("model").GetString());
        Assert.Empty(root.GetProperty("embeddings").EnumerateArray());
    }

    [Theory]
    [InlineData("/api/embed", """{"model":"parux-embedding","input":["fixture"]}""", 503)]
    [InlineData("/api/embed", """{"model":"parux-embedding","input":" "}""", 503)]
    [InlineData("/api/embed", """{"model":"parux-embedding","input":[""]}""", 400)]
    [InlineData("/api/embeddings", """{"model":"parux-embedding","prompt":""}""", 400)]
    [InlineData("/api/embeddings", """{"model":"parux-embedding","input":[]}""", 400)]
    [InlineData("/api/embeddings", """{"model":"parux-embedding","prompt":"fixture"}""", 503)]
    public async Task Ordinary_native_and_legacy_input_keep_original_provider_and_validation(string path, string body, int expected)
    {
        using var engine = new EmbeddingService(Path.Combine(Path.GetTempPath(), "parux-no-embedding-" + Guid.NewGuid()));
        int resolutions = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<LocalApiEmbeddingsService>(_ =>
        {
            resolutions++;
            return new(engine);
        });
        builder.Services.AddSingleton<LocalApiServerService>(_ => throw new InvalidOperationException("No text provider"));
        builder.Services.AddSingleton<LocalAiProcessManager>(_ => throw new InvalidOperationException("No process manager"));
        await using var app = builder.Build();
        OllamaCompatibilityEndpoints.MapOllamaCompatibilityEndpoints(app);
        using var request = new MemoryStream(Encoding.UTF8.GetBytes(body));
        using var response = new MemoryStream();
        var context = Request(app, request, response, path);
        await FindRoute(app, path).RequestDelegate!(context);
        Assert.Equal(expected, context.Response.StatusCode);
        Assert.Equal(1, resolutions);
        Assert.False(engine.IsLoaded);
    }

    [Fact]
    public async Task Cancelled_modern_empty_batch_does_not_send_success_or_resolve_provider()
    {
        using var abort = new CancellationTokenSource();
        int resolutions = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<LocalApiEmbeddingsService>(_ =>
        {
            resolutions++;
            throw new InvalidOperationException("The cancelled request must not resolve a provider.");
        });
        builder.Services.AddSingleton<LocalApiServerService>(_ => throw new InvalidOperationException("No text provider"));
        builder.Services.AddSingleton<LocalAiProcessManager>(_ => throw new InvalidOperationException("No process manager"));
        await using var app = builder.Build();
        OllamaCompatibilityEndpoints.MapOllamaCompatibilityEndpoints(app);
        using var request = new CancelAtEndOfBody("""{"model":"parux-embedding","input":[]}""", abort);
        using var response = new MemoryStream();
        var context = Request(app, request, response, "/api/embed");
        context.RequestAborted = abort.Token;
        await Assert.ThrowsAsync<OperationCanceledException>(() => FindRoute(app, "/api/embed").RequestDelegate!(context));
        Assert.Equal(0, resolutions);
        Assert.Equal(0, response.Length);
    }

    private static RouteEndpoint FindRoute(WebApplication app, string path) =>
        Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == path);

    private static DefaultHttpContext Request(WebApplication app, Stream request, Stream response, string path)
    {
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = request.Length;
        context.Request.Body = request;
        context.Response.Body = response;
        return context;
    }

    private sealed class CancelAtEndOfBody(string body, CancellationTokenSource abort) : MemoryStream(Encoding.UTF8.GetBytes(body))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int read = await base.ReadAsync(buffer, ct);
            if (read == 0) abort.Cancel();
            return read;
        }
    }
}
