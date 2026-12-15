using System.Reflection;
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

    [Theory]
    [InlineData(0, 2, 2)]
    [InlineData(1, 0, 0)]
    [InlineData(1, 2, 0)]
    [InlineData(1, 2, 3)]
    public void Unknown_or_unstable_observation_does_not_establish_a_cell(int window, int before, int after)
    {
        var cell = NewCell();
        Assert.False(Observe(cell, window, before, after));
        Assert.True(Observe(cell, 4, 5, 5));
        Assert.True(Observe(cell, 4, 5, 5));
    }

    [Fact]
    public void Same_dpi_does_not_make_another_monitor_or_replacement_window_the_same_cell()
    {
        var cell = NewCell();
        Assert.True(Observe(cell, 1, 2, 2));
        Assert.False(Observe(cell, 3, 2, 2));
        Assert.False(Observe(cell, 1, 4, 4));
        Assert.False(Observe(cell, 1, 2, 4));
        Assert.True(Observe(cell, 1, 2, 2));

        // A different theory row can explicitly establish its own baseline.
        Assert.True(Observe(NewCell(), 3, 4, 4));
    }
    // Keep the same fixtures runnable against source before the cell policy was introduced.
    private static object NewCell()
    {
        Type? type = typeof(NativeDpiAcceptance).GetNestedType("Cell", BindingFlags.NonPublic);
        Assert.NotNull(type);
        return Activator.CreateInstance(type, nonPublic: true)!;
    }

    private static bool Observe(object cell, nint window, nint before, nint after)
    {
        MethodInfo? observe = cell.GetType().GetMethod("TryObserve", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(observe);
        return (bool)observe.Invoke(cell, [window, before, after])!;
    }
}
