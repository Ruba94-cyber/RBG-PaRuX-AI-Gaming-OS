using System.Numerics;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbViewportBoundsTests
{
    private static Vector3[] Triangle() => [new(-1, 0, 0), new(1, 2, 0), new(0, 0, -1)];

    [Theory]
    [InlineData(0, 0)]
    [InlineData(37, 46)]
    public void Unreferenced_vertices_do_not_change_bounds_or_rendered_pixels(int yaw, int pitch)
    {
        var baseline = PrintableStlViewport.FromGlbMesh(Triangle(), [0, 1, 2]);
        var withUnusedPositions = PrintableStlViewport.FromGlbMesh(
            [.. Triangle(), new Vector3(80_000, -70_000, 30_000)], [0, 1, 2]);

        Assert.Equal(new Vector3(2, 1, 2), withUnusedPositions.SizeMm);
        Assert.Equal(baseline.TriangleCount, withUnusedPositions.TriangleCount);
        Assert.Equal(Frame(baseline, yaw, pitch), Frame(withUnusedPositions, yaw, pitch));
    }

    [Fact]
    public void Bounds_include_triangles_omitted_from_the_wireframe_sample()
    {
        int count = PrintableStlViewport.MaximumPreviewTriangles + 1;
        int[] indices = new int[count * 3];
        for (int i = 0; i < indices.Length; i++) indices[i] = i % 3;
        // The first triangle is omitted by the evenly spaced sampler.
        indices[0] = 3;
        var scene = PrintableStlViewport.FromGlbMesh([.. Triangle(), new Vector3(-21, 0, 0)], indices);
        Assert.Equal(22f, scene.SizeMm.X);
        Assert.Equal(count - 1, scene.PreviewTriangleCount);
    }

    [Fact]
    public void Unused_extent_cannot_make_a_point_only_mesh_visible() =>
        Assert.Throws<InvalidDataException>(() =>
            PrintableStlViewport.FromGlbMesh([Vector3.Zero, Vector3.One], [0, 0, 0]));

    [Fact]
    public void Unused_invalid_coordinates_and_invalid_unsampled_indices_still_refuse()
    {
        Assert.Throws<InvalidDataException>(() =>
            PrintableStlViewport.FromGlbMesh([.. Triangle(), new Vector3(float.NaN, 0, 0)], [0, 1, 2]));
        int[] indices = new int[(PrintableStlViewport.MaximumPreviewTriangles + 1) * 3];
        for (int i = 0; i < indices.Length; i++) indices[i] = i % 3;
        indices[0] = -1;
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.FromGlbMesh(Triangle(), indices));
    }

    private static byte[] Frame(PrintableStlViewport scene, int yaw, int pitch)
    {
        const int size = 180;
        byte[] frame = new byte[size * size * 4];
        scene.RenderInto(frame, size, size, yaw, pitch, 1);
        return frame;
    }
}
