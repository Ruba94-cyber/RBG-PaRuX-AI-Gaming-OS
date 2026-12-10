using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableRestoreHeightTests
{
    private static PrintableDesignService Local() =>
        new((_, _) => throw new InvalidOperationException("The local geometry reset must not call a model."));

    [Fact]
    public async Task Resets_a_reference_clip_to_exact_original_bytes_after_multiple_height_changes()
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret("Create a cable clip for a 5 mm cable", out var recipe, out _));
        var unscaled = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(recipe!.Parts).Mesh);
        var taller = await Local().ReviseAsync("Make it taller", recipe.Serialize(), default);
        Assert.Equal("", taller.ErrorCode);
        var tallerAgain = await Local().ReviseAsync("Make it taller", taller.RecipeJson!, default);
        Assert.Equal("", tallerAgain.ErrorCode);
        var restored = await Local().ReviseAsync("Restore the original height", tallerAgain.RecipeJson!, default);
        Assert.Equal("", restored.ErrorCode);
        Assert.Equal("deterministic_revision", restored.GenerationKind);
        Assert.Equal(unscaled.Stl, Convert.FromBase64String(restored.StlBase64));
        Assert.Equal((unscaled.WidthMm, unscaled.DepthMm, unscaled.HeightMm), (restored.WidthMm, restored.DepthMm, restored.HeightMm));
        Assert.Equal(1d, PrintableRecipe.Read(restored.RecipeJson!)!.HeightScale);
    }

    [Fact]
    public async Task Resets_only_height_of_current_recipe_and_does_not_discard_a_later_bore()
    {
        var raised = new PrintableRecipe(1, "Benign mounting plate", "", [new("add", "box", 3, -4, 0, 27, 21, 5)], 1.10);
        var bored = await Local().ReviseAsync("Add a centered 5 mm through hole", raised.Serialize(), default);
        Assert.Equal("", bored.ErrorCode);
        var current = PrintableRecipe.Read(bored.RecipeJson!)!;
        var reset = await Local().ReviseAsync("Ripristina l’altezza iniziale", bored.RecipeJson!, default);
        Assert.Equal("", reset.ErrorCode);
        var after = PrintableRecipe.Read(reset.RecipeJson!)!;
        Assert.Equal(current.Parts, after.Parts);
        Assert.Equal("cut", after.Parts[^1].Op);
        Assert.Equal("cylinder_z", after.Parts[^1].Shape);
        Assert.Equal(5d, after.Parts[^1].Width);
        Assert.Equal((bored.WidthMm, bored.DepthMm), (reset.WidthMm, reset.DepthMm));
        Assert.Equal(Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(current.Parts).Mesh).Stl,
            Convert.FromBase64String(reset.StlBase64));
    }

    [Fact]
    public async Task Missing_target_noop_and_ambiguous_request_never_create_a_copy()
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret("Create a cable clip for a 5 mm cable", out var recipe, out _));
        Assert.True(PrintableHoleRevision.IsSupportedRevision("Restore the original height"));
        Assert.False(PrintableHoleRevision.IsSupportedRevision("Restore the original height and add a hole"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Local().ReviseAsync(
            "Restore the original height", recipe!.Serialize(), cts.Token));
        var missing = await Local().DesignAsync("Restore the original height", default);
        Assert.Equal("revision_target_required", missing.ErrorCode);
        Assert.Empty(missing.StlBase64);
        var noop = await Local().ReviseAsync("Restore the original height", recipe!.Serialize(), default);
        Assert.Equal("height_unchanged", noop.ErrorCode);
        Assert.Empty(noop.StlBase64);
    }
}
