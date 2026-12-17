using System.Numerics;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableBoreDiagonalEvidenceTests
{
    [Theory]
    [InlineData(45)]
    [InlineData(-45)]
    public void Equivalent_volume_and_cardinal_clearance_do_not_disguise_an_oblique_elliptical_bore(double turn)
    {
        const double diameter = 8, thickness = 5;
        var plate = new PrintablePart("add", "box", 3, -4, 0, 27, 21, thickness);
        Vector2 at = new(1, -6);
        var cutter = new PrintablePart("cut", "cylinder_z", at.X, at.Y, -1,
            diameter, diameter, thickness + 2);
        var before = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build([plate]).Mesh);
        var circular = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build([plate, cutter]).Mesh);
        var oblique = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build([plate,
            cutter with { Width = 9.6, Depth = 6.96, Rz = turn }]).Mesh);

        double expected = Math.PI * 4 * 4 * thickness;
        Assert.InRange(before.VolumeMm3 - oblique.VolumeMm3, expected * 0.95, expected * 1.15);
        Assert.Equal(circular.WorldCenter, oblique.WorldCenter);
        Assert.Equal((circular.WidthMm, circular.DepthMm, circular.HeightMm),
            (oblique.WidthMm, oblique.DepthMm, oblique.HeightMm));
        Assert.True(PrintableBoreEvidence.Confirms(before, circular, at, diameter, thickness, default));
        Assert.False(PrintableBoreEvidence.Confirms(before, oblique, at, diameter, thickness, default));
    }
}
