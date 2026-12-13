using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbTargetSizeTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(90, true)]
    [InlineData(45, true)]
    public void A_cable_label_footprint_can_be_read_back_at_57_mm_after_rotation(int roll, bool unreferencedOutlier)
    {
        byte[] source = CableLabelBlank(unreferencedOutlier), originalBytes = source.ToArray();
        byte[] result = Transform(source, new(57), out LocalGlbPlacement placement, roll, useBoundsPivot: true);

        var mesh = LocalGlbPreview.ReadMesh(result);
        var original = LocalGlbPreview.ReadMesh(source);
        var used = mesh.TriangleIndices.Select(index => mesh.Positions[index]).ToArray();
        var min = new Vector3(used.Min(p => p.X), used.Min(p => p.Y), used.Min(p => p.Z));
        var max = new Vector3(used.Max(p => p.X), used.Max(p => p.Y), used.Max(p => p.Z));
        Vector3 mm = (max - min) * 1000;
        double factor = roll == 45 ? 57 / (60 / Math.Sqrt(2)) : 57 / 40d;
        AssertClose(roll == 0 ? 57 : roll == 90 ? 20 * factor : 57, mm.X);
        AssertClose(roll == 0 ? 20 * factor : 57, mm.Y);
        AssertClose(10 * factor, mm.Z);
        Assert.Equal(min, placement.AfterMin);
        Assert.Equal(max, placement.AfterMax);
        Assert.Equal(original.TriangleIndices, mesh.TriangleIndices);
        Assert.Equal(36, mesh.TriangleIndices.Length);
        Assert.Equal(unreferencedOutlier ? 9 : 8, mesh.VertexCount);
        Assert.Equal(Binary(source), Binary(result));
        Assert.Equal(originalBytes, source);
        Vector3 displayed = LocalGlbPreview.ModelBoundsMetres(LocalGlbPreview.Read(result)) * 1000;
        AssertClose(57, Math.Max(displayed.X, Math.Max(displayed.Y, displayed.Z)));
    }

    [Fact]
    public void Offsets_do_not_change_target_extent_and_end_up_in_the_same_reviewed_coordinates()
    {
        byte[] source = CableLabelBlank(false);
        Transform(source, new(57), out LocalGlbPlacement baseline, 90);
        Transform(source, new(57), out LocalGlbPlacement moved, 90, offset: new(11, -7, 9));
        AssertClose(11, (moved.AfterMin.X - baseline.AfterMin.X) * 1000);
        AssertClose(-7, (moved.AfterMin.Y - baseline.AfterMin.Y) * 1000);
        AssertClose(9, (moved.AfterMin.Z - baseline.AfterMin.Z) * 1000);
        AssertClose(57, (moved.AfterMax.Y - moved.AfterMin.Y) * 1000);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]  // Below the existing 25% transform floor.
    [InlineData(161)] // Above the existing 400% transform ceiling.
    [InlineData(1_000_001)]
    public void Unsupported_size_requests_leave_the_source_unchanged(int target)
    {
        byte[] source = CableLabelBlank(false), snapshot = source.ToArray();
        Assert.Throws<InvalidDataException>(() => Transform(source, new(target), out _));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Exact_size_cannot_be_combined_with_independent_percentages_or_ground()
    {
        byte[] source = CableLabelBlank(false);
        Assert.Throws<InvalidDataException>(() => Transform(source, new(57), out _, percent: new(110, 120, 130)));
        Assert.Throws<InvalidDataException>(() => Transform(source, new(57), out _, ground: true));
    }

    [Fact]
    public void A_target_below_the_precision_of_off_origin_float_coordinates_is_refused()
    {
        byte[] source = CableLabelBlank(false, farFromOrigin: true), snapshot = source.ToArray();
        Assert.Throws<InvalidDataException>(() => Transform(source, new(57), out _));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Cancellation_and_effective_noop_do_not_return_a_copy()
    {
        byte[] source = CableLabelBlank(false), snapshot = source.ToArray();
        Assert.ThrowsAny<OperationCanceledException>(() => Transform(source, new(57), out _,
            ct: new CancellationToken(canceled: true)));
        Assert.Throws<InvalidDataException>(() => Transform(source, new(40), out _));
        Assert.Equal(snapshot, source);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("57", 57)]
    [InlineData("1000000", 1_000_000)]
    [InlineData("0", 0)]
    [InlineData("-57", 0)]
    [InlineData("057", 0)]
    [InlineData("5.7", 0)]
    [InlineData("57mm", 0)]
    [InlineData(" 57", 0)]
    [InlineData("５７", 0)]
    [InlineData("1000001", 0)]
    public void Exact_size_accepts_whole_ascii_millimetres_only(string text, int expected)
    {
        Assert.Equal(expected != 0, LocalGlbTargetSize.TryParse(text, out var parsed));
        Assert.Equal(expected, parsed.Millimetres);
    }

    private static byte[] Transform(byte[] input, LocalGlbTargetSize target, out LocalGlbPlacement placement,
        int roll = 0, bool useBoundsPivot = false, LocalGlbOffset offset = default, bool ground = false,
        LocalGlbScalePercent? percent = null, CancellationToken ct = default) =>
        LocalGlbOrientation.TransformCopy(input, 0, 0, percent ?? LocalGlbScalePercent.Uniform(100), roll, ct,
            ground, offset, out placement, useBoundsPivot: useBoundsPivot, targetSize: target);

    private static void AssertClose(double expected, double actual) => Assert.InRange(actual, expected - 0.02, expected + 0.02);

    private static byte[] Binary(byte[] glb) => glb[(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12)))..];

    private static byte[] CableLabelBlank(bool unreferencedOutlier, bool farFromOrigin = false)
    {
        // A 40 × 20 × 10 mm rectangular label blank, displaced from the GLB world origin.
        Vector3 corner = new(farFromOrigin ? 130_000 : 0.1f, -0.03f, 0.2f);
        Vector3[] box =
        [
            new(0, 0, 0), new(.04f, 0, 0), new(.04f, .02f, 0), new(0, .02f, 0),
            new(0, 0, .01f), new(.04f, 0, .01f), new(.04f, .02f, .01f), new(0, .02f, .01f)
        ];
        Vector3[] points = box.Select(v => v + corner).ToArray();
        if (unreferencedOutlier) points = [.. points, new(200, -100, 300)];
        ushort[] triangles = [
            0, 3, 2, 0, 2, 1, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4,
            1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7];
        int vertexBytes = points.Length * 12;
        int length = vertexBytes + triangles.Length * 2;
        byte[] json = Encoding.UTF8.GetBytes($$"""
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],
            "nodes":[{"mesh":0}],"meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1}]}],
            "buffers":[{"byteLength":{{length}}}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":{{vertexBytes}}},
            {"buffer":0,"byteOffset":{{vertexBytes}},"byteLength":{{triangles.Length * 2}}}],
            "accessors":[{"bufferView":0,"componentType":5126,"count":{{points.Length}},"type":"VEC3"},
            {"bufferView":1,"componentType":5123,"count":{{triangles.Length}},"type":"SCALAR"}]}
            """);
        int paddedLength = (json.Length + 3) & ~3;
        byte[] output = new byte[20 + paddedLength + 8 + length];
        Word(0, 0x46546C67);
        Word(4, 2);
        Word(8, (uint)output.Length);
        Word(12, (uint)paddedLength);
        Word(16, 0x4E4F534A);
        output.AsSpan(20, paddedLength).Fill(0x20);
        json.CopyTo(output.AsSpan(20));
        int bin = 20 + paddedLength;
        Word(bin, (uint)length);
        Word(bin + 4, 0x004E4942);
        int start = bin + 8;
        for (int i = 0; i < points.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(start + i * 12), points[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(start + i * 12 + 4), points[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(start + i * 12 + 8), points[i].Z);
        }
        for (int i = 0; i < triangles.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(start + vertexBytes + i * 2), triangles[i]);
        return output;

        void Word(int offset, uint word) => BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(offset), word);
    }
}
