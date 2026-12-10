using PaRuX.Intelligence;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExternalChatTokenUsageTests
{
    private static string Report(string detail) =>
        """{"choices":[],"usage":{"prompt_tokens":24,"completion_tokens":3,"total_tokens":27,"provider_debug":"unused","prompt_tokens_details":"""
        + detail + "}}";

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(24)]
    public void Exact_external_cache_count_survives_the_final_usage_frame(int count)
    {
        var usage = Assert.IsType<ExternalChatTokenUsage>(ExternalChatTokenUsage.ReadFinalReport(
            Report("{\"cached_tokens\":" + count + ",\"provider_debug\":\"do not forward\"}")));
        string wire = usage.ToUsageFrame();
        Assert.DoesNotContain("provider_debug", wire, StringComparison.Ordinal);
        Assert.EndsWith("\n\n", wire, StringComparison.Ordinal);
        var downstream = ChatTokenUsageParser.TryParse(wire[6..]);
        Assert.NotNull(downstream);
        Assert.Equal(24, downstream.PromptTokens);
        Assert.Equal(3, downstream.CompletionTokens);
        Assert.Equal(count, downstream.CachedPromptTokens);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"cached_tokens\":\"7\"}")]
    [InlineData("{\"cached_tokens\":7.5}")]
    [InlineData("{\"cached_tokens\":-1}")]
    [InlineData("{\"cached_tokens\":25}")]
    public void Unusable_cache_detail_never_replaces_independent_exact_counts(string detail)
    {
        var usage = Assert.IsType<ExternalChatTokenUsage>(ExternalChatTokenUsage.ReadFinalReport(Report(detail)));
        string wire = usage.ToUsageFrame();
        Assert.DoesNotContain("prompt_tokens_details", wire, StringComparison.Ordinal);
        var downstream = ChatTokenUsageParser.TryParse(wire[6..]);
        Assert.NotNull(downstream);
        Assert.Equal(24, downstream.PromptTokens);
        Assert.Equal(3, downstream.CompletionTokens);
        Assert.Null(downstream.CachedPromptTokens);
    }

    [Fact]
    public void Duplicated_or_inconsistent_report_cannot_certify_any_usage()
    {
        Assert.Null(ExternalChatTokenUsage.ReadFinalReport(Report("{\"cached_tokens\":7,\"cached_tokens\":8}")));
        Assert.Null(ExternalChatTokenUsage.ReadFinalReport(Report("{\"cached_tokens\":7}")
            .Replace("\"total_tokens\":27", "\"total_tokens\":28", StringComparison.Ordinal)));
    }

    [Fact]
    public void External_stream_wires_only_its_validated_final_report_to_the_bridge()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string server = Path.Combine(root.FullName, "src", "PaRuX.Server");
        string provider = File.ReadAllText(Path.Combine(server, "OpenAiCompatibleProviderService.cs"));
        Assert.Contains("usageSeen ? null : ExternalChatTokenUsage.ReadFinalReport(data)", provider, StringComparison.Ordinal);
        Assert.Contains("ExternalUsage = streamAccountingConsistent ? usage : null", provider, StringComparison.Ordinal);
        string bridge = File.ReadAllText(Path.Combine(server, "LocalInferenceChatBridge.cs"));
        Assert.Contains("if (chunk.ExternalUsage is { } usage)", bridge, StringComparison.Ordinal);
        Assert.Contains("await downstream.WriteAsync(usage.ToUsageFrame(), cancellationToken)", bridge, StringComparison.Ordinal);
    }
}
