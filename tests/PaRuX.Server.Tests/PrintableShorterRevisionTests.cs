using System.Buffers.Binary;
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
