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
    [InlineData(false, "64", 503, "not installed")]
    [InlineData(false, "385", 400, "supports dimensions from 0 to 384")]
    [InlineData(false, "-1", 400, "non-negative integer")]
    [InlineData(false, "1.5", 400, "non-negative integer")]
    [InlineData(false, "2147483648", 400, "non-negative integer")]
    [InlineData(false, "\"384\"", 400, "non-negative integer")]
    [InlineData(true, "384", 400, "use /api/embed")]
    public async Task Native_embed_routes_accept_only_dimensions_within_the_declared_width_without_loading_a_model(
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

    [Theory]
    [InlineData(0, 384, 200)]
    [InlineData(384, 384, 200)]
    [InlineData(1, 1, 200)]
    [InlineData(2, 2, 200)]
    [InlineData(383, 383, 200)]
    [InlineData(385, 0, 400)]
    public void Actual_modern_handler_projects_only_validated_prefixes_preserving_order_and_token_count(
        int requested, int width, int expected)
    {
        float[] first = new float[384];
        float[] second = new float[384];
        first[0] = 0.3f;
        first[1] = -0.4f;
        first[^1] = (float)Math.Sqrt(0.75);
        second[^1] = 1;
        string reply = JsonSerializer.Serialize(new
        {
            data = new[] { new { index = 1, embedding = second }, new { index = 0, embedding = first } },
            usage = new { prompt_tokens = 7 }
        });
        int dispatches = 0;
        IResult result = OllamaCompatibilityEndpoints.HandleEmbedWith(
            "{\"model\":\"parux-embedding\",\"input\":[\"first\",\"second\"],\"truncate\":false,\"dimensions\":" + requested + "}",
            (payload, truncate, token) =>
            {
                dispatches++;
                Assert.False(truncate);
                using var json = JsonDocument.Parse(payload);
                Assert.False(json.RootElement.TryGetProperty("dimensions", out _));
                Assert.Equal(new[] { "first", "second" }, json.RootElement.GetProperty("input").EnumerateArray().Select(x => x.GetString()));
                return LocalApiCompletionResult.Ok(reply);
            }, CancellationToken.None);
        Assert.Equal(expected, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(expected == 200 ? 1 : 0, dispatches);
        if (expected != 200) return;
        JsonElement wire = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        float[][] vectors = wire.GetProperty("embeddings").Deserialize<float[][]>()!;
        Assert.Equal(new[] { width, width }, vectors.Select(v => v.Length));
        Assert.Equal(7, wire.GetProperty("prompt_eval_count").GetInt32());
        if (width == 384)
        {
            Assert.Equal(first, vectors[0]);
            Assert.Equal(second, vectors[1]);
        }
        else
        {
            Assert.Equal(width == 1 ? 1 : 0.6, vectors[0][0], 6);
            if (width > 1) Assert.Equal(-0.8, vectors[0][1], 6);
            Assert.All(vectors[1], value => Assert.Equal(0f, value));
        }
    }

    [Theory]
    [InlineData("short")]
    [InlineData("malformed-tail")]
    [InlineData("overflowing-prefix")]
    [InlineData("duplicate-index")]
    public void An_opt_in_projection_never_certifies_malformed_native_vectors(string fault)
    {
        object[] vector = Enumerable.Repeat<object>(0.25f, fault == "short" ? 383 : 384).ToArray();
        if (fault == "malformed-tail") vector[^1] = "not-a-number";
        if (fault == "overflowing-prefix") vector[0] = float.MaxValue;
        string reply = JsonSerializer.Serialize(new
        {
            data = new[] { new { index = 0, embedding = vector }, new { index = fault == "duplicate-index" ? 0 : 1, embedding = vector } }
        });
        var result = OllamaCompatibilityEndpoints.HandleEmbedWith(
            """{"model":"parux-embedding","input":["first","second"],"dimensions":2}""",
            (_, _, _) => LocalApiCompletionResult.Ok(reply), CancellationToken.None);
        Assert.Equal(502, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public void Prefix_denominator_floor_retains_a_finite_tiny_value()
    {
        float[] vector = new float[384];
        vector[0] = 1e-30f;
        vector[^1] = 1;
        string reply = JsonSerializer.Serialize(new { data = new[] { new { index = 0, embedding = vector } } });
        var result = OllamaCompatibilityEndpoints.HandleEmbedWith(
            """{"model":"parux-embedding","input":"first","dimensions":1}""",
            (_, _, _) => LocalApiCompletionResult.Ok(reply), CancellationToken.None);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        JsonElement wire = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.InRange(wire.GetProperty("embeddings")[0][0].GetSingle(), 0.999e-18f, 1.001e-18f);
    }
}
