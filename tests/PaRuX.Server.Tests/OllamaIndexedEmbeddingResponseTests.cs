using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaIndexedEmbeddingResponseTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Complete_batch_preserves_input_order_without_exporting_indices(bool reversed)
    {
        const string first = """{"index":0,"embedding":[0.25,-0.5]}""";
        const string second = """{"index":1,"embedding":[1,2]}""";
        string body = "{\"data\":[" + (reversed ? second + "," + first : first + "," + second)
            + "],\"usage\":{\"prompt_tokens\":7}}";

        IResult response = OllamaCompatibilityEndpoints.TranslateEmbedResponse(body, inputCount: 2);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        using var wire = JsonSerializer.SerializeToDocument(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        Assert.Equal("parux-embedding", wire.RootElement.GetProperty("model").GetString());
        var vectors = wire.RootElement.GetProperty("embeddings");
        Assert.Equal(0.25f, vectors[0][0].GetSingle());
        Assert.Equal(1f, vectors[1][0].GetSingle());
        Assert.Equal(7, wire.RootElement.GetProperty("prompt_eval_count").GetInt32());
    }

    [Fact]
    public void A_single_vector_preserves_the_native_array_shape()
    {
        const string body = """{"data":[{"index":0,"embedding":[0.75]}]}""";
        IResult response = OllamaCompatibilityEndpoints.TranslateEmbedResponse(body, inputCount: 1);
        using var wire = JsonSerializer.SerializeToDocument(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        Assert.Equal(0.75f, wire.RootElement.GetProperty("embeddings")[0][0].GetSingle());
        Assert.Equal(JsonValueKind.Null, wire.RootElement.GetProperty("prompt_eval_count").ValueKind);
    }

    [Fact]
    public void Legacy_embed_returns_only_the_requested_single_vector()
    {
        IResult response = OllamaCompatibilityEndpoints.TranslateEmbedResponse(
            """{"data":[{"index":0,"embedding":[0.75]}],"usage":{"prompt_tokens":7}}""",
            inputCount: 1, legacy: true);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        var wire = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        Assert.Single(wire.EnumerateObject());
        Assert.Equal(0.75f, wire.GetProperty("embedding")[0].GetSingle());
    }

    [Theory]
    [InlineData("""{"data":[{"index":1,"embedding":[0.75]}]}""")]
    [InlineData("""{"data":[{"embedding":[0.75]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[0.75]},{"index":1,"embedding":[1]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[0.75]}],"error":{}}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1e60]}]}""")]
    [InlineData("""{"data":[{"index":0,"index":1,"embedding":[0.75]}]}""")]
    public void Legacy_embed_refuses_ambiguous_or_malformed_vectors(string body)
    {
        IResult response = OllamaCompatibilityEndpoints.TranslateEmbedResponse(body, inputCount: 1, legacy: true);
        Assert.Equal(502, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        var wire = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        Assert.False(wire.TryGetProperty("embedding", out _));
    }

    [Theory]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":0,"embedding":[2]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"embedding":[2]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":"1","embedding":[2]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":2,"embedding":[2]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":1,"index":0,"embedding":[2]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":1}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":1,"embedding":[1e40]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":1,"embedding":[1,2]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":1,"embedding":[]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":1,"embedding":[null]}]}""")]
    [InlineData("""{"error":{"message":"provider failed"},"data":[{"index":0,"embedding":[1]},{"index":1,"embedding":[2]}]}""")]
    public void Ambiguous_or_incomplete_vectors_never_become_a_successful_partial_batch(string body)
    {
        IResult response = OllamaCompatibilityEndpoints.TranslateEmbedResponse(body, inputCount: 2);
        Assert.Equal(502, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        using var wire = JsonSerializer.SerializeToDocument(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        Assert.False(wire.RootElement.TryGetProperty("embeddings", out _));
    }
}
