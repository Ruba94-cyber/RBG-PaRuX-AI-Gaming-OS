using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaJobModelSelectionTests
{
    [Theory]
    [InlineData("../model")]
    [InlineData("C:\\model.safetensors")]
    [InlineData("models/model.safetensors")]
    [InlineData("https://example.test/model")]
    [InlineData(" a")]
    [InlineData("a..b")]
    [InlineData("a_b")]
    [InlineData("A")]
    public void Client_cannot_submit_a_path_or_unrecognized_identifier_syntax(string id)
    {
        Assert.Throws<InvalidDataException>(() => MediaJobModelSelection.Normalize(id));
    }

    [Fact]
    public void Catalogue_ids_use_the_same_syntax_as_the_request_and_empty_keeps_pc_routing()
    {
        Assert.Null(MediaJobModelSelection.Normalize(null));
        Assert.Null(MediaJobModelSelection.Normalize(""));
        foreach (var variant in MediaCatalogue.Shipped.Families.SelectMany(f => f.Variants))
            Assert.Equal(variant.Id, MediaJobModelSelection.Normalize(variant.Id));
        Assert.Throws<InvalidDataException>(() => MediaJobModelSelection.Normalize(new string('a', 61)));
        Assert.Throws<InvalidDataException>(() => MediaJobModelSelection.Capability("custom"));
    }

    [Theory]
    [InlineData("automatic", "Standard", true)]
    [InlineData("prefer", "Standard", true)]
    [InlineData("automatic", "Automatic", true)]
    [InlineData("force", "Standard", false)]
    [InlineData("force", "Automatic", false)]
    [InlineData("automatic", "Uncensored", false)]
    [InlineData("invalid", "Standard", false)]
    public void Per_job_choice_respects_owner_policy(string mode, string lane, bool allowed)
    {
        Assert.Equal(allowed, MediaJobModelSelection.AllowsExplicit(new CapabilityModeOverride { Mode = mode }, lane));
    }

    [Fact]
    public void Eligibility_refuses_missing_wrong_family_missing_companions_old_runtime_and_known_unfit_models()
    {
        var family = MediaCatalogue.Shipped.Families.Single(f => f.Id == "z-image");
        var variant = family.Variants.First(v => v.Lane == "standard" && v.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase));
        var good = new MediaRoutingFileFacts(family.RegistryFamily, family.DisplayName, true, Array.Empty<string>(), 1000);
        var big = new MediaHardware(128L << 30, 128L << 30);
        MediaRoutingFacts Facts(MediaRoutingFileFacts file, bool installed = true, long? budget = null) =>
            new(installed ? new[] { variant.FileName } : Array.Empty<string>(), _ => file, budget);
        bool Eligible(MediaRoutingFacts facts, MediaHardware? hw = null) =>
            MediaJobModelSelection.EligibleVariant(family, variant, facts, hw ?? big, family.Capability);

        Assert.True(Eligible(Facts(good)));
        Assert.False(Eligible(Facts(good, installed: false)));
        Assert.False(Eligible(Facts(good with { FamilyAllowed = false })));
        Assert.False(Eligible(Facts(good with { FamilyId = "other" })));
        Assert.False(Eligible(Facts(good with { MissingCompanions = new[] { "missing" } })));
        Assert.False(Eligible(Facts(good with { RuntimeTooOld = true })));
        Assert.False(Eligible(Facts(good, budget: 999)));
        Assert.False(Eligible(Facts(good), new MediaHardware(1L << 30, 8L << 30)));
        Assert.False(MediaJobModelSelection.EligibleVariant(family, variant with { Lane = "uncensored" }, Facts(good), big, family.Capability));
        Assert.False(MediaJobModelSelection.EligibleVariant(family, variant, Facts(good), big, ModelCapabilityIds.VideoGenerate));
    }

    [Fact]
    public void Projection_is_read_only_for_paired_devices_and_not_a_browser_or_corporate_viewer_privilege()
    {
        const string route = "/api/v2/mobile/media-models";
        Assert.True(PairedDeviceEndpointPolicy.IsAllowed("GET", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("PUT", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("DELETE", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", route + "/extra"));
        Assert.False(WebSessionEndpointPolicy.IsAllowed("GET", route));
        Assert.False(PrincipalRoleStore.AllowsCorporate(PrincipalRoles.Viewer, "GET", route));
        Assert.False(PrincipalRoleStore.Allows(PrincipalRoles.Blocked, "GET", route));
    }
}
