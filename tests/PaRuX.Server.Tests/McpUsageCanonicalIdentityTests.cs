using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class McpUsageCanonicalIdentityTests
{
    private static McpUsageIdentityFence.Observation Read(string frame) =>
        McpUsageIdentityFence.ReadFrame(JsonNode.Parse(frame)!.AsObject());

    [Theory]
    [InlineData("""{"id":"turn-1","Id":"turn-other","usage":{}}""")]
    [InlineData("""{"Id":"turn-other"}""")]
    [InlineData("""{"id":"turn-1","choices":[],"Choices":[{"index":1}],"usage":{}}""")]
    [InlineData("""{"Choices":[{"index":1}]}""")]
    [InlineData("""{"id":"turn-1","Usage":{"prompt_tokens":50}}""")]
    [InlineData("""{"id":"turn-1","Timings":{"prompt_n":50}}""")]
    [InlineData("""{"id":"turn-1","choices":[{"index":0,"Index":1,"delta":{"content":"shown"}}]}""")]
    [InlineData("""{"id":"turn-1","choices":[{"Index":1,"delta":{"content":"shown"}}]}""")]
    [InlineData("""{"id":"turn-1","choices":[{"delta":{"content":"shown"},"Delta":{"content":"other"}}]}""")]
    [InlineData("""{"id":"turn-1","choices":[{"delta":{"content":"shown"},"Finish_Reason":"stop"}]}""")]
    [InlineData("""{"id":"turn-1","usage":{"prompt_tokens":5,"Prompt_Tokens":40}}""")]
    [InlineData("""{"id":"turn-1","usage":{"completion_tokens":2,"Completion_Tokens":8}}""")]
    [InlineData("""{"id":"turn-1","usage":{"Total_Tokens":40}}""")]
    [InlineData("""{"id":"turn-1","timings":{"cache_n":0,"Cache_N":40}}""")]
    [InlineData("""{"id":"turn-1","timings":{"prompt_n":5,"Prompt_N":40}}""")]
    [InlineData("""{"id":"turn-1","timings":{"Predicted_N":40}}""")]
    [InlineData("""{"id":"turn-1","timings":{"predicted_per_second":4,"Predicted_Per_Second":8}}""")]
    [InlineData("""{"id":"turn-1","timings":{"Prompt_Per_Second":8}}""")]
    [InlineData("""{"id":"turn-1","choices":[{"delta":{"content":"shown","Content":"other"}}]}""")]
    [InlineData("""{"id":"turn-1","choices":[{"delta":{"Reasoning_Content":"other"}}]}""")]
    [InlineData("""{"id":"turn-1","choices":[{"delta":{"Tool_Calls":[]}}]}""")]
    public void Ambiguous_wire_fields_cannot_certify_any_later_round_counts(string ambiguous)
    {
        var scope = new McpUsageIdentityFence();
        scope.Observe(Read("""{"id":"turn-1","choices":[{"delta":{"content":"shown"}}]}"""));
        Assert.True(scope.CanPublish);
        var malformed = Read(ambiguous);
        Assert.True(malformed.Invalid);
        scope.Observe(malformed);
        scope.Observe(Read("""{"id":"turn-1","choices":[],"usage":{"prompt_tokens":5,"completion_tokens":2}}"""));
        Assert.False(scope.CanPublish);
    }

    [Fact]
    public void Ordinary_extensions_and_omitted_legacy_fields_do_not_block_canonical_evidence()
    {
        var scope = new McpUsageIdentityFence();
        scope.Observe(Read("""{"vendorId":"another","MCPTrace":{},"choices":[{"delta":{"content":"shown","X_Content":"extension"}}]}"""));
        scope.Observe(Read("""{"choices":[{"delta":{},"finish_reason":"stop","x_Finish_Reason":"annotation"}]}"""));
        scope.Observe(Read("""{"usage":{"prompt_tokens":5,"completion_tokens":2,"X_Total_Tokens":999},"timings":{"X_Prompt_N":0},"UsageUnit":"tokens"}"""));
        Assert.True(scope.CanPublish);
    }
}
