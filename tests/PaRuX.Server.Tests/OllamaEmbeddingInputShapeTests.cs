using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaEmbeddingInputShapeTests
{
    [Theory]
    [InlineData(true, """{"prompt":"alpha"}""", 200, "\"alpha\"", true)]
    [InlineData(true, """{"input":"alpha"}""", 200, "\"alpha\"", true)]
    [InlineData(true, """{"prompt":"alpha","input":"alpha"}""", 200, "\"alpha\"", true)]
    [InlineData(true, """{"prompt":"alpha","input":"\u0061lpha"}""", 200, "\"alpha\"", true)]
    [InlineData(true, """{"prompt":null,"input":"alpha"}""", 200, "\"alpha\"", true)]
    [InlineData(true, """{"prompt":"alpha","input":null}""", 200, "\"alpha\"", true)]
    [InlineData(true, """{"prompt":"alpha","input":"different"}""", 400, null, true)]
    [InlineData(true, """{"prompt":"alpha","input":"Alpha"}""", 400, null, true)]
    [InlineData(true, """{"prompt":"alpha","input":" alpha "}""", 400, null, true)]
    [InlineData(true, """{"prompt":"alpha","input":[]}""", 400, null, true)]
    [InlineData(true, """{"prompt":"alpha","input":false}""", 400, null, true)]
    [InlineData(true, """{"prompt":"alpha","input":"\uD800"}""", 400, null, true)]
    [InlineData(true, """{"input":["alpha"]}""", 400, null, true)]
    [InlineData(true, """{"prompt":"alpha","truncate":false}""", 400, null, true)]
    [InlineData(false, """{"input":"alpha"}""", 200, "\"alpha\"", true)]
    [InlineData(false, """{"input":["alpha","beta"],"truncate":false}""", 200, "[\"alpha\",\"beta\"]", false)]
    [InlineData(false, """{"input":"alpha","prompt":null}""", 200, "\"alpha\"", true)]
    [InlineData(false, """{"input":"alpha","prompt":"alpha"}""", 400, null, true)]
    [InlineData(false, """{"input":"alpha","prompt":42}""", 400, null, true)]
    [InlineData(false, """{"input":"alpha","prompt":"different"}""", 400, null, true)]
    [InlineData(false, """{"prompt":"alpha"}""", 400, null, true)]
    public void The_route_never_silently_substitutes_another_input(
        bool legacy, string request, int status, string? expectedInput, bool expectedTruncate)
    {
        string source = "{\"model\":\"" + LocalApiEmbeddingsService.ModelId + "\"," + request[1..];
        IResult? failure = OllamaCompatibilityEndpoints.ReadEmbeddingRequest(source, legacy,
            out JsonNode? input, out bool truncate);
        if (status == 200)
        {
            Assert.Null(failure);
            Assert.Equal(expectedInput, input?.ToJsonString());
            Assert.Equal(expectedTruncate, truncate);
        }
        else
        {
            Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeHttpResult>(failure).StatusCode);
        }
    }

    [Theory]
    [InlineData(true, "{}", 503)]
    [InlineData(false, "{}", 503)]
    [InlineData(true, "null", 503)]
    [InlineData(false, "null", 503)]
    [InlineData(true, """{"num_ctx":2048}""", 400)]
    [InlineData(false, """{"num_ctx":2048}""", 400)]
    [InlineData(true, """{"num_ctx":null}""", 400)]
    [InlineData(false, """{"num_ctx":null}""", 400)]
    [InlineData(true, "[]", 400)]
    [InlineData(false, "false", 400)]
    public void Native_embedding_handlers_accept_an_empty_option_map_without_enabling_runtime_options(
        bool legacy, string options, int expected)
    {
        // An unavailable engine produces a distinct response only after real
        // request admission. No installed model, host, or socket is needed.
        using var engine = new EmbeddingService(Path.Combine(Path.GetTempPath(), "parux-no-embedding-" + Guid.NewGuid()));
        var service = new LocalApiEmbeddingsService(engine);
        string body = "{\"model\":\"parux-embedding\",\"" + (legacy ? "prompt" : "input")
            + "\":\"fixture\",\"options\":" + options + "}";
        IResult result = legacy
            ? OllamaCompatibilityEndpoints.HandleEmbeddings(body, service)
            : OllamaCompatibilityEndpoints.HandleEmbed(body, service);
        Assert.Equal(expected, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.False(engine.IsLoaded);
    }

    [Fact]
    public void A_different_embedding_model_is_still_refused()
    {
        IResult? failure = OllamaCompatibilityEndpoints.ReadEmbeddingRequest(
            """{"model":"fixture-other","input":"alpha"}""", false, out _, out _);
        Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(failure).StatusCode);
    }
}
