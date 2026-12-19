using System.Buffers.Binary;
using System.Linq;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableEmittedSizeLimitTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void The_final_emitted_stl_must_fit_on_all_three_axes(int longAxis)
    {
        double[] dimensions = [11, 12, 8];
        dimensions[longAxis] = 199.75;
        var validPart = new PrintablePart("add", "box", 0, 0, 0,
            dimensions[0], dimensions[1], dimensions[2]);
        var (valid, issue) = PrintableStlBuilder.Build([validPart]);
        Assert.Null(issue);
        Assert.NotNull(valid);
        int faces = BinaryPrimitives.ReadInt32LittleEndian(valid.Stl.AsSpan(80, 4));
        var emitted = Enumerable.Range(0, faces).SelectMany(face => Enumerable.Range(0, 3).Select(vertex =>
            BinaryPrimitives.ReadSingleLittleEndian(valid.Stl.AsSpan(
                84 + 50 * face + 12 * (vertex + 1) + 4 * longAxis, 4)))).ToArray();
        Assert.InRange((double)emitted.Max() - emitted.Min(), 199.5, PrintableStlBuilder.MaximumSizeMm);

        // These dimensions are inside the mesher's preliminary one millimetre cushion.
        dimensions[longAxis] = 200.6;
        var oversizePart = validPart with
        {
            Width = dimensions[0], Depth = dimensions[1], Height = dimensions[2]
        };
        var (oversize, refusal) = PrintableStlBuilder.Build([oversizePart]);
        Assert.Null(oversize);
        Assert.Equal("the final mesh exceeds 200 mm on one or more axes", refusal);
    }

    [Fact]
    public void A_height_only_revision_retains_its_specific_limit_refusal()
    {
        var stock = new PrintablePart("add", "box", 0, 0, 0, 11, 12, 106);
        var (mesh, refusal) = PrintableStlBuilder.Build([stock], heightScale: 2);
        Assert.Null(mesh);
        Assert.Equal("the revised object would be taller than 200 mm", refusal);
    }
}
