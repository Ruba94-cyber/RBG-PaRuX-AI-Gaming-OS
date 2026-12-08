using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class NativeDpiAcceptancePolicyTests
{
    [Fact]
    public void Missing_scale_cannot_claim_physical_evidence() =>
        Assert.Null(NativeDpiAcceptance.ParseExpectedDpi(null));

    [Theory]
    [InlineData("100", 96)]
    [InlineData("125", 120)]
    [InlineData("150", 144)]
    public void Each_supported_scale_maps_to_one_exact_dpi(string scale, int dpi) =>
        Assert.Equal((uint?)dpi, NativeDpiAcceptance.ParseExpectedDpi(scale));

    [Theory]
    [InlineData("")]
    [InlineData("100%")]
    [InlineData("125 ")]
    [InlineData("96")]
    [InlineData("144")]
    [InlineData("175")]
    [InlineData("portable")]
    public void Invalid_scale_is_blocked_instead_of_defaulting(string scale) =>
        Assert.Contains("BLOCKED:", Assert.Throws<InvalidOperationException>(
            () => NativeDpiAcceptance.ParseExpectedDpi(scale)).Message, StringComparison.Ordinal);
}
