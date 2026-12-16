using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaShowCatalogIdentityTests
{
    [Theory]
    [InlineData("""{"model":"PARUX-MAIN"}""")]
    [InlineData("""{"name":"PaRuX-MaIn"}""")]
    [InlineData("""{"model":"PARUX-MAIN","name":"parux-main"}""")]
    [InlineData("""{"model":"parux-main","name":"PARUX-MAIN"}""")]
    public void Show_resolves_case_equivalent_selectors_in_the_advertised_catalog(string body)
    {
        int catalogReads = 0;
        IResult result = OllamaCompatibilityEndpoints.BuildShowResult(body, () =>
        {
            catalogReads++;
            return [Model("parux-main"), Model("parux-coding")];
        });

        Assert.Equal(1, catalogReads);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        JsonElement payload = Payload(result);
        Assert.Equal(new[] { "completion", "chat", "tools" },
            payload.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(payload.GetProperty("model_info").EnumerateObject());
    }

    [Fact]
    public void The_canonical_embedding_catalog_id_still_has_only_embedding_capability_and_ONNX_format()
    {
        string id = LocalApiEmbeddingsService.ModelId;
        IResult result = OllamaCompatibilityEndpoints.BuildShowResult(
            JsonSerializer.Serialize(new { model = id.ToUpperInvariant() }), () => [Model(id)]);

        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        JsonElement payload = Payload(result);
        Assert.Equal("onnx", payload.GetProperty("details").GetProperty("format").GetString());
        Assert.Equal(new[] { "embedding" }, payload.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()));
    }

    [Theory]
    [InlineData("parux-main", true)]
    [InlineData("PARUX-MAIN", true)]
    [InlineData("not-advertised", false)]
    [InlineData("parux-main:latest", false)]
    public void A_collision_or_unadvertised_name_stays_not_found_without_payload(string selected, bool collision)
    {
        IResult result = OllamaCompatibilityEndpoints.BuildShowResult(
            JsonSerializer.Serialize(new { model = selected }),
            () => collision ? [Model("parux-main"), Model("PARUX-MAIN")] : [Model("parux-main")]);

        Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        JsonElement payload = Payload(result);
        Assert.True(payload.TryGetProperty("error", out _));
        Assert.False(payload.TryGetProperty("capabilities", out _));
    }

    [Theory]
    [InlineData("""{"model":"parux-main","model":"parux-main"}""")]
    [InlineData("""{"name":"parux-main","name":"PARUX-MAIN"}""")]
    [InlineData("""{"model":"parux-main","name":"parux-coding"}""")]
    [InlineData("""{"model":" parux-main "}""")]
    [InlineData("""{"model":null,"name":"parux-main"}""")]
    [InlineData("""{"model":"\uD800"}""")]
    [InlineData("[]")]
    public void Invalid_selector_never_reads_the_catalog(string invalid)
    {
        IResult result = OllamaCompatibilityEndpoints.BuildShowResult(invalid,
            () => throw new InvalidOperationException("The catalogue is outside invalid selector handling."));
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    private static JsonElement Payload(IResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    private static LocalApiServerService.LocalApiModel Model(string id) => new(id, "model", 0, "parux", null);
}
