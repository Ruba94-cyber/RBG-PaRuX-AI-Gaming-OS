using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExLlamaV3PromptCountTests
{
    private const string Good = """{"apiVersion":2,"id":"abc","type":"prompt_count","promptTokens":41}""";

    [Fact]
    public void Reads_only_canonical_accounting_and_preserves_extension_fields()
    {
        Assert.Equal(41, ExLlamaV3LocalInferenceEngine.ReadRequestedPromptCount(Good, "abc"));
        Assert.Equal(41, ExLlamaV3LocalInferenceEngine.ReadRequestedPromptCount(
            Good.Replace("}", ""","metadata":{"origin":"worker"}}"""), "abc"));
        Assert.Throws<InvalidDataException>(() => ExLlamaV3LocalInferenceEngine.ReadRequestedPromptCount(Good, "ABC"));
    }

    [Theory]
    [InlineData(""","PromptTokens":1""")]
    [InlineData(""","promptTokens":1""")]
    [InlineData(""","Id":"abc" """)]
    [InlineData(""","id":"abc" """)]
    [InlineData(""","Type":"prompt_count" """)]
    [InlineData(""","ApiVersion":2 """)]
    [InlineData(""","error":null""")]
    [InlineData(""","Error":"failed" """)]
    public void Rejects_ambiguous_or_error_bearing_success_fields(string extra)
    {
        Assert.Throws<InvalidDataException>(() => ExLlamaV3LocalInferenceEngine.ReadRequestedPromptCount(
            Good.Insert(Good.Length - 1, extra), "abc"));
    }

    [Theory]
    [InlineData("promptTokens", "PromptTokens")]
    [InlineData("apiVersion", "ApiVersion")]
    [InlineData("prompt_count", "done")]
    [InlineData("41", "\"41\"")]
    [InlineData("41", "41.0")]
    [InlineData("41", "0")]
    [InlineData("41", "-1")]
    [InlineData("41", "2147483648")]
    [InlineData("41", "null")]
    public void Rejects_noncanonical_terminal_or_nonpositive_integer(string from, string to)
    {
        Assert.Throws<InvalidDataException>(() => ExLlamaV3LocalInferenceEngine.ReadRequestedPromptCount(
            Good.Replace(from, to), "abc"));
    }

    [Fact]
    public void Oversize_empty_or_unparseable_line_does_not_certify_an_input_count()
    {
        foreach (string line in new[] { Good + new string(' ', 16 * 1024), "", "{}", "[]", Good[..^1] })
            Assert.Throws<InvalidDataException>(() => ExLlamaV3LocalInferenceEngine.ReadRequestedPromptCount(line, "abc"));
    }

    [Fact]
    public void Owned_worker_error_is_not_an_exact_count()
    {
        const string failure = """{"apiVersion":2,"id":"abc","type":"error","error":"Offline fixture refused"}""";
        Assert.Equal("Offline fixture refused", Assert.Throws<InvalidOperationException>(
            () => ExLlamaV3LocalInferenceEngine.ReadRequestedPromptCount(failure, "abc")).Message);
        Assert.Throws<InvalidDataException>(() => ExLlamaV3LocalInferenceEngine.ReadRequestedPromptCount(failure, "other"));
    }
}
