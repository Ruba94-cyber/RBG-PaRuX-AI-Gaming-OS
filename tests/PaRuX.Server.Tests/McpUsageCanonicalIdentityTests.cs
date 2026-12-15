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
        scope.Observe(Read("""{"vendorId":"another","MCPTrace":{},"choices":[{"delta":{"content":"shown"}}]}"""));
        scope.Observe(Read("""{"choices":[{"delta":{},"finish_reason":"stop","x_Finish_Reason":"annotation"}]}"""));
        scope.Observe(Read("""{"usage":{"prompt_tokens":5,"completion_tokens":2},"UsageUnit":"tokens"}"""));
        Assert.True(scope.CanPublish);
    }
}
