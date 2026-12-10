using System.Buffers.Binary;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableExactExtentTests
{
    [Theory]
    [InlineData("Create a cable clip for a 5 mm cable", "Set height to 21.23 mm", 21.23)]
    [InlineData("Crea un supporto inclinato per un telefono largo 72,5 mm e spesso 8,5 mm", "Imposta l’altezza a 84,27 mm", 84.27)]
    public async Task Exact_two_decimal_height_is_verified_on_the_from_chat_binary_mesh_not_its_rounded_label(
        string design, string instruction, double millimetres)
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(design, out PrintableRecipe? originalRecipe, out _));
        Assert.NotNull(originalRecipe);
        string recipe = originalRecipe.Serialize();
        var original = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(originalRecipe.Parts).Mesh);
        byte[] source = original.Stl.ToArray();
        var designer = new PrintableDesignService((_, _) => throw new InvalidOperationException("The model is not used."));
        var revised = await designer.ReviseHeightAsync(instruction, recipe, default);
        Assert.Equal("", revised.ErrorCode);
        Assert.Equal("deterministic_revision", revised.GenerationKind);
        Assert.Equal(originalRecipe.Parts, PrintableRecipe.Read(revised.RecipeJson!)!.Parts);

        byte[] output = Convert.FromBase64String(revised.StlBase64);
        Assert.Equal(source.Length, output.Length);
        Assert.Equal(source, original.Stl);
        int faces = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(80, 4));
        Assert.Equal(faces, BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(80, 4)));
        float min = float.MaxValue, max = float.MinValue;
        for (int face = 0; face < faces; face++)
            for (int vertex = 0; vertex < 3; vertex++)
            {
                int offset = 84 + 50 * face + 12 * (vertex + 1);
                Assert.True(source.AsSpan(offset, 8).SequenceEqual(output.AsSpan(offset, 8)));
                float z = BinaryPrimitives.ReadSingleLittleEndian(output.AsSpan(offset + 8, 4));
                min = Math.Min(min, z);
                max = Math.Max(max, z);
            }
        Assert.Equal(0f, min);
        Assert.InRange((double)max - min, millimetres - 0.001, millimetres + 0.001);

        var repeated = await designer.ReviseHeightAsync(instruction, revised.RecipeJson!, default);
        Assert.Equal("height_unchanged", repeated.ErrorCode);
        Assert.Empty(repeated.StlBase64);
    }
}
