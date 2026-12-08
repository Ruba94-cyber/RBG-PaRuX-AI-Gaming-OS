using System.Buffers.Binary;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlViewportTests
{
    private static PrintableMesh Mesh()
    {
        var (mesh, _) = PrintableStlBuilder.Build([new("add", "box", 0, 0, 0, 27, 21, 5)]);
        return Assert.IsType<PrintableMesh>(mesh);
    }

    [Fact]
    public void Actual_stl_renders_different_top_and_orbit_views_without_mutating_the_file()
    {
        PrintableMesh source = Mesh();
        byte[] exact = source.Stl.ToArray();
        PrintableStlViewport scene = PrintableStlViewport.Read(source.Stl);
        byte[] top = new byte[128 * 96 * 4];
        byte[] orbit = new byte[top.Length];
        scene.RenderInto(top, 128, 96, 0, 0, 1);
        scene.RenderInto(orbit, 128, 96, 35, 55, 1);

        Assert.Equal(source.Triangles, scene.TriangleCount);
        Assert.InRange(scene.PreviewTriangleCount, 1, PrintableStlViewport.MaximumPreviewTriangles);
        Assert.InRange(scene.SizeMm.X, 26.8f, 27.2f);
        Assert.InRange(scene.SizeMm.Z, 4.8f, 5.2f);
        Assert.Contains(top, b => b is > 28 and < 255);
        Assert.False(top.AsSpan().SequenceEqual(orbit));
        Assert.Equal(exact, source.Stl);
        Assert.Throws<ArgumentException>(() => scene.RenderInto(orbit, 128, 96, float.NaN, 0, 1));
    }

    [Fact]
    public void Truncated_bad_counts_and_nonfinite_coordinates_are_refused_before_rasterization()
    {
        byte[] original = Mesh().Stl;
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(original[..^1]));
        byte[] wrongCount = original.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(wrongCount.AsSpan(80, 4), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(wrongCount));
        byte[] wrongCoordinate = original.ToArray();
        BinaryPrimitives.WriteSingleLittleEndian(wrongCoordinate.AsSpan(96, 4), float.NaN);
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(wrongCoordinate));
    }

    [Fact]
    public void Large_triangle_table_retains_a_fixed_sample_and_uses_the_whole_model_bounds()
    {
        byte[] original = Mesh().Stl;
        const int count = 5000;
        var repeated = new byte[84 + count * 50];
        BinaryPrimitives.WriteUInt32LittleEndian(repeated.AsSpan(80, 4), count);
        int originalCount = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(80, 4));
        for (int i = 0; i < count; i++)
            original.AsSpan(84 + (i % originalCount) * 50, 50).CopyTo(repeated.AsSpan(84 + i * 50, 50));
        // A non-sampled first vertex still changes the declared extent.
        BinaryPrimitives.WriteSingleLittleEndian(repeated.AsSpan(96, 4), -100);

        PrintableStlViewport scene = PrintableStlViewport.Read(repeated);
        Assert.Equal(count, scene.TriangleCount);
        Assert.Equal(PrintableStlViewport.MaximumPreviewTriangles, scene.PreviewTriangleCount);
        Assert.True(scene.SizeMm.X > 90);
    }
}
