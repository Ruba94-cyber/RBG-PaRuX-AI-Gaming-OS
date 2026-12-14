using System.Buffers.Binary;
using System.Security.Cryptography;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableRelativeHeightRoundTripTests
{
    [Theory]
    [InlineData(false, "Make it 0.02 mm taller", "Make it 0.02 mm shorter", 0.02)]
    [InlineData(true, "Alzalo di 0,04 mm", "Abbassalo di 0,04 mm", 0.04)]
    public async Task Opposite_relative_edits_restore_the_exact_source_geometry(
        bool drilledStand, string raise, string lower, double delta)
    {
        string prompt = drilledStand ? "Create a tilted phone stand for a phone 55 mm wide and 5 mm thick"
            : "Create a cable clip for a 5 mm cable";
        Assert.True(PrintableReferenceTemplates.TryInterpret(prompt, out var parsed, out _));
        var before = Assert.IsType<PrintableRecipe>(parsed);
        if (drilledStand)
        {
            var cutter = Assert.IsType<PrintablePart>(PrintableStlBuilder.PlanThroughHole(before.Parts, new(-16, -29), 5));
            before = before with { Parts = [.. before.Parts, cutter] };
        }
        var original = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(before.Parts).Mesh);
        var service = new PrintableDesignService((_, _) => throw new InvalidOperationException("A deterministic edit cannot call a model."));

        var raised = await service.ReviseBoundAsync(raise, before.Serialize(), Digest(original.Stl), default);
        Assert.True(raised.ErrorCode == "", raised.Error);
        byte[] raisedBytes = Convert.FromBase64String(raised.StlBase64);
        Assert.NotEqual(original.Stl, raisedBytes);
        Assert.InRange(Height(raisedBytes) - Height(original.Stl), delta - 0.001, delta + 0.001);

        var restored = await service.ReviseBoundAsync(lower, raised.RecipeJson!, Digest(raisedBytes), default);
        Assert.True(restored.ErrorCode == "", restored.Error);
        Assert.Equal("deterministic_revision", restored.GenerationKind);
        Assert.Equal(before.Serialize(), restored.RecipeJson);
        Assert.Equal(original.Stl, Convert.FromBase64String(restored.StlBase64));

        if (!drilledStand)
        {
            var compression = await service.ReviseBoundAsync("Make it 0.03 mm shorter", raised.RecipeJson!,
                Digest(raisedBytes), default);
            Assert.Equal("not_printable", compression.ErrorCode);
            Assert.Empty(compression.StlBase64);

            var wrongSource = await service.ReviseBoundAsync(lower, raised.RecipeJson!, Digest(original.Stl), default);
            Assert.Equal("revision_receipt_changed", wrongSource.ErrorCode);
            Assert.Empty(wrongSource.StlBase64);
        }
    }

    private static string Digest(byte[] stl) => Convert.ToHexString(SHA256.HashData(stl));

    private static float Height(byte[] stl)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(stl.AsSpan(80, 4));
        float min = float.MaxValue, max = float.MinValue;
        for (int face = 0; face < count; ++face)
        for (int vertex = 0; vertex < 3; ++vertex)
        {
            float z = BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(104 + 50 * face + 12 * vertex, 4));
            min = Math.Min(min, z);
            max = Math.Max(max, z);
        }
        Assert.Equal(0f, min);
        return max;
    }
}
