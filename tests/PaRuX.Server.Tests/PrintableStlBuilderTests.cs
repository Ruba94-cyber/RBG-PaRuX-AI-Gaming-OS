using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlBuilderTests
{
    private static PrintablePart Add(double x, double y, double z, double w, double d, double h, string shape = "box") =>
        new("add", shape, x, y, z, w, d, h);

    private static PrintablePart Cut(double x, double y, double z, double w, double d, double h, string shape = "box") =>
        new("cut", shape, x, y, z, w, d, h);

    /// <summary>Every edge of a closed surface is used once in each direction.</summary>
    private static void AssertWatertight(byte[] stl)
    {
        int count = BitConverter.ToInt32(stl, 80);
        Assert.Equal(84 + count * 50, stl.Length);
        var edges = new Dictionary<(string, string), int>();
        for (int t = 0; t < count; t++)
        {
            int at = 84 + t * 50 + 12;
            var v = Enumerable.Range(0, 3).Select(n => Convert.ToHexString(stl, at + n * 12, 12)).ToArray();
            for (int e = 0; e < 3; e++)
            {
                var edge = (v[e], v[(e + 1) % 3]);
                edges[edge] = edges.GetValueOrDefault(edge) + 1;
            }
        }
        Assert.All(edges, edge =>
        {
            Assert.Equal(1, edge.Value);
            Assert.True(edges.ContainsKey((edge.Key.Item2, edge.Key.Item1)), "open edge");
        });
    }

    [Fact]
    public void A_cup_is_one_closed_solid_with_the_expected_size_and_volume()
    {
        var (mesh, problem) = PrintableStlBuilder.Build(
            [Add(0, 0, 0, 40, 40, 50, "cylinder_z"), Cut(0, 0, 3, 34, 34, 60, "cylinder_z")]);

        Assert.Null(problem);
        Assert.InRange(mesh!.WidthMm, 39, 41);
        Assert.InRange(mesh.HeightMm, 49, 51);
        double expected = (Math.PI * 20 * 20 * 50 - Math.PI * 17 * 17 * 47) / 1000;
        Assert.InRange(mesh.VolumeCm3, expected * 0.95, expected * 1.05);
        Assert.False(mesh.NeedsSupports);
        AssertWatertight(mesh.Stl);
    }

    [Fact]
    public void Turned_and_rounded_parts_still_close_and_anything_under_the_bed_is_trimmed()
    {
        var (mesh, problem) = PrintableStlBuilder.Build(
        [
            Add(0, 0, 0, 60, 40, 6, "rounded_box"),
            new PrintablePart("add", "box", 0, 8, -2, 60, 6, 50, Rx: -20),
            Add(0, -16, 3, 60, 6, 8, "cylinder_x"),
            Add(20, 10, 0, 10, 10, 10, "sphere")
        ]);

        Assert.Null(problem);
        Assert.InRange(mesh!.HeightMm, 40, 52);
        AssertWatertight(mesh.Stl);
    }

    [Fact]
    public void A_roof_over_empty_space_is_reported_as_needing_supports()
    {
        var (mesh, _) = PrintableStlBuilder.Build([Add(0, 0, 0, 10, 20, 30), Add(20, 0, 26, 50, 20, 4)]);

        Assert.True(mesh!.NeedsSupports);
    }

    [Fact]
    public void A_pair_laid_side_by_side_is_refused_with_its_size_and_the_fix()
    {
        // A bookend pair placed side by side: 240 mm wide.
        var (mesh, problem) = PrintableStlBuilder.Build([Add(-70, 0, 0, 100, 50, 150), Add(70, 0, 0, 100, 50, 150)]);

        Assert.Null(mesh);
        Assert.Contains("240 x 50 x 150 mm", problem, StringComparison.Ordinal);
        Assert.Contains("design only one piece", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_large_thin_walled_box_still_meshes()
    {
        var (mesh, problem) = PrintableStlBuilder.Build([Add(0, 0, 0, 190, 190, 150), Cut(0, 0, 3, 184, 184, 160)]);

        Assert.Null(problem);
        Assert.InRange(mesh!.WidthMm, 189, 191);
        AssertWatertight(mesh.Stl);
    }

    [Theory]
    [InlineData("pieces")]
    [InlineData("nothing")]
    [InlineData("large")]
    [InlineData("range")]
    public void Parts_that_do_not_make_one_printable_object_give_a_reason_and_no_file(string kind)
    {
        PrintablePart[] parts = kind switch
        {
            "pieces" => [Add(0, 0, 0, 10, 10, 10), Add(40, 0, 0, 10, 10, 10)],
            "nothing" => [Add(0, 0, 0, 10, 10, 10), Cut(0, 0, -5, 30, 30, 30)],
            "large" => [Add(0, 0, 0, 400, 10, 10)],
            _ => [Add(0, 0, 0, double.NaN, 10, 10)]
        };

        var (mesh, problem) = PrintableStlBuilder.Build(parts);

        Assert.Null(mesh);
        Assert.False(string.IsNullOrWhiteSpace(problem));
    }
}
