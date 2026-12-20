using System.Buffers.Binary;
using System.Numerics;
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
    [Fact]
    public void A_cut_that_erases_a_small_added_feature_cannot_leave_a_successful_base_mesh()
    {
        PrintablePart plate = Add(0, 0, 0, 20, 20, 6);
        PrintablePart locator = Add(0, 0, 5.95, 0.5, 0.5, 0.5);
        var retained = PrintableStlBuilder.Build([plate, locator]);
        Assert.Null(retained.Problem);
        Assert.NotNull(retained.Mesh);
        AssertWatertight(retained.Mesh.Stl);
        Assert.True(retained.Mesh.HeightMm > 6);

        var erased = PrintableStlBuilder.Build([plate, locator, Cut(0, 0, 5.94, 0.6, 0.6, 0.6)]);
        Assert.Null(erased.Mesh);
        Assert.Contains("cuts remove almost all of added shape number 2", erased.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_clip_base_rejects_an_unsampled_locating_ridge_but_keeps_a_resolved_ridge()
    {
        // A 170 mm base samples at 1 mm; the thin ridge lies between the
        // X sample planes but still overlaps the base and projects above it.
        PrintablePart plate = Add(0, 0, 0, 170, 15, 4);
        var thin = PrintableStlBuilder.Build([plate, Add(0.863, 0, 3.8, 0.5, 3, 2.2)]);
        Assert.Null(thin.Mesh);
        Assert.Contains("added shape number 2", thin.Problem, StringComparison.Ordinal);

        var thick = PrintableStlBuilder.Build([plate, Add(0.863, 0, 3.8, 2.0, 3, 2.2)]);
        Assert.Null(thick.Problem);
        Assert.NotNull(thick.Mesh);
        Assert.InRange(thick.Mesh.HeightMm, 5.7, 6.3);
        AssertWatertight(thick.Mesh.Stl);
    }

    [Fact]
    public void Open_cable_clip_leaves_an_eight_millimetre_channel_and_a_flat_mounting_base()
    {
        var (mesh, problem) = PrintableStlBuilder.Build(
        [
            Add(0, 0, 0, 30, 12, 3),
            Add(0, 0, 0, 18, 18, 10, "cylinder_z"),
            Cut(0, 0, -1, 8, 8, 12, "cylinder_z"),
            Cut(0, 6, -1, 5, 10, 12)
        ]);

        Assert.Null(problem);
        Assert.NotNull(mesh);
        Assert.InRange(mesh.WidthMm, 29.5, 30.5);
        Assert.InRange(mesh.DepthMm, 17.5, 18.5);
        Assert.InRange(mesh.HeightMm, 9.5, 10.5);
        AssertWatertight(mesh.Stl);
        // Points lie clear of sampled surfaces and the cylindrical channel remains open to the outside.
        Assert.False(ContainsMaterial(mesh.Stl, new Vector3(3.1f, 0.13f, 5.37f)));
        Assert.False(ContainsMaterial(mesh.Stl, new Vector3(0.27f, 6.17f, 5.37f)));
        Assert.True(ContainsMaterial(mesh.Stl, new Vector3(5.1f, 0.13f, 5.37f)));
        Assert.True(ContainsMaterial(mesh.Stl, new Vector3(12.1f, 1.13f, 0.47f)));
        Assert.False(ContainsMaterial(mesh.Stl, new Vector3(12.1f, 1.13f, -0.47f)));
    }

    [Fact]
    public void Phone_stand_has_a_rearward_lean_lip_an_open_seat_and_a_flat_base()
    {
        var (mesh, problem) = PrintableStlBuilder.Build(
        [
            Add(0, 0, 0, 72, 76, 5),
            new PrintablePart("add", "box", 0, 9, 3, 60, 6, 70, Rx: -17),
            Add(0, -25, 0, 58, 6, 12)
        ]);

        Assert.Null(problem);
        Assert.NotNull(mesh);
        Assert.InRange(mesh.WidthMm, 71.5, 72.5);
        Assert.InRange(mesh.DepthMm, 75.5, 76.5);
        Assert.InRange(mesh.HeightMm, 71, 74);
        AssertWatertight(mesh.Stl);
        Assert.True(ContainsMaterial(mesh.Stl, new Vector3(0.37f, -25.23f, 9.31f)));
        Assert.False(ContainsMaterial(mesh.Stl, new Vector3(0.37f, -13.27f, 9.31f)));
        Assert.True(ContainsMaterial(mesh.Stl, new Vector3(0.37f, 3.19f, 18.42f)));
        Assert.True(ContainsMaterial(mesh.Stl, new Vector3(0.37f, 17.41f, 65.31f)));
        Assert.False(ContainsMaterial(mesh.Stl, new Vector3(0.37f, 3.19f, 65.31f)));
        Assert.True(ContainsMaterial(mesh.Stl, new Vector3(30.37f, -27.13f, 0.49f)));
        Assert.False(ContainsMaterial(mesh.Stl, new Vector3(30.37f, -27.13f, -0.49f)));
    }

    [Fact]
    public void Closed_edge_incidence_is_not_enough_when_two_shells_share_only_one_point()
    {
        Vector3[] vertices = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ,
            Vector3.Zero, -Vector3.UnitX, -Vector3.UnitY, -Vector3.UnitZ];
        (int, int, int)[] closed = [(0, 2, 1), (0, 1, 3), (1, 2, 3), (2, 0, 3)];
        Assert.Null(PrintableStlTopology.Validate(vertices, closed, Vector3.Zero, default));
        Assert.Contains("non-manifold vertex", PrintableStlTopology.Validate(vertices,
            [.. closed, (4, 5, 6), (4, 7, 5), (5, 7, 6), (6, 7, 4)], Vector3.Zero, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Final_export_rejects_multiple_outward_shells_but_preserves_an_enclosed_inner_boundary(bool nested)
    {
        Vector3[] outer = [Vector3.Zero, 8 * Vector3.UnitX, 8 * Vector3.UnitY, 8 * Vector3.UnitZ];
        Vector3 origin = nested ? new(1, 1, 1) : new(10, 1, 1);
        Vector3[] vertices = [.. outer,
            origin, origin + Vector3.UnitX, origin + Vector3.UnitY, origin + Vector3.UnitZ];
        (int A, int B, int C)[] first = [(0, 2, 1), (0, 1, 3), (1, 2, 3), (2, 0, 3)];
        var two = first.SelectMany(face => new[]
        {
            face,
            nested ? (face.A + 4, face.C + 4, face.B + 4) : (face.A + 4, face.B + 4, face.C + 4)
        }).ToArray();

        Assert.Null(PrintableStlTopology.Validate(outer, first, Vector3.One, default, heightScale: 1.15f));
        Assert.Null(PrintableStlTopology.InspectClosedShells(vertices, two, default, out int? shells));
        Assert.Equal(2, shells);
        Assert.Equal(nested ? null : "the final mesh has multiple outward closed surface shells",
            PrintableStlTopology.Validate(vertices, two, Vector3.One, default, heightScale: 1.15f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Final_export_rejects_a_coplanar_shell_even_beside_a_solid(bool includeSolid)
    {
        Vector3[] vertices = [new(0, 0, 0), new(1, 0, 1), new(0, 1, 1), new(1, 1, 2),
            new(8, 8, 8), new(9, 8, 8), new(8, 9, 8), new(8, 8, 9)];
        (int, int, int)[] shell = [(0, 2, 1), (0, 1, 3), (1, 2, 3), (2, 0, 3)];
        if (includeSolid) shell = [.. shell, (4, 6, 5), (4, 5, 7), (5, 6, 7), (6, 4, 7)];

        // The shifted, rescaled coordinates retain the exact tilted plane and
        // have nonzero span on all three axes and valid edge/vertex incidence.
        Assert.Contains("entirely coplanar", PrintableStlTopology.Validate(
            vertices, shell, new Vector3(.5f, .5f, .5f), default, 2));
        vertices[3].Z = 2.125f;
        Assert.Null(PrintableStlTopology.InspectClosedShells(vertices, shell, default, out int? count));
        Assert.Equal(includeSolid ? 2 : 1, count);
        Assert.Equal(includeSolid ? "the final mesh has multiple outward closed surface shells" : null,
            PrintableStlTopology.Validate(vertices, shell, new Vector3(.5f, .5f, .5f), default, 2));
    }

    [Theory]
    [InlineData("open edge", 0)]
    [InlineData("inconsistent face winding", 1)]
    [InlineData("duplicate faces", 2)]
    [InlineData("degenerate", 3)]
    [InlineData("more than two faces", 4)]
    public void Invalid_final_topology_fails_closed(string reason, int kind)
    {
        Vector3[] vertices = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitX];
        (int, int, int)[] faces = [(0, 2, 1), (0, 1, 3), (1, 2, 3), (2, 0, 3)];
        (int, int, int)[] invalid = kind switch
        {
            0 => [.. faces[..3], (2, 4, 3)],
            1 => [(0, 1, 2), .. faces[1..]],
            2 => [(0, 2, 1), (0, 1, 2), .. faces[2..]],
            3 => [(0, 1, 4), .. faces[1..]],
            _ => [.. faces, (0, 1, 4)]
        };
        if (kind == 4) vertices[4] = -Vector3.UnitY;
        Assert.Contains(reason, PrintableStlTopology.Validate(vertices, invalid, Vector3.Zero, default));
    }

    [Fact]
    public void Final_topology_observes_cancellation()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            PrintableStlTopology.Validate([], [], Vector3.Zero, stop.Token));
    }

    // Ray/triangle parity against the emitted STL, not the CSG input. Fixtures use points far from walls.
    private static bool ContainsMaterial(byte[] stl, Vector3 point)
    {
        Vector3 direction = new(1, 0.071f, 0.029f);
        int count = BinaryPrimitives.ReadInt32LittleEndian(stl.AsSpan(80, 4));
        int intersections = 0;
        for (int i = 0; i < count; i++)
        {
            int offset = 84 + 50 * i + 12;
            Vector3 a = Vertex(offset);
            Vector3 ab = Vertex(offset + 12) - a, ac = Vertex(offset + 24) - a;
            Vector3 h = Vector3.Cross(direction, ac);
            float inverse = Vector3.Dot(ab, h);
            if (MathF.Abs(inverse) < 1e-8f) continue;
            inverse = 1 / inverse;
            Vector3 q = point - a;
            float u = Vector3.Dot(q, h) * inverse;
            if (u < 0 || u > 1) continue;
            Vector3 t = Vector3.Cross(q, ab);
            float v = Vector3.Dot(direction, t) * inverse;
            if (v < 0 || u + v > 1) continue;
            if (Vector3.Dot(ac, t) * inverse > 1e-5f) intersections++;
        }
        return intersections % 2 == 1;

        float Single(int idx) => BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(idx, 4));
        Vector3 Vertex(int idx) => new(Single(idx), Single(idx + 4), Single(idx + 8));
    }

}
