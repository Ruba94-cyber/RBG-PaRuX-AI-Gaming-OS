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

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void One_loader_observation_covers_recommendation_and_all_capability_cards(
        bool firstAvailable, bool isGguf)
    {
        string file = isGguf ? "fixture.gguf" : "fixture.safetensors";
        var variant = new MediaCatalogueVariant("fixture", "Fixture", "standard", null, "q4_k_m",
            "fixture/project", file, file, 700_000_000L, "exact_listing", "MIT", 3, true, false,
            "fixture", [], new string('a', 40));
        var family = new MediaCatalogueFamily("fixture", "Fixture", "image.generate",
            "supported", null, null, 1, 0, 0, [variant]);
        var catalogue = new MediaCatalogue(1,
            [new("image.generate", "Image", new(1, 1, 0)), new("image.edit", "Edit", new(1, 1, 0))],
            [family, family with { Id = "fixture-edit", Capability = "image.edit" }]);
        int observations = 0;
        var view = MediaCatalogueView.Build(catalogue, new(16L << 30, 32L << 30), "fixture", "standard",
            new HashSet<string> { file }, _ => null,
            ggufLoaderVerified: () => ++observations == 1 ? firstAvailable : !firstAvailable);

        bool available = firstAvailable || !isGguf;
        Assert.Equal(isGguf ? 1 : 0, observations);
        Assert.Equal(2, view.Capabilities.Count);
        foreach (var cap in view.Capabilities)
        {
            var card = Assert.Single(cap.Entries);
            Assert.Equal(available ? "supported" : "unsupported", card.Support);
            Assert.Equal(available, card.IsRecommended);
            Assert.Equal(available, card.UsedAutomatically);
            Assert.Equal(available, card.Downloadable);
            Assert.Equal(available ? file : null, cap.AutomaticFile);
            Assert.Equal(!available, card.Reason.Contains(MediaCheckpointResolution.GgufUnavailableMessage,
                StringComparison.Ordinal));
        }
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
