using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaCatalogueCardReasonTests
{
    [Theory]
    [InlineData(true, false, "PaRuX can run it.")]
    [InlineData(false, false, "Requires explicit model selection.")]
    [InlineData(true, true, "Discovered candidate; verify workflow compatibility.")]
    public void Verified_gguf_dependency_preserves_normal_card_qualification(
        bool automatic, bool discovered, string expected)
    {
        var card = Card(automatic: automatic, discovered: discovered);

        string reason = MediaSelectionEngine.ReasonFor(card, isRecommended: automatic && !discovered,
            unsupportedGguf: false);

        Assert.Contains("Fixture hardware estimate.", reason);
        Assert.EndsWith(expected, reason);
        Assert.DoesNotContain(MediaCheckpointResolution.GgufUnavailableMessage, reason);
        Assert.Equal(automatic && !discovered, reason.StartsWith("Best fit for this PC: ", StringComparison.Ordinal));
    }

    [Fact]
    public void Unverified_gguf_dependency_still_reports_the_dependency_block()
    {
        string reason = MediaSelectionEngine.ReasonFor(Card(discovered: true),
            isRecommended: false, unsupportedGguf: true);

        Assert.EndsWith(MediaCheckpointResolution.GgufUnavailableMessage, reason);
        Assert.Contains("Fixture publisher evidence", reason);
        Assert.DoesNotContain("Discovered candidate; verify workflow compatibility.", reason);
    }

    [Fact]
    public void Verified_gguf_dependency_does_not_make_an_unsupported_family_runnable()
    {
        string reason = MediaSelectionEngine.ReasonFor(Card(supported: false),
            isRecommended: false, unsupportedGguf: false);

        Assert.EndsWith("PaRuX cannot run this family yet: fixture workflow unavailable.", reason);
        Assert.DoesNotContain("PaRuX can run it.", reason);
    }

    private static MediaEvaluatedVariant Card(bool supported = true, bool automatic = true, bool discovered = false)
    {
        var variant = new MediaCatalogueVariant("fixture", "Fixture", "standard", null, "q4_k_m",
            null, null, "fixture.gguf", null, "derived_from_parameters", "MIT", 3, false, false,
            "fixture", [], Discovery: discovered ? new MediaDiscoveryMeta(12, 3, null, "Fixture publisher evidence") : null);
        var family = new MediaCatalogueFamily("fixture", "Fixture", "image.generate",
            supported ? "supported" : "resolver_only", supported ? null : "fixture workflow unavailable",
            null, 1, 0, 0, [variant], AutoSelect: automatic);
        return new MediaEvaluatedVariant(family, variant,
            new MediaFitResult(MediaFitClass.Fits, 1, 1, "Fixture hardware estimate."), false, false, null);
    }
}
