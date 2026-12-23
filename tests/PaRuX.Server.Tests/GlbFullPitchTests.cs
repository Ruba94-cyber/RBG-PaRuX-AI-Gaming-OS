using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbFullPitchTests
{
    [Theory]
    [InlineData("17; -43; +6", 17, -43, 6)]
    [InlineData("-180;0;180", -180, 0, 180)]
    public void Reads_exact_whole_degrees_in_labelled_axis_order(string text, int x, int y, int z)
    {
        Assert.True(LocalGlbExactAngles.TryParse(text, out var angles));
        Assert.Equal(new LocalGlbExactAngles(x, y, z), angles);
    }

    [Theory]
    [InlineData("0;181;0")]
    [InlineData("0;-181;0")]
    [InlineData("0;6.5;0")]
    [InlineData("0;٦;0")]
    [InlineData("0; 6 0;0")]
    [InlineData("0;0;0;0")]
    [InlineData("0;0")]
    [InlineData("0;;0")]
    [InlineData("0;0;0\n")]
    public void Invalid_exact_angles_do_not_produce_any_partial_axis_assignment(string text)
    {
        Assert.False(LocalGlbExactAngles.TryParse(text, out var angles));
        Assert.Equal(default, angles);
    }

    [Fact]
    public void A_non_slider_cohort_angle_is_encoded_without_mutating_the_original()
    {
        byte[] source = Triangle(), snapshot = source.ToArray();
        Assert.True(LocalGlbExactAngles.TryParse("17; 0; 0", out var angles));
        byte[] output = LocalGlbOrientation.TransformCopy(source, angles.Y, angles.X, 100, angles.Z);
        var original = LocalGlbPreview.ReadMesh(source);
        var changed = LocalGlbPreview.ReadMesh(output);
        Assert.Equal(snapshot, source);
        Assert.Equal(original.TriangleIndices, changed.TriangleIndices);
        double radians = Math.PI * 17 / 180;
        for (int i = 0; i < original.Positions.Length; i++)
        {
            Vector3 p = original.Positions[i];
            var expected = new Vector3(p.X, (float)(p.Y * Math.Cos(radians) - p.Z * Math.Sin(radians)),
                (float)(p.Y * Math.Sin(radians) + p.Z * Math.Cos(radians)));
            Assert.InRange(Vector3.Distance(expected, changed.Positions[i]), 0, 0.00001f);
        }
    }

    [Fact]
    public void Exact_angle_entry_only_updates_the_existing_review_draft()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("void ApplyExactAngles()", StringComparison.Ordinal);
        int end = view.IndexOf("void RestoreReviewedSettings()", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string action = view[start..end];
        Assert.Contains("!StillHere() || !session.CanSaveGlbCopy(owner)", action);
        Assert.Contains("!LocalGlbExactAngles.TryParse(exactAngles.Text, out var angles)", action);
        Assert.Contains("pitch.Value = angles.X;", action);
        Assert.Contains("yaw.Value = angles.Y;", action);
        Assert.Contains("roll.Value = angles.Z;", action);
        int applied = action.IndexOf("finally { resettingModel = false; }", StringComparison.Ordinal);
        Assert.True(applied >= 0 && action.IndexOf("Invalidate();", applied, StringComparison.Ordinal) > applied);
        Assert.Contains("exactAngles.TextChanged += (_, _) => Invalidate();", view);
        Assert.DoesNotContain("TransformCopy", action);
        Assert.DoesNotContain("SaveTransformed", action);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(-120)]
    [InlineData(180)]
    [InlineData(-180)]
    public void Full_x_rotation_preserves_binary_and_topology_and_is_reversible(int angle)
    {
        byte[] source = Triangle(), snapshot = source.ToArray();
        byte[] rotated = LocalGlbOrientation.RotateCopy(source, 0, angle);
        byte[] reversed = LocalGlbOrientation.RotateCopy(rotated, 0, -angle);
        var original = LocalGlbPreview.ReadMesh(source);
        var after = LocalGlbPreview.ReadMesh(rotated);
        var restored = LocalGlbPreview.ReadMesh(reversed);
        Assert.Equal(snapshot, source);
        Assert.Equal(original.TriangleIndices, after.TriangleIndices);
        Assert.Equal(original.TriangleIndices, restored.TriangleIndices);
        Assert.Equal(Binary(source), Binary(rotated));
        Assert.Equal(Binary(source), Binary(reversed));
        double radians = Math.PI * angle / 180;
        for (int i = 0; i < original.Positions.Length; i++)
        {
            Vector3 p = original.Positions[i];
            var expected = new Vector3(p.X, (float)(p.Y * Math.Cos(radians) - p.Z * Math.Sin(radians)),
                (float)(p.Y * Math.Sin(radians) + p.Z * Math.Cos(radians)));
            Assert.InRange(Vector3.Distance(expected, after.Positions[i]), 0, 0.00001f);
            Assert.InRange(Vector3.Distance(p, restored.Positions[i]), 0, 0.00001f);
        }
    }

    [Fact]
    public void Full_x_rotation_does_not_accept_values_past_a_half_turn()
    {
        byte[] source = Triangle(), snapshot = source.ToArray();
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.RotateCopy(source, 0, -181));
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.RotateCopy(source, 0, 181));
        Assert.Equal(snapshot, source);
    }

    [Theory]
    [InlineData(0, 100, 0)]
    [InlineData(90, 150, 0)]
    [InlineData(35, 175, 125)]
    public void Ground_placement_preserves_lateral_coordinates_and_applies_explicit_offsets_last(
        int yaw, int scale, int offsetMm)
    {
        byte[] source = Triangle(), snapshot = source.ToArray();
        var factors = LocalGlbScalePercent.Uniform(scale);
        var transformed = LocalGlbPreview.ReadMesh(scale == 100 && yaw == 0 ? source :
            LocalGlbOrientation.TransformCopy(source, yaw, 0, scale));
        byte[] output = LocalGlbOrientation.TransformCopy(source, yaw, 0, factors, 0, default, true,
            new LocalGlbOffset(offsetMm, offsetMm, -offsetMm), out var bounds, keepGroundXZ: true);
        var placed = LocalGlbPreview.ReadMesh(output);
        float yMin = transformed.Positions.Min(p => p.Y);
        float offset = offsetMm / 1000f;
        Assert.Equal(snapshot, source);
        Assert.Equal(Binary(source), Binary(output));
        Assert.Equal(transformed.TriangleIndices, placed.TriangleIndices);
        Assert.InRange(Math.Abs(bounds.AfterMin.Y - offset), 0f, 0.00001f);
        for (int i = 0; i < placed.VertexCount; i++)
        {
            var p = transformed.Positions[i];
            var expected = new Vector3(p.X + offset, p.Y - yMin + offset, p.Z - offset);
            Assert.InRange(Vector3.Distance(expected, placed.Positions[i]), 0f, 0.00001f);
        }
    }

    [Fact]
    public void Legacy_ground_placement_still_centers_both_lateral_axes()
    {
        var output = LocalGlbOrientation.TransformCopy(Triangle(), 0, 0, 100, groundModel: true);
        var p = LocalGlbPreview.ReadMesh(output).Positions;
        Assert.InRange(Math.Abs(p.Min(v => v.Y)), 0f, 0.00001f);
        Assert.InRange(Math.Abs(p.Min(v => v.X) + p.Max(v => v.X)), 0f, 0.00001f);
        Assert.InRange(Math.Abs(p.Min(v => v.Z) + p.Max(v => v.Z)), 0f, 0.00001f);
    }

    [Fact]
    public void Keep_ground_coordinates_cannot_add_an_implicit_transform_or_duplicate_a_grounded_model()
    {
        var factors = LocalGlbScalePercent.Uniform(100);
        byte[] source = Triangle();
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(source, 0, 0, factors, 0,
            default, false, new LocalGlbOffset(100, 0, 0), out _, keepGroundXZ: true));
        byte[] grounded = LocalGlbOrientation.TransformCopy(source, 0, 0, factors, 0,
            default, true, default, out _, keepGroundXZ: true);
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(grounded, 0, 0, factors, 0,
            default, true, default, out _, keepGroundXZ: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Off_origin_pivot_preserves_indexed_center_geometry_and_binary(bool unreferencedOutlier)
    {
        byte[] source = Triangle(unreferencedOutlier), snapshot = source.ToArray();
        var offset = new LocalGlbOffset(125, -125, 125);
        byte[] output = LocalGlbOrientation.TransformCopy(source, 0, 90, new(175, 75, 125), 0, default,
            false, offset, out var bounds, useBoundsPivot: true);
        var before = LocalGlbPreview.ReadMesh(source);
        var after = LocalGlbPreview.ReadMesh(output);
        var pivot = new Vector3(3, 4, 5);
        Assert.Equal(snapshot, source);
        Assert.Equal(Binary(source), Binary(output));
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        Assert.InRange(Vector3.Distance((bounds.BeforeMin + bounds.BeforeMax) / 2, pivot), 0f, 0.00001f);
        Assert.InRange(Vector3.Distance((bounds.AfterMin + bounds.AfterMax) / 2, pivot + offset.Metres), 0f, 0.00001f);
        for (int i = 0; i < before.VertexCount; i++)
        {
            var delta = before.Positions[i] - pivot;
            var expected = pivot + offset.Metres + new Vector3(delta.X * 1.75f, -delta.Z * 1.25f, delta.Y * 0.75f);
            Assert.InRange(Vector3.Distance(expected, after.Positions[i]), 0f, 0.0001f);
        }
    }

    [Fact]
    public void Pivot_cannot_combine_with_ground_or_create_a_noop_copy_and_honors_cancellation()
    {
        var scale = LocalGlbScalePercent.Uniform(100);
        byte[] source = Triangle(), snapshot = source.ToArray();
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(source, 0, 90,
            scale, 0, default, true, default, out _, useBoundsPivot: true));
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(source, 0, 0,
            scale, 0, default, false, default, out _, useBoundsPivot: true));
        Assert.Throws<OperationCanceledException>(() => LocalGlbOrientation.TransformCopy(source, 0, 90,
            scale, 0, new CancellationToken(canceled: true), false, default, out _, useBoundsPivot: true));
        Assert.Equal(snapshot, source);
    }

    private static byte[] Binary(byte[] glb) => glb[(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12)))..];

    private static byte[] Triangle(bool unreferencedOutlier = false)
    {
        byte[] json = Encoding.UTF8.GetBytes("""
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0}],
            "meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1}]}],
            "buffers":[{"byteLength":44}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36},
            {"buffer":0,"byteOffset":36,"byteLength":6}],"accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"},
            {"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}]}
            """);
        if (unreferencedOutlier)
            json = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(json)
                .Replace("\"byteLength\":44", "\"byteLength\":56", StringComparison.Ordinal)
                .Replace("\"byteLength\":36", "\"byteLength\":48", StringComparison.Ordinal)
                .Replace("\"byteOffset\":36", "\"byteOffset\":48", StringComparison.Ordinal)
                .Replace("\"count\":3,\"type\":\"VEC3\"", "\"count\":4,\"type\":\"VEC3\"", StringComparison.Ordinal));
        int binaryLength = unreferencedOutlier ? 56 : 44;
        int indexOffset = unreferencedOutlier ? 48 : 36;
        int paddedLength = (json.Length + 3) & ~3;
        byte[] glb = new byte[20 + paddedLength + 8 + binaryLength];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(), 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)glb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)paddedLength);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
        glb.AsSpan(20, paddedLength).Fill(0x20);
        json.CopyTo(glb.AsSpan(20));
        int bin = 20 + paddedLength;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(bin), (uint)binaryLength);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(bin + 4), 0x004E4942);
        float[] vertices = [1, 2, 3, 5, 6, 3, 1, 4, 7];
        for (int i = 0; i < vertices.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(glb.AsSpan(bin + 8 + i * 4), vertices[i]);
        if (unreferencedOutlier)
        {
            BinaryPrimitives.WriteSingleLittleEndian(glb.AsSpan(bin + 44), 200);
            BinaryPrimitives.WriteSingleLittleEndian(glb.AsSpan(bin + 48), -100);
            BinaryPrimitives.WriteSingleLittleEndian(glb.AsSpan(bin + 52), 300);
        }
        for (int i = 0; i < 3; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(glb.AsSpan(bin + 8 + indexOffset + i * 2), (ushort)i);
        return glb;
    }
}
