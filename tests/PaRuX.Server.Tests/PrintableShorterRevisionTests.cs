using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableShorterRevisionTests
{
    private const string Design = "Create a cable clip for a 5 mm cable";
    private static PrintableDesignService Local() =>
        new((_, _) => throw new InvalidOperationException("The local geometry edit must not call a model."));

    [Fact]
    public async Task Shortening_a_previously_enlarged_reference_clip_preserves_the_base_and_xy_bytes()
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(Design, out var recipe, out _));
        var enlarged = await Local().ReviseHeightAsync("Set height to 22.50 mm", recipe!.Serialize(), default);
        Assert.Equal("", enlarged.ErrorCode);
        var shorter = await Local().ReviseHeightAsync("Abbassalo di 1,25 mm", enlarged.RecipeJson!, default);
        Assert.Equal("", shorter.ErrorCode);
        Assert.Equal("deterministic_revision", shorter.GenerationKind);
        Assert.Equal(recipe.Parts, PrintableRecipe.Read(shorter.RecipeJson!)!.Parts);
        byte[] source = Convert.FromBase64String(enlarged.StlBase64);
        byte[] revised = Convert.FromBase64String(shorter.StlBase64);
        Assert.Equal(source.Length, revised.Length);
        int faces = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(80, 4));
        Assert.Equal(faces, BinaryPrimitives.ReadInt32LittleEndian(revised.AsSpan(80, 4)));
        float min = float.MaxValue, max = float.MinValue;
        for (int face = 0; face < faces; face++)
            for (int vertex = 0; vertex < 3; vertex++)
            {
                int offset = 84 + 50 * face + 12 * (vertex + 1);
                Assert.True(source.AsSpan(offset, 8).SequenceEqual(revised.AsSpan(offset, 8)));
                float z = BinaryPrimitives.ReadSingleLittleEndian(revised.AsSpan(offset + 8, 4));
                min = Math.Min(min, z);
                max = Math.Max(max, z);
            }
        Assert.Equal(0f, min);
        Assert.InRange(max, 21.249f, 21.251f);
    }

    [Fact]
    public async Task Refuses_original_compression_and_never_treats_an_unbound_request_as_a_new_design()
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(Design, out var recipe, out _));
        var refused = await Local().ReviseHeightAsync("Make it 0.25 mm shorter", recipe!.Serialize(), default);
        Assert.Equal("not_printable", refused.ErrorCode);
        Assert.Empty(refused.StlBase64);
        var unbound = await Local().DesignAsync("Make it 2 mm shorter", default);
        Assert.Equal("revision_target_required", unbound.ErrorCode);
        Assert.Empty(unbound.StlBase64);
    }

    [Fact]
    public async Task Relative_height_preserves_an_exact_drilled_reference_and_its_verified_opening()
    {
        const string design = "Create a tilted phone stand for a phone 55 mm wide and 5 mm thick";
        var service = Local();
        Assert.True(PrintableReferenceTemplates.TryInterpret(design, out var reference, out _));
        var cutter = Assert.IsType<PrintablePart>(PrintableStlBuilder.PlanThroughHole(reference!.Parts, new(-16, -29), 5));
        var before = reference with { Parts = [..reference.Parts, cutter] };
        var original = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(before.Parts).Mesh);
        byte[] source = original.Stl;
        string digest = Convert.ToHexString(SHA256.HashData(source));
        const string taller = "Make it 2.25 mm taller";

        var raised = await service.ReviseBoundAsync(taller, before.Serialize(), digest, default);
        Assert.True(raised.ErrorCode == "", raised.Error);
        var after = PrintableRecipe.Read(raised.RecipeJson!)!;
        Assert.Equal(before.Parts, after.Parts);
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.Use, after.Use);
        byte[] revised = Convert.FromBase64String(raised.StlBase64);
        Assert.Equal(source.Length, revised.Length);
        int faces = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(80, 4));
        Assert.Equal(faces, BinaryPrimitives.ReadInt32LittleEndian(revised.AsSpan(80, 4)));
        float previousMax = 0, currentMin = float.MaxValue, currentMax = 0;
        for (int face = 0; face < faces; face++)
            for (int vertex = 0; vertex < 3; vertex++)
            {
                int offset = 84 + 50 * face + 12 * (vertex + 1);
                Assert.True(source.AsSpan(offset, 8).SequenceEqual(revised.AsSpan(offset, 8)));
                previousMax = Math.Max(previousMax, BinaryPrimitives.ReadSingleLittleEndian(source.AsSpan(offset + 8, 4)));
                float z = BinaryPrimitives.ReadSingleLittleEndian(revised.AsSpan(offset + 8, 4));
                currentMin = Math.Min(currentMin, z);
                currentMax = Math.Max(currentMax, z);
            }
        Assert.Equal(0f, currentMin);
        Assert.InRange(currentMax - previousMax, 2.249f, 2.251f);
        // A ray within the authored hole misses each mesh; a ray in the
        // surrounding stock still intersects each. XY vertices are unchanged.
        Assert.False(Hit(source, -16.12f, -28.89f));
        Assert.False(Hit(revised, -16.12f, -28.89f));
        Assert.True(Hit(source, -12.64f, -28.89f));
        Assert.True(Hit(revised, -12.64f, -28.89f));

        var noReceipt = await service.ReviseAsync(taller, before.Serialize(), default);
        Assert.Equal("revision_receipt_required", noReceipt.ErrorCode);
        Assert.Empty(noReceipt.StlBase64);
        var altered = before with { Parts = [..before.Parts[..^1], before.Parts[^1] with { Rz = 10 }] };
        var unauthored = await service.ReviseBoundAsync(taller, altered.Serialize(), digest, default);
        Assert.Equal("unsupported_revision", unauthored.ErrorCode);
        Assert.Empty(unauthored.StlBase64);

        bool Hit(byte[] mesh, float x, float y)
        {
            var point = new System.Numerics.Vector2(x, y) - original.WorldCenter;
            for (int face = 0; face < faces; face++)
            {
                int offset = 84 + 50 * face + 12;
                var a = Point(offset);
                var b = Point(offset + 12);
                var c = Point(offset + 24);
                float area = Cross(b - a, c - a);
                if (MathF.Abs(area) < 1e-8f) continue;
                float ab = Cross(b - a, point - a), bc = Cross(c - b, point - b), ca = Cross(a - c, point - c);
                if (area > 0 ? ab >= 0 && bc >= 0 && ca >= 0 : ab <= 0 && bc <= 0 && ca <= 0) return true;
            }
            return false;

            System.Numerics.Vector2 Point(int offset) =>
                new(BinaryPrimitives.ReadSingleLittleEndian(mesh.AsSpan(offset, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(mesh.AsSpan(offset + 4, 4)));
            static float Cross(System.Numerics.Vector2 a, System.Numerics.Vector2 b) => a.X * b.Y - a.Y * b.X;
        }
    }

    [Fact]
    public void Only_an_explicit_positive_amount_and_direction_is_a_supported_revision()
    {
        Assert.True(PrintableHoleRevision.IsSupportedRevision("Make this 2.01 mm shorter"));
        Assert.True(PrintableHoleRevision.IsSupportedRevision("Riduci l’altezza di 2,01 mm"));
        Assert.True(PrintableHeightRevision.TryRelativeHeightIncrease("Make it 2 mm taller", out double increase));
        Assert.Equal(2, increase);
        Assert.False(PrintableHeightRevision.TryRelativeHeightIncrease("Make it 2 mm shorter", out _));
        Assert.False(PrintableHoleRevision.IsSupportedRevision("Make it -2 mm shorter"));
        Assert.False(PrintableHoleRevision.IsSupportedRevision("Make it 2.001 mm shorter"));
        Assert.False(PrintableHoleRevision.IsSupportedRevision("Make it 2 mm shorter and add a hole"));
    }
}
