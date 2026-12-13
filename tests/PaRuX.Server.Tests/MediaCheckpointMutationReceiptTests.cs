using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaCheckpointMutationReceiptTests
{
    private const string Pick = "fixture.safetensors";

    [Theory]
    [InlineData("exact", "current selection")]
    [InlineData("case-compatible", "current selection")]
    [InlineData("shadowed", "determined by capability routing")]
    [InlineData("refused", "cannot start a job")]
    [InlineData("wrong-type", "was not confirmed")]
    [InlineData("wrong-pin", "was not confirmed")]
    [InlineData("unexplained-file", "was not confirmed")]
    [InlineData("sparse", "was not confirmed")]
    [InlineData("unknown-mode", "was not confirmed")]
    public void Pin_confirmation_never_assumes_the_replied_model_is_active(string scenario, string expected)
    {
        var row = new MediaCheckpointStatus { Type = "image", Template = "fixture.json",
            CurrentFile = Pick, PinnedFile = Pick, IsCheckpointPinned = true };
        switch (scenario)
        {
            case "case-compatible": row.PinnedFile = "FIXTURE.SAFETENSORS"; break;
            case "shadowed": row.RoutingMode = "Force"; row.RoutingUsesOverride = true; row.CurrentFile = "other.safetensors"; break;
            case "refused": row.RoutingMode = "Force"; row.RoutingRefusalCode = "blocked"; break;
            case "wrong-type": row.Type = "video"; break;
            case "wrong-pin": row.PinnedFile = "other.safetensors"; break;
            case "unexplained-file": row.CurrentFile = "other.safetensors"; break;
            case "sparse": row.Template = ""; break;
            case "unknown-mode": row.RoutingMode = "unrecognized"; break;
        }
        Assert.Contains(expected, MediaSelectionPresenter.DescribeMutation("image", Pick, "Fixture", row, italian: false));
    }

    [Theory]
    [InlineData("Automatic", false, false, "Automatic selection is restored")]
    [InlineData("Automatic", true, false, "Automatic selection is restored")]
    [InlineData("Force", true, false, "rule was not changed")]
    [InlineData("Prefer", false, false, "rule was not changed")]
    [InlineData("Force", false, true, "cannot start a job")]
    public void Clearing_a_pin_does_not_claim_to_change_capability_routing(string mode, bool usesOverride, bool refuses, string expected)
    {
        var row = new MediaCheckpointStatus { Type = "image", Template = "fixture.json", RoutingMode = mode,
            RoutingUsesOverride = usesOverride, RoutingRefusalCode = refuses ? "blocked" : null };
        Assert.Contains(expected, MediaSelectionPresenter.DescribeMutation("image", null, "", row, italian: false));
        row.PinnedFile = Pick;
        Assert.Contains("was not confirmed", MediaSelectionPresenter.DescribeMutation("image", null, "", row, italian: false));
    }

    [Fact]
    public void Italian_pin_confirmation_reports_shadowing_without_a_model_launch_claim()
    {
        var row = new MediaCheckpointStatus { Type = "image", Template = "fixture.json",
            PinnedFile = Pick, IsCheckpointPinned = true, RoutingMode = "Force", RoutingUsesOverride = true };
        Assert.Contains("è stato fissato. Il modello attivo è ancora determinato",
            MediaSelectionPresenter.DescribeMutation("image", Pick, "Fixture", row, italian: true));
    }
}
