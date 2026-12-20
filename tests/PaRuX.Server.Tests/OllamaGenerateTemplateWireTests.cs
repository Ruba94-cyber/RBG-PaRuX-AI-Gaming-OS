using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaGenerateTemplateWireTests
{
    [Theory]
    [InlineData("""{"model":"local-model","prompt":"fixture prompt","suffix":"","system":"","template":"","options":null}""")]
    [InlineData("""{"model":"local-model","prompt":"fixture prompt","template":null}""")]
    public void Omitted_template_and_inert_go_client_template_have_the_same_translation(string body)
    {
        const string omitted = """{"model":"local-model","prompt":"fixture prompt"}""";
        Assert.Equal(
            OllamaCompatibilityEndpoints.ToOpenAiRequest(omitted, "local-model", generate: true),
            OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate: true));
    }

    [Theory]
    [InlineData("\"\"", false)]
    [InlineData("\" \"", true)]
    [InlineData("\"custom\"", true)]
    [InlineData("false", true)]
    [InlineData("{}", true)]
    public void Template_does_not_add_prompt_override_or_chat_authority(string template, bool generate)
    {
        string body = generate
            ? $$"""{"prompt":"fixture","template":{{template}}}"""
            : $$"""{"messages":[{"role":"user","content":"fixture"}],"template":{{template}}}""";
        var error = Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(
            () => OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Contains("template", error.Message, StringComparison.Ordinal);
    }
}
