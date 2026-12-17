using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableFlatBedContactTests
{
    [Theory]
    [InlineData("box", 2)]
    [InlineData("box", 6)]
    [InlineData("sphere", 0)]
    public void Downward_surfaces_close_to_the_bed_are_not_enough_without_a_flat_contact_patch(
        string shape, double angle)
    {
        var result = PrintableStlBuilder.Build(
            [new("add", shape, 0, 0, 8, 32, 30, shape == "sphere" ? 24 : 5, angle)]);
        Assert.Null(result.Mesh);
        Assert.Equal("no flat face to stand on the bed", result.Problem);
    }

    [Theory]
    [InlineData("flat plate", 1)]
    [InlineData("clipped tilted block", 1.15)]
    [InlineData("cable clip", 1.15)]
    [InlineData("two-bore phone stand", 1.15)]
    public void Flat_emitted_beds_and_retained_geometry_remain_admissible(string fixture, double heightScale)
    {
        const string clip = "Create a cable clip for a 7 mm cable";
        const string stand = "Create a tilted phone stand for a phone 70 mm wide and 10 mm thick";
        PrintablePart[] parts;
        if (fixture == "clipped tilted block")
        {
            // Unlike the tilted test above, the existing Z=0 clip intentionally
            // generates a genuinely flat underside, not an edge contact.
            parts = [new("add", "box", 0, 0, -2, 32, 30, 8, 8)];
        }
        else if (fixture == "flat plate") parts = [new("add", "box", 0, 0, 0, 32, 30, 5)];
        else
        {
            Assert.True(PrintableReferenceTemplates.TryInterpret(fixture == "cable clip" ? clip : stand,
                out PrintableRecipe? recipe, out string? error), error);
            parts = recipe!.Parts;
            if (fixture == "two-bore phone stand")
            {
                foreach (float x in new[] { -16f, 16f })
                    parts = [.. parts, Assert.IsType<PrintablePart>(PrintableStlBuilder.PlanThroughHole(parts, new(x, -25), 5))];
            }
        }

        var built = PrintableStlBuilder.Build(parts, heightScale: heightScale);
        Assert.Null(built.Problem);
        var mesh = Assert.IsType<PrintableMesh>(built.Mesh);
        var (minZ, contact) = MeasureContact(mesh.Stl);
        Assert.Equal(0f, minZ);
        Assert.True(contact > 20, $"Observed plane footprint {contact} mm²");
        if (fixture == "two-bore phone stand")
        {
            var unscaled = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(parts).Mesh);
            Assert.Equal(unscaled.WidthMm, mesh.WidthMm);
            Assert.Equal(unscaled.DepthMm, mesh.DepthMm);
            Assert.True(mesh.HeightMm > unscaled.HeightMm);
            // A Z-only change cannot alter the base footprint, including holes.
            Assert.InRange(Math.Abs(contact - MeasureContact(unscaled.Stl).Contact), 0, 0.05);
            foreach (float x in new[] { -16f, 16f })
            {
                var bore = new Vector2(x + 0.113f, -25 + 0.071f) - mesh.WorldCenter;
                Assert.False(IntersectsVerticalRay(mesh.Stl, bore));
                Assert.False(IntersectsVerticalRay(unscaled.Stl, bore));
                Assert.True(IntersectsVerticalRay(mesh.Stl, bore + new Vector2(3.5f, 0)));
            }
        }
    }

    private static bool IntersectsVerticalRay(byte[] stl, Vector2 point)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(stl.AsSpan(80, 4));
        for (int i = 0; i < count; i++)
        {
            int at = 84 + i * 50 + 12;
            var a = Vertex(at);
            var b = Vertex(at + 12);
            var c = Vertex(at + 24);
            float area = Cross(b - a, c - a);
            if (MathF.Abs(area) <= 1e-8f) continue;
            float ab = Cross(b - a, point - a), bc = Cross(c - b, point - b), ca = Cross(a - c, point - c);
            if (area > 0 ? ab >= 0 && bc >= 0 && ca >= 0 : ab <= 0 && bc <= 0 && ca <= 0)
                return true;
        }
        return false;

        Vector2 Vertex(int offset) => new(BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset + 4, 4)));
        static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
    }

    private static (float MinZ, double Contact) MeasureContact(byte[] stl)
    {
        float min = float.PositiveInfinity;
        double contact = 0;
        int triangleCount = BinaryPrimitives.ReadInt32LittleEndian(stl.AsSpan(80, 4));
        for (int i = 0; i < triangleCount; i++)
        {
            int at = 84 + i * 50 + 12;
            Vector3 a = Vertex(at), b = Vertex(at + 12), c = Vertex(at + 24);
            min = MathF.Min(min, MathF.Min(a.Z, MathF.Min(b.Z, c.Z)));
            if (MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) > 0.01f) continue;
            var ab = b - a;
            var ac = c - a;
            double projectedNormal = (double)ab.X * ac.Y - (double)ab.Y * ac.X;
            if (projectedNormal < 0) contact -= projectedNormal * 0.5;
        }
        return (min, contact);

        Vector3 Vertex(int index) => new(Value(index), Value(index + 4), Value(index + 8));
        float Value(int index) => BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(index, 4));
    }
}
