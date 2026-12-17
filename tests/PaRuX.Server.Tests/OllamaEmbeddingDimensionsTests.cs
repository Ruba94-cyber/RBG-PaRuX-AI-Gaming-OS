using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaEmbeddingDimensionsTests
{
    [Theory]
    [InlineData(false, "384", 503, "not installed")]
    [InlineData(false, "0", 503, "not installed")]
    [InlineData(false, "null", 503, "not installed")]
    [InlineData(false, "64", 400, "supports only dimensions=384")]
    [InlineData(false, "385", 400, "supports only dimensions=384")]
    [InlineData(false, "-1", 400, "non-negative integer")]
    [InlineData(false, "1.5", 400, "non-negative integer")]
    [InlineData(false, "2147483648", 400, "non-negative integer")]
    [InlineData(false, "\"384\"", 400, "non-negative integer")]
    [InlineData(true, "384", 400, "use /api/embed")]
    public async Task Native_embed_routes_accept_only_the_fixed_declared_width_without_loading_a_model(
        bool legacy, string dimension, int expectedStatus, string message)
    {
        using var engine = new EmbeddingService(Path.Combine(Path.GetTempPath(), "parux-no-embedding-" + Guid.NewGuid()));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(new LocalApiEmbeddingsService(engine));
        builder.Services.AddSingleton<LocalApiServerService>(_ => throw new InvalidOperationException("No text provider"));
        builder.Services.AddSingleton<LocalAiProcessManager>(_ => throw new InvalidOperationException("No process manager"));
        await using var app = builder.Build();
        OllamaCompatibilityEndpoints.MapOllamaCompatibilityEndpoints(app);
        string path = legacy ? "/api/embeddings" : "/api/embed";
        var route = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == path);

        string field = legacy ? "prompt" : "input";
        byte[] bytes = Encoding.UTF8.GetBytes("{\"model\":\"parux-embedding\",\"" + field
            + "\":\"query\",\"dimensions\":" + dimension + "}");
        using var requestBody = new MemoryStream(bytes);
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = requestBody;
        context.Response.Body = responseBody;
        await route.RequestDelegate!(context);
        Assert.Equal(expectedStatus, context.Response.StatusCode);
        Assert.Contains(message, Encoding.UTF8.GetString(responseBody.ToArray()));
        Assert.False(engine.IsLoaded);
    }

    [Theory]
    [InlineData(384, 200)]
    [InlineData(383, 502)]
    [InlineData(385, 502)]
    public void Modern_embedding_reply_requires_the_native_width_without_changing_vectors_or_token_count(int actualWidth, int statusCode)
    {
        float[] vector = Enumerable.Repeat(0.25f, actualWidth).ToArray();
        string reply = JsonSerializer.Serialize(new
        {
            data = new[] { new { index = 0, embedding = vector } },
            usage = new { prompt_tokens = 7 }
        });

        IResult result = OllamaCompatibilityEndpoints.TranslateEmbedResponse(
            reply, inputCount: 1, expectedDimensions: EmbeddingService.Dimensions);
        Assert.Equal(statusCode, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        JsonElement wire = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        if (statusCode == 502)
        {
            Assert.False(wire.TryGetProperty("embeddings", out _));
            return;
        }
        Assert.Equal(vector, wire.GetProperty("embeddings")[0].EnumerateArray().Select(value => value.GetSingle()));
        Assert.Equal(7, wire.GetProperty("prompt_eval_count").GetInt32());
    }
}
