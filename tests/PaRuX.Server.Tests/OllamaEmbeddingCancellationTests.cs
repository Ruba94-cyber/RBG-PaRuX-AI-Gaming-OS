using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaEmbeddingCancellationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cancelled_embedding_request_stops_after_body_read_before_parsing_or_model_work(
        bool legacy, bool malformed)
    {
        using var request = new CancellationTokenSource();
        // No installed pack or native session. No host starts and no socket is opened.
        using var engine = new EmbeddingService(Path.Combine(Path.GetTempPath(), "parux-no-embedding-" + Guid.NewGuid()));
        var service = new LocalApiEmbeddingsService(engine);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton<LocalApiServerService>(_ => throw new InvalidOperationException("No text provider"));
        builder.Services.AddSingleton<LocalAiProcessManager>(_ => throw new InvalidOperationException("No process manager"));
        await using var app = builder.Build();
        OllamaCompatibilityEndpoints.MapOllamaCompatibilityEndpoints(app);
        string path = legacy ? "/api/embeddings" : "/api/embed";
        var route = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == path);

        const string modern = """{"model":"parux-embedding","input":["query","query document"]}""";
        const string single = """{"model":"parux-embedding","prompt":"query"}""";
        byte[] bytes = Encoding.UTF8.GetBytes(malformed ? "{" : legacy ? single : modern);
        using var requestBody = new CancelAtEndOfBody(bytes, request);
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = app.Services, RequestAborted = request.Token };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = requestBody;
        context.Response.Body = responseBody;
        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() => route.RequestDelegate!(context));
        Assert.Equal(request.Token, cancelled.CancellationToken);
        Assert.False(engine.IsLoaded);
        Assert.Equal(0, responseBody.Length);
    }

    private sealed class CancelAtEndOfBody(byte[] bytes, CancellationTokenSource abort) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0) abort.Cancel();
            return read;
        }
    }

}
