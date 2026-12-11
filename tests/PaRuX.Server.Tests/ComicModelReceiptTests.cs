using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicModelReceiptTests
{
    [Theory]
    [InlineData("fixture.Q4_K_M.gguf", true)]
    [InlineData("Modèle-test.GGUF", true)]
    [InlineData(null, false)]
    [InlineData("weights.safetensors", false)]
    [InlineData("directory/test.gguf", false)]
    [InlineData("directory\\test.gguf", false)]
    [InlineData("D:test.gguf", false)]
    [InlineData("bad\nname.gguf", false)]
    [InlineData("bad\u2028name.gguf", false)]
    [InlineData("bad\u202Ename.gguf", false)]
    [InlineData(" bad.gguf", false)]
    public void Only_safe_model_basenames_are_displayed(string? name, bool expected) =>
        Assert.Equal(expected, ComicStoryResponse.IsDisplayModelFile(name));

    [Fact]
    public void A_legacy_response_has_no_implied_model_identity()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = JsonSerializer.Deserialize<ComicStoryResponse>("""{"requestId":"fixture","reply":"Text."}""", web);
        Assert.NotNull(old);
        Assert.Null(old.ModelFile);
        Assert.DoesNotContain("modelFile", JsonSerializer.Serialize(old, web));
        var exact = old with { ModelFile = "fixture.gguf" };
        Assert.Equal("fixture.gguf", JsonSerializer.Deserialize<ComicStoryResponse>(
            JsonSerializer.Serialize(exact, web), web)?.ModelFile);
    }
}
