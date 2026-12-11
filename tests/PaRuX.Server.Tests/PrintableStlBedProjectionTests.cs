using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlBedProjectionTests
{
    [Theory]
    [InlineData("Crea una clip per un cavo da 5 mm", 11.6, 12.0)]
    [InlineData("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", 82.0, 78.0)]
    public void Deterministic_reference_stl_has_measurable_bed_faces(string prompt, double width, double depth)
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(prompt, out var recipe, out var error));
        Assert.Null(error);
        Assert.NotNull(recipe);
        var (mesh, problem) = PrintableStlBuilder.Build(recipe.Parts, default, recipe.HeightScale);
        Assert.True(mesh is not null, problem);
        var scene = PrintableStlViewport.Read(mesh!.Stl);
        Assert.InRange(scene.SizeMm.X, width - 0.21, width + 0.21);
        Assert.InRange(scene.SizeMm.Y, depth - 0.21, depth + 0.21);
        Assert.True(scene.BedFaceProjectionMm2 > width * depth / 2,
            $"Expected substantial measured underside, observed {scene.BedFaceProjectionMm2} mm².");
        Assert.True(scene.BedFaceProjectionMm2 <= width * depth * 1.02);
    }

    [Fact]
    public void Full_table_includes_downward_faces_not_sampled_by_the_viewport()
    {
        Vector3[] bottom = [new(0, 0, 0), new(10, 12, 0), new(10, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        byte[] source = Binary(Enumerable.Repeat(other, PrintableStlViewport.MaximumPreviewTriangles).Prepend(bottom));
        byte[] original = (byte[])source.Clone();
        var scene = PrintableStlViewport.Read(source);
        Assert.Equal(60.0, scene.BedFaceProjectionMm2);
        Assert.Equal(new Vector3(10, 12, 4), scene.SizeMm);
        Assert.Equal(PrintableStlViewport.MaximumPreviewTriangles, scene.PreviewTriangleCount);
        Assert.Equal(original, source);
    }

    [Theory]
    [InlineData(0.01f, true)]
    [InlineData(-0.049f, true)]
    [InlineData(0.051f, false)]
    [InlineData(-0.051f, false)]
    public void Every_vertex_of_a_measured_triangle_must_be_in_band(float corner, bool counted)
    {
        Vector3[] surface = [new(0, 0, 0), new(10, 12, corner), new(10, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        var scene = PrintableStlViewport.Read(Binary([surface, other, other, other]));
        double? expected = counted ? 60 : corner < 0 ? null : 0;
        Assert.Equal(expected, scene.BedFaceProjectionMm2);
    }

    [Fact]
    public void Upward_or_degenerate_faces_do_not_count_and_a_raised_mesh_is_outside_band()
    {
        Vector3[] up = [new(0, 0, 0), new(10, 0, 0), new(10, 12, 0)];
        Vector3[] flatLine = [new(0, 0, 0), new(2, 0, 0), new(4, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        Assert.Equal(0.0, PrintableStlViewport.Read(Binary([up, flatLine, other, other])).BedFaceProjectionMm2);
        var raised = new[] { up, flatLine, other, other }.Select(t => t.Select(v => v + Vector3.UnitZ).ToArray());
        Assert.Null(PrintableStlViewport.Read(Binary(raised)).BedFaceProjectionMm2);
    }

    [Fact]
    public void Incomplete_nonfinite_and_cancelled_meshes_do_not_produce_a_measurement()
    {
        Vector3[] face = [new(0, 0, 0), new(10, 12, 0), new(10, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        byte[] source = Binary([face, other, other, other]);
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(source.AsSpan(0, source.Length - 1)));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => PrintableStlViewport.Read(source, cancelled.Token));
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(84 + 12), float.NaN);
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(source));
    }

    private static byte[] Binary(IEnumerable<Vector3[]> triangles)
    {
        var items = triangles.ToArray();
        byte[] bytes = new byte[84 + items.Length * 50];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), (uint)items.Length);
        for (int i = 0; i < items.Length; i++)
        for (int j = 0; j < 3; j++)
        {
            Vector3 point = items[i][j];
            var slot = bytes.AsSpan(84 + 50 * i + 12 + 12 * j);
            BinaryPrimitives.WriteSingleLittleEndian(slot, point.X);
            BinaryPrimitives.WriteSingleLittleEndian(slot[4..], point.Y);
            BinaryPrimitives.WriteSingleLittleEndian(slot[8..], point.Z);
        }
        return bytes;
    }
}
