using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatUnverifiedReplyRouteTests
{
    private const string Preliminary = """
        {"parux_event":"model_routed","provider":"local","locality":"local","selectedModel":"earlier.gguf",
        "mode":"auto","autoProfile":"balanced","selectedIntelligence":0.88,"tokensPerSecond":999,
        "reason":"previous plan"}
        """;

    [Theory]
    [InlineData(false, "Provider and model unverified")]
    [InlineData(true, "Provider e modello non verificati")]
    public void Conflicting_completed_metadata_never_confirms_either_responder(bool italian, string heading)
    {
        var route = Assert.IsType<ChatModelRouteInfo>(ChatModelRouteInfo.UnverifiedSettledReplyRoute(
            ChatModelRouteInfo.TryParse(Preliminary), "remote", "unverified-model", streaming: false));
        var simple = AnsweringModelLabelFormatter.Format(route, italian);
        Assert.False(simple.HasRoute);
        Assert.Equal(heading, simple.BadgeText);
        var detailed = Assert.Single(ChatModelRouteExplanationBuilder.Build(route, italian));
        Assert.Equal(heading, detailed.Label);
        foreach (string text in new[] { simple.TooltipText, detailed.Value })
        {
            Assert.DoesNotContain("earlier", text);
            Assert.DoesNotContain("unverified-model", text);
            Assert.DoesNotContain("999", text);
            Assert.DoesNotContain("fallback", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("remote", "namespace/model", false, false)]
    [InlineData("remote", "other/model", false, true)]
    [InlineData("remote", "other", false, true)]
    [InlineData("remote", null, false, true)]
    [InlineData("remote", "other", true, false)]
    [InlineData("local", "other", false, false)]
    [InlineData(null, "other", false, false)]
    public void Only_unconfirmed_remote_reply_metadata_displaces_the_preliminary_route(
        string? locality, string? model, bool streaming, bool expectUnverified)
    {
        const string announced = """
            {"parux_event":"model_routed","locality":"remote","mode":"external","selectedModel":"namespace/model"}
            """;
        var route = ChatModelRouteInfo.UnverifiedSettledReplyRoute(
            ChatModelRouteInfo.TryParse(announced), locality, model, streaming);
        Assert.Equal(expectUnverified, route is { IsUnverifiedReplyRoute: true });
    }

    [Fact]
    public void Older_remote_reply_without_a_route_gains_no_provider_model_or_speed_claim()
    {
        var route = ChatModelRouteInfo.UnverifiedSettledReplyRoute(null, "remote", "old-model", streaming: false);
        var info = AnsweringModelLabelFormatter.Format(route, false);
        Assert.False(info.HasRoute);
        Assert.Contains("unverified", info.BadgeText);
        Assert.DoesNotContain("old-model", info.TooltipText);
    }
}
