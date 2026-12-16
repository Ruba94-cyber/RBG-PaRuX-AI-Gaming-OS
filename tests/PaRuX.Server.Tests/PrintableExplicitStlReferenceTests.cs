using System.Buffers.Binary;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableExplicitStlReferenceTests
{
    [Theory]
    [InlineData("Create an STL for a cable clip for a 5 mm cable", "Create a cable clip for a 5 mm cable", "Set height to 21.23 mm", 21.23)]
    [InlineData("Crea un file STL per una clip per un cavo da 5,5 mm", "Crea una clip per un cavo da 5,5 mm", "Imposta l’altezza a 21,23 mm", 21.23)]
    [InlineData("Create an STL for a tilted phone stand for a phone 55 mm wide and 5 mm thick", "Create a tilted phone stand for a phone 55 mm wide and 5 mm thick", "Set height to 84.27 mm", 84.27)]
    [InlineData("Crea un file STL per un supporto inclinato per un telefono largo 55,5 mm e spesso 5,5 mm", "Crea un supporto inclinato per un telefono largo 55,5 mm e spesso 5,5 mm", "Imposta l’altezza a 84,27 mm", 84.27)]
    public async Task Explicit_stl_wording_uses_the_same_editable_geometry(string prompt, string canonical,
        string revision, double targetHeight)
    {
        int modelCalls = 0;
        var service = new PrintableDesignService((_, _) =>
        {
            modelCalls++;
            return Task.FromResult<PaRuX.Server.Workflow.GoalResearchStageOutput?>(null);
        });
        var result = await service.DesignAsync(prompt, default);
        Assert.Equal("reference_template", result.GenerationKind);
        Assert.Equal(string.Empty, result.ErrorCode);
        Assert.Empty(result.ModelFile);

        Assert.True(PrintableReferenceTemplates.TryInterpret(canonical, out var recipe, out _));
        Assert.NotNull(recipe);
        Assert.Equal(recipe.Serialize(), result.RecipeJson);
        var original = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(recipe.Parts).Mesh);
        byte[] source = Convert.FromBase64String(result.StlBase64);
        Assert.Equal(original.Stl, source);

        var copy = await service.ReviseHeightAsync(revision, result.RecipeJson!, default);
        Assert.Equal("deterministic_revision", copy.GenerationKind);
        Assert.Equal(recipe.Parts, PrintableRecipe.Read(copy.RecipeJson!)!.Parts);
        byte[] revised = Convert.FromBase64String(copy.StlBase64);
        Assert.Equal(source.Length, revised.Length);
        float min = float.MaxValue, max = float.MinValue;
        int faces = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(80, 4));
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
        Assert.InRange(max - (double)min, targetHeight - 0.001, targetHeight + 0.001);
        Assert.Equal(0, modelCalls);
    }

    [Theory]
    [InlineData("Create an STL for a cable clip for a 40 mm cable")]
    [InlineData("Crea un file STL per un supporto inclinato per un telefono largo 150 mm e spesso 8 mm")]
    public async Task Explicit_stl_words_do_not_let_out_of_range_sizes_fall_through(string prompt)
    {
        var service = new PrintableDesignService((_, _) => throw new InvalidOperationException("The template must refuse the dimensions."));
        var result = await service.DesignAsync(prompt, default);
        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Empty(result.StlBase64);
    }

    [Theory]
    [InlineData("How do I create an STL for a cable clip for a 5 mm cable?")]
    [InlineData("Create an STL for a cable clip for a 5 mm cable with two screw mounts")]
    [InlineData("Crea un file STL per un supporto inclinato per un telefono largo 55 mm e spesso 5 mm con due fessure")]
    [InlineData("Create an STL for a cable clip for a 5 mm cable\nwith two slots")]
    public void Explicit_stl_words_do_not_discard_qualifiers_or_questions(string prompt) =>
        Assert.False(PrintableReferencePhrasing.TryParse(prompt, out _));
}
