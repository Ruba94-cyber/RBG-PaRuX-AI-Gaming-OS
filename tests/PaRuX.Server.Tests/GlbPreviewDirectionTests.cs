using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbPreviewDirectionTests
{
    [Theory]
    [InlineData(0, null)]
    [InlineData(1, PrintableStlViewport.AxisView.Top)]
    [InlineData(2, PrintableStlViewport.AxisView.Front)]
    [InlineData(3, PrintableStlViewport.AxisView.Side)]
    [InlineData(4, PrintableStlViewport.AxisView.Bottom)]
    [InlineData(5, PrintableStlViewport.AxisView.Rear)]
    [InlineData(6, PrintableStlViewport.AxisView.OppositeSide)]
    public void The_camera_selection_is_an_exact_axis_or_free_orbit(int position, object? expected)
    {
        Assert.True(LocalGlbPreviewDirection.TryRead(position, () => true, out var axis));
        Assert.Equal(expected, axis);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(7)]
    [InlineData(int.MaxValue)]
    public void Unknown_camera_selection_cannot_turn_into_free_orbit(int position)
    {
        Assert.False(LocalGlbPreviewDirection.TryRead(position, () => true, out var axis));
        Assert.Null(axis);
    }

    [Fact]
    public void A_retired_preview_visit_does_not_read_even_a_valid_reverse_axis()
    {
        bool owns = true;
        bool Current() => owns;
        Assert.True(LocalGlbPreviewDirection.TryRead(4, Current, out var axis));
        Assert.Equal(PrintableStlViewport.AxisView.Bottom, axis);
        owns = false;
        Assert.False(LocalGlbPreviewDirection.TryRead(4, Current, out axis));
        Assert.Null(axis);
        Assert.False(LocalGlbPreviewDirection.IsCurrent(Current));
        Assert.True(LocalGlbPreviewDirection.TryRead(6, null, out axis)); // Ownerless Settings preview is unchanged.
        Assert.Equal(PrintableStlViewport.AxisView.OppositeSide, axis);
    }
}
