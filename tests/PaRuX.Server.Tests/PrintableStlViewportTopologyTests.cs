using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlViewportTopologyTests
{
    [Theory]
    [InlineData("Crea una clip per un cavo da 5 mm")]
    [InlineData("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick")]
    public void Checks_exact_generated_reference_geometry(string prompt)
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(prompt, out var recipe, out var error));
        Assert.Null(error);
        Assert.NotNull(recipe);
        var (mesh, problem) = PrintableStlBuilder.Build(recipe.Parts, default, recipe.HeightScale);
        Assert.True(mesh is not null, problem);
        var bytes = mesh!.Stl;
        string digest = Digest(bytes);
        Assert.Equal(PrintableTopologyObservation.Closed, PrintableStlViewport.ObserveTopology(bytes, digest, digest));
        Assert.Equal(digest, Digest(bytes));
    }

    [Theory]
    [InlineData("open")]
    [InlineData("winding")]
    [InlineData("non-manifold-vertex")]
    public void Rejects_topology_defects_in_exact_bytes(string defect)
    {
        Vector3[][] closed = Tetrahedron(1);
        Vector3[][] faces = defect switch
        {
            "open" => closed.Take(3).Concat(Tetrahedron(1).Select(triangle =>
                triangle.Select(point => point + new Vector3(3)).ToArray())).ToArray(),
            "winding" => new[] { closed[0].Reverse().ToArray() }.Concat(closed.Skip(1)).ToArray(),
            _ => closed.Concat(Tetrahedron(-1)).ToArray()
        };
        var bytes = Binary(faces);
        Assert.Equal(PrintableTopologyObservation.Issue,
            PrintableStlViewport.ObserveTopology(bytes, Digest(bytes), Digest(bytes)));
    }

    [Fact]
    public void Exact_receipt_cap_and_cancellation_remain_distinct_from_a_check()
    {
        var ordinary = Binary(Tetrahedron(1));
        string digest = Digest(ordinary);
        Assert.Equal(PrintableTopologyObservation.Closed,
            PrintableStlViewport.ObserveTopology(ordinary, digest, digest));
        Assert.Equal(PrintableTopologyObservation.NotChecked,
            PrintableStlViewport.ObserveTopology(ordinary, null, digest));
        Assert.Equal(PrintableTopologyObservation.NotChecked,
            PrintableStlViewport.ObserveTopology(ordinary, new string('0', 64), digest));
        var oversized = Binary(Enumerable.Repeat(Tetrahedron(1)[0], PrintableStlViewport.MaximumTopologyTriangles + 1));
        Assert.Equal(PrintableTopologyObservation.NotChecked,
            PrintableStlViewport.ObserveTopology(oversized, Digest(oversized), Digest(oversized)));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            PrintableStlViewport.ObserveTopology(ordinary, digest, digest, cts.Token));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Counts_closed_shells_independently_of_interleaved_triangle_order(int count)
    {
        Vector3[][] tetra = Tetrahedron(1);
        byte[] bytes = Binary(tetra.SelectMany(face => Enumerable.Range(0, count)
            .Select(shell => face.Select(point => point + new Vector3(3 * shell)).ToArray())));
        string digest = Digest(bytes);
        Assert.Equal(PrintableTopologyObservation.Closed,
            PrintableStlViewport.ObserveTopology(bytes, digest, digest, out int? shells));
        Assert.Equal(count, shells);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void Axis_flat_closed_shell_does_not_pass_even_beside_a_solid(int constantAxis, bool addSolid)
    {
        Vector3 Lift(float u, float v) => constantAxis switch
        {
            0 => new(5, u, v),
            1 => new(u, 5, v),
            _ => new(u, v, 5)
        };
        Vector3 a = Lift(0, 0), b = Lift(1, 0), c = Lift(1, 1), d = Lift(0, 1);
        Vector3[][] foldedSheet = [[a, c, b], [a, b, d], [a, d, c], [b, c, d]];
        byte[] bytes = Binary(addSolid ? foldedSheet.Concat(Tetrahedron(1)) : foldedSheet);
        string digest = Digest(bytes);
        Assert.Equal(PrintableTopologyObservation.Issue,
            PrintableStlViewport.ObserveTopology(bytes, digest, digest, out int? shells));
        Assert.Null(shells);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Oblique_flat_closed_shell_does_not_pass_alone_or_beside_a_solid(bool addSolid, bool solidFirst)
    {
        static Vector3 Lift(float x, float y) => new(x + 11, y - 6, x + 2 * y + 9);
        Vector3[][] sheet = FoldedShell(Lift(0, 0), Lift(1, 0), Lift(1, 1), Lift(0, 1));
        Vector3[][] solid = Tetrahedron(1);
        byte[] bytes = Binary(!addSolid ? sheet : solidFirst ? solid.Concat(sheet) : sheet.Concat(solid));
        string digest = Digest(bytes);
        Assert.Equal(PrintableTopologyObservation.Issue,
            PrintableStlViewport.ObserveTopology(bytes, digest, digest, out int? shells));
        Assert.Null(shells);
        Assert.Equal(digest, Digest(bytes));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public void Exact_tilted_plane_distinguishes_zero_from_even_one_binary32_subnormal(int direction)
    {
        // The first face is on x+y+z=2. In double, even summing x+y+z
        // loses the tiny nonzero Z of the fourth vertex, though the STL
        // stores it exactly and the four faces have nonzero area.
        byte[] bytes = Binary(FoldedShell(new(1, 1, 0), new(0, 1, 1), new(1, 0, 1),
            new(1.5f, 0.5f, direction * float.Epsilon)));
        string digest = Digest(bytes);
        Assert.Equal(direction == 0 ? PrintableTopologyObservation.Issue : PrintableTopologyObservation.Closed,
            PrintableStlViewport.ObserveTopology(bytes, digest, digest, out int? shells));
        Assert.Equal(direction == 0 ? (int?)null : 1, shells);
        Assert.Equal(digest, Digest(bytes));
    }

    [Theory]
    [InlineData(5f)]
    [InlineData(7.25f)]
    public void Holder_base_with_a_five_mm_polygonal_bore_is_one_closed_shell(float height)
    {
        const int segments = 16;
        // A neutral annular holder base: 16 facets around a nominal 5 mm
        // through bore. The top and bottom bridge the inner and outer walls.
        var faces = new List<Vector3[]>();
        for (int i = 0; i < segments; i++)
        {
            int next = (i + 1) % segments;
            Vector3 ob = Vertex(i, 6, 0), nb = Vertex(next, 6, 0);
            Vector3 ot = Vertex(i, 6, height), nt = Vertex(next, 6, height);
            Vector3 ib = Vertex(i, 2.5f, 0), jb = Vertex(next, 2.5f, 0);
            Vector3 it = Vertex(i, 2.5f, height), jt = Vertex(next, 2.5f, height);
            faces.AddRange([[ob, nb, nt], [ob, nt, ot], [ib, it, jt], [ib, jt, jb],
                [ot, nt, jt], [ot, jt, it], [ob, jb, nb], [ob, ib, jb]]);
        }

        byte[] bytes = Binary(faces);
        string digest = Digest(bytes);
        Assert.Equal(PrintableTopologyObservation.Closed,
            PrintableStlViewport.ObserveTopology(bytes, digest, digest, out int? shells));
        Assert.Equal(1, shells);
        Assert.Equal(digest, Digest(bytes));

        static Vector3 Vertex(int i, float radius, float z)
        {
            double angle = 2 * Math.PI * i / segments;
            return new((float)(radius * Math.Cos(angle)), (float)(radius * Math.Sin(angle)), z);
        }
    }

    private static Vector3[][] FoldedShell(Vector3 a, Vector3 b, Vector3 c, Vector3 d) =>
        [[a, c, b], [a, b, d], [a, d, c], [b, c, d]];

    [Fact]
    public void Closed_shell_count_is_not_reported_on_refused_or_open_surface()
    {
        byte[] bytes = Binary(Tetrahedron(1));
        string digest = Digest(bytes);
        Assert.Equal(PrintableTopologyObservation.NotChecked,
            PrintableStlViewport.ObserveTopology(bytes, null, digest, out int? missing));
        Assert.Null(missing);
        byte[] open = Binary(Tetrahedron(1).Skip(1).Concat(Tetrahedron(1).Select(face =>
            face.Select(point => point + new Vector3(3)).ToArray())));
        string openDigest = Digest(open);
        Assert.Equal(PrintableTopologyObservation.Issue,
            PrintableStlViewport.ObserveTopology(open, openDigest, openDigest, out int? invalid));
        Assert.Null(invalid);
    }

    [Fact]
    public void Unverified_viewport_keeps_measurement_but_has_no_edit_actions()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        Assert.Contains("PrimaryButtonText = canEdit ?", view);
        Assert.Contains("SecondaryButtonText = canEdit ?", view);
        Assert.Contains("IsPrimaryButtonEnabled = canEdit", view);
        Assert.Contains("IsSecondaryButtonEnabled = canEdit", view);
        // a6ef84bcb: an edit needs a review captured at the click, and capture refuses an unverified preview.
        Assert.Contains("PrintableStlViewport.RevisionReviewSelection.Capture(hole, !closed && scope.IsCurrent(), canEdit,", view);
        Assert.Contains("if (reviewed is not { } exact) return;", view);
        Assert.Contains("if (!ownsReview || !canEdit || rulerActive) return null;",
            File.ReadAllText(Path.Combine(directory.FullName, "src/PaRuX.App/Services/PrintableStlViewport.cs")));
        Assert.Contains("This preview is read-only", view);
        Assert.Contains("PickOrthographicProjected", view);
        Assert.Contains("closedSurfaceShells is int shells", view);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 300)]
    [InlineData(true, -300)]
    public void Full_surface_area_and_single_shell_volume_match_analytic_tetrahedron(bool reverse, int offset)
    {
        byte[] source = Binary(Tetrahedron(1).Select(face => (reverse ? face.Reverse() : face)
            .Select(point => point + new Vector3(offset)).ToArray()));
        byte[] original = (byte[])source.Clone();
        var scene = PrintableStlViewport.Read(source);
        string digest = Digest(source);
        var topology = PrintableStlViewport.ObserveTopology(source, digest, digest, out int? shells);
        Assert.Equal(PrintableTopologyObservation.Closed, topology);
        Assert.Equal(1, shells);
        Assert.Equal((3 + Math.Sqrt(3)) / 2, scene.MeshSurfaceAreaMm2!.Value, precision: 12);
        Assert.Equal(1.0 / 6, scene.ObservedSingleShellVolumeMm3(topology, shells)!.Value, precision: 12);
        Assert.Equal(original, source);
    }

    [Fact]
    public void Unverified_open_and_multi_shell_meshes_do_not_show_a_volume()
    {
        byte[] one = Binary(Tetrahedron(1));
        var scene = PrintableStlViewport.Read(one);
        Assert.Null(scene.ObservedSingleShellVolumeMm3(
            PrintableStlViewport.ObserveTopology(one, null, Digest(one), out int? uncheckedShells), uncheckedShells));
        Assert.Null(scene.ObservedSingleShellVolumeMm3(PrintableTopologyObservation.Issue, 1));
        byte[] multiple = Binary(Tetrahedron(1).Concat(Tetrahedron(1).Select(face =>
            face.Select(point => point + new Vector3(3)).ToArray())));
        string digest = Digest(multiple);
        var multipleScene = PrintableStlViewport.Read(multiple);
        var topology = PrintableStlViewport.ObserveTopology(multiple, digest, digest, out int? shells);
        Assert.Equal(PrintableTopologyObservation.Closed, topology);
        Assert.Equal(2, shells);
        Assert.Equal(3 + Math.Sqrt(3), multipleScene.MeshSurfaceAreaMm2!.Value, precision: 12);
        Assert.Null(multipleScene.ObservedSingleShellVolumeMm3(topology, shells));
    }

    [Fact]
    public void Area_accounts_for_unsampled_triangles_without_assuming_they_make_a_solid()
    {
        Vector3[][] tetra = Tetrahedron(1);
        int count = PrintableStlViewport.MaximumPreviewTriangles + 1;
        byte[] source = Binary(Enumerable.Repeat(tetra[3], count).Prepend(tetra[0]));
        var scene = PrintableStlViewport.Read(source);
        Assert.Equal(PrintableStlViewport.MaximumPreviewTriangles, scene.PreviewTriangleCount);
        Assert.Equal(0.5 + count * Math.Sqrt(3) / 2, scene.MeshSurfaceAreaMm2!.Value, precision: 8);
        var topology = PrintableStlViewport.ObserveTopology(source, Digest(source), Digest(source), out int? shells);
        Assert.Null(scene.ObservedSingleShellVolumeMm3(topology, shells));
    }

    private static Vector3[][] Tetrahedron(float sign)
    {
        Vector3 a = Vector3.Zero, b = Vector3.UnitX * sign, c = Vector3.UnitY * sign, d = Vector3.UnitZ * sign;
        return [[a, c, b], [a, b, d], [a, d, c], [b, c, d]];
    }

    private static byte[] Binary(IEnumerable<Vector3[]> triangles)
    {
        var rows = triangles.ToArray();
        byte[] bytes = new byte[84 + rows.Length * 50];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), (uint)rows.Length);
        for (int i = 0; i < rows.Length; i++)
        for (int j = 0; j < 3; j++)
        {
            Vector3 point = rows[i][j];
            var cell = bytes.AsSpan(84 + 50 * i + 12 + 12 * j);
            BinaryPrimitives.WriteSingleLittleEndian(cell, point.X);
            BinaryPrimitives.WriteSingleLittleEndian(cell[4..], point.Y);
            BinaryPrimitives.WriteSingleLittleEndian(cell[8..], point.Z);
        }
        return bytes;
    }
}
