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

    [Theory]
    [InlineData("""{"model":"PARUX-MAIN","system":"","template":"","verbose":false,"options":null,"name":""}""")]
    [InlineData("""{"model":"","system":"","template":"","verbose":false,"options":null,"name":"PARUX-MAIN"}""")]
    [InlineData("""{"name":"","model":"parux-main"}""")]
    [InlineData("""{"name":"parux-main","model":""}""")]
    public void Go_show_requests_with_a_zero_value_selector_use_only_the_nonempty_selector(string body)
    {
        int catalogReads = 0;
        var result = OllamaCompatibilityEndpoints.BuildShowResult(body, () =>
        {
            catalogReads++;
            return [Model("parux-main"), Model("parux-coding")];
        });
        Assert.Equal(1, catalogReads);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(new[] { "completion", "chat", "tools" },
            Payload(result).GetProperty("capabilities").EnumerateArray().Select(value => value.GetString()));
    }

    [Theory]
    [InlineData("""{"model":"unknown","name":""}""", false)]
    [InlineData("""{"model":"","name":"parux-main"}""", true)]
    public void A_zero_value_selector_does_not_make_an_unknown_or_ambiguous_model_available(string body, bool collision)
    {
        var result = OllamaCompatibilityEndpoints.BuildShowResult(body,
            () => collision ? [Model("parux-main"), Model("PARUX-MAIN")] : [Model("parux-main")]);
        Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.True(Payload(result).TryGetProperty("error", out _));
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
    [InlineData("""{"model":"","name":""}""")]
    [InlineData("""{"model":""}""")]
    [InlineData("""{"name":""}""")]
    [InlineData("""{"model":"","model":"parux-main","name":""}""")]
    [InlineData("""{"model":"parux-main","model":"","name":""}""")]
    [InlineData("""{"name":"","name":"parux-main","model":""}""")]
    [InlineData("""{"name":"parux-main","name":"","model":""}""")]
    [InlineData("""{"model":" ","name":"parux-main"}""")]
    [InlineData("""{"model":"parux-main","name":" "}""")]
    [InlineData("""{"model":"parux-main","name":null}""")]
    [InlineData("[]")]
    public void Invalid_selector_never_reads_the_catalog(string invalid)
    {
        IResult result = OllamaCompatibilityEndpoints.BuildShowResult(invalid,
            () => throw new InvalidOperationException("The catalogue is outside invalid selector handling."));
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Theory]
    [InlineData("""{"model":"parux-main","system":"","template":"","verbose":false,"options":{},"all_manifests":false,"runner":""}""")]
    [InlineData("""{"model":"parux-main","system":null,"template":null,"verbose":null,"options":null,"all_manifests":null,"runner":null}""")]
    public void Default_optional_show_fields_preserve_sparse_catalog_metadata(string body)
    {
        IResult result = OllamaCompatibilityEndpoints.BuildShowResult(body, () => [Model("parux-main")]);

        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(Payload(result).GetProperty("model_info").EnumerateObject());
    }

    [Theory]
    [InlineData("""{"model":"parux-main","verbose":true}""", "verbose")]
    [InlineData("""{"model":"parux-main","verbose":"false"}""", "verbose")]
    [InlineData("""{"model":"parux-main","Verbose":true}""", "verbose")]
    [InlineData("""{"model":"parux-main","runner":"fixture-value"}""", "runner")]
    [InlineData("""{"model":"parux-main","all_manifests":true}""", "all_manifests")]
    [InlineData("""{"model":"parux-main","options":{"seed":7}}""", "options")]
    [InlineData("""{"model":"parux-main","options":[]}""", "options")]
    [InlineData("""{"model":"parux-main","system":"fixture-value"}""", "system")]
    [InlineData("""{"model":"parux-main","template":"fixture-value"}""", "template")]
    public void An_unavailable_show_mode_never_claims_catalog_or_runtime_success(string body, string field)
    {
        IResult result = OllamaCompatibilityEndpoints.BuildShowResult(body,
            () => throw new InvalidOperationException("The catalogue is outside unsupported show option handling."));

        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        JsonElement payload = Payload(result);
        Assert.Equal("unsupported Ollama show option: " + field, payload.GetProperty("error").GetString());
        Assert.False(payload.TryGetProperty("model_info", out _));
    }

    [Theory]
    [InlineData("""{"model":"parux-main","verbose":false,"verbo\u0073e":false}""")]
    [InlineData("""{"model":"parux-main","options":null,"options":{}}""")]
    [InlineData("""{"model":"parux-main","options":null,"Options":{}}""")]
    public void Duplicated_show_policy_fields_refuse_the_whole_request(string body)
    {
        IResult result = OllamaCompatibilityEndpoints.BuildShowResult(body,
            () => throw new InvalidOperationException("The catalogue is outside ambiguous show option handling."));

        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("duplicate Ollama show option", Payload(result).GetProperty("error").GetString());
    }

    private static JsonElement Payload(IResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    private static LocalApiServerService.LocalApiModel Model(string id) => new(id, "model", 0, "parux", null);
}
