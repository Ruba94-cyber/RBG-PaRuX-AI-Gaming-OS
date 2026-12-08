using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableHoleRevisionTests
{
    private static PrintablePart Plate() => new("add", "box", 3, -4, 0, 27, 21, 5);
    private static PrintableDesignService NoModel() =>
        new((_, _) => throw new InvalidOperationException("The model must not be used by a revision."));

    [Fact]
    public async Task Centered_five_millimetre_bore_keeps_prior_csg_dimensions_and_removes_expected_material()
    {
        PrintablePart plate = Plate(), extra = new("add", "box", 12, 0, 0, 5, 5, 12);
        var original = new PrintableRecipe(1, "Fixture", "", [plate, extra], 1.10);
        var (baseMesh, _) = PrintableStlBuilder.Build(original.Parts, heightScale: original.HeightScale);
        Assert.NotNull(baseMesh);
        var edited = await NoModel().ReviseAsync("Aggiungi un foro passante centrato da 5 mm", original.Serialize(), default);
        Assert.Equal(string.Empty, edited.ErrorCode);
        var revised = PrintableRecipe.Read(edited.RecipeJson!);
        Assert.NotNull(revised);
        Assert.Equal(3, revised.Parts.Length);
        Assert.Equal(plate, revised.Parts[0]);
        Assert.Equal(extra, revised.Parts[1]);
        Assert.Equal(original.HeightScale, revised.HeightScale);
        var hole = revised.Parts[2];
        Assert.Equal("cut", hole.Op);
        Assert.Equal("cylinder_z", hole.Shape);
        Assert.Equal(5d, hole.Width);
        Assert.Equal(5d, hole.Depth);
        Assert.InRange(hole.X, 2.8, 3.2);
        Assert.InRange(hole.Y, -4.2, -3.8);
        Assert.Equal(baseMesh.WidthMm, edited.WidthMm);
        Assert.Equal(baseMesh.DepthMm, edited.DepthMm);
        Assert.Equal(baseMesh.HeightMm, edited.HeightMm);
        Assert.True(edited.VolumeCm3 < baseMesh.VolumeCm3);
        Assert.Equal(2, original.Parts.Length);

        // A no-op candidate can never pass the postcondition even if its topology is sound.
        Assert.False(PrintableBoreEvidence.Confirms(baseMesh, baseMesh, 5, 5.5, default));
        var wrongShape = baseMesh with { VolumeMm3 = baseMesh.VolumeMm3 - Math.PI * 2.5 * 2.5 * 5.5 };
        Assert.False(PrintableBoreEvidence.Confirms(baseMesh, wrongShape, 5, 5.5, default)); // Missing emitted opening.
    }

    [Fact]
    public async Task An_offset_bore_preserves_prior_recipe_and_is_verified_only_at_requested_xy()
    {
        PrintablePart plate = Plate();
        var original = new PrintableRecipe(1, "Fixture", "", [plate], 1.10);
        var (before, _) = PrintableStlBuilder.Build(original.Parts, heightScale: original.HeightScale);
        Assert.NotNull(before);
        var response = await NoModel().ReviseAsync("Aggiungi un foro passante da 5 mm a X=-6 Y=3 mm",
            original.Serialize(), default);

        Assert.Equal(string.Empty, response.ErrorCode);
        var revised = PrintableRecipe.Read(response.RecipeJson!);
        Assert.NotNull(revised);
        Assert.Single(original.Parts);
        Assert.Equal(plate, revised.Parts[0]);
        Assert.Equal(original.HeightScale, revised.HeightScale);
        var at = before.WorldCenter + new System.Numerics.Vector2(-6, 3);
        Assert.Equal((double)at.X, revised.Parts[1].X);
        Assert.Equal((double)at.Y, revised.Parts[1].Y);
        var (after, _) = PrintableStlBuilder.Build(revised.Parts, heightScale: revised.HeightScale);
        Assert.NotNull(after);
        Assert.True(PrintableBoreEvidence.Confirms(before, after, at, 5, 5.5, default));
        Assert.False(PrintableBoreEvidence.Confirms(before, after, 5, 5.5, default));
    }

    [Fact]
    public async Task The_requested_offset_can_never_break_out_of_the_stock()
    {
        var original = new PrintableRecipe(1, "Fixture", "", [Plate()], 1);
        var refused = await NoModel().ReviseAsync("Add a 5 mm through hole at X=12 Y=0 mm",
            original.Serialize(), default);
        Assert.Equal("hole_position_required", refused.ErrorCode);
        Assert.Null(refused.RecipeJson);
        Assert.Empty(refused.StlBase64);
    }

    [Theory]
    [InlineData("Add a 5 mm through hole at X=-6 Y=+3 mm", 5, -6, 3)]
    [InlineData("Aggiungi un foro passante da 5,5 mm a X=2,5 Y=-3,1 mm", 5.5, 2.5, -3.1)]
    public void The_offset_grammar_preserves_signed_model_relative_millimetres(
        string instruction, double diameter, double x, double y)
    {
        Assert.True(PrintableHoleRevision.TryParse(instruction, out var placement));
        Assert.Equal(new PrintableHolePlacement(diameter, x, y), placement);
    }

    [Theory]
    [InlineData("Add a 5 mm through hole at X=-6 mm")]
    [InlineData("Add a 5 mm through hole at X=-91 Y=3 mm")]
    [InlineData("Add a 5 mm through hole at X=-6 Y=3 cm")]
    [InlineData("Add a 5 mm through hole at X=-6 Y=3 mm and make it taller")]
    public void Offset_placement_cannot_be_incomplete_or_compound(string instruction) =>
        Assert.False(PrintableHoleRevision.TryParse(instruction, out _));

    [Theory]
    [InlineData("prior-cut")]
    [InlineData("multi-layer")]
    [InlineData("not-enough-wall")]
    [InlineData("no-flat-stock")]
    public async Task Ambiguous_or_unsupported_center_creates_no_new_design(string kind)
    {
        PrintablePart plate = Plate();
        var parts = kind switch
        {
            "prior-cut" => new[] { plate, new PrintablePart("cut", "cylinder_z", 3, -4, -1, 4, 4, 7) },
            "multi-layer" => new[] { plate, new PrintablePart("add", "box", 3, -4, 2, 8, 8, 8) },
            "not-enough-wall" => new[] { plate with { Width = 8 } },
            _ => new[] { plate with { Shape = "cylinder_z" } }
        };
        var original = new PrintableRecipe(1, "Fixture", "", parts, 1);
        var result = await NoModel().ReviseAsync("Add a centered 5 mm through hole", original.Serialize(), default);
        Assert.Equal("hole_position_required", result.ErrorCode);
        Assert.Null(result.RecipeJson);
        Assert.Empty(result.StlBase64);
    }

    [Theory]
    [InlineData("Add a centered 5 mm through hole", 5)]
    [InlineData("Add a centred 5.5 mm through-hole.", 5.5)]
    [InlineData("Aggiungi un foro passante centrato da 5,5 mm", 5.5)]
    public void The_intent_requires_explicit_placement_and_uses_invariant_units(string instruction, double diameter)
    {
        Assert.True(PrintableHoleRevision.TryDiameter(instruction, out double parsed));
        Assert.Equal(diameter, parsed);
    }

    [Theory]
    [InlineData("Add a 5 mm hole")]
    [InlineData("Aggiungi un foro da 5 mm")]
    [InlineData("Add a centered 50 mm through hole")]
    [InlineData("Add a centered 5 mm through hole and make it taller")]
    [InlineData("Add a centered 2 mm through hole")]
    public void Unclear_or_out_of_range_bore_never_guesses(string instruction) =>
        Assert.False(PrintableHoleRevision.TryDiameter(instruction, out _));

    [Fact]
    public void The_hole_ray_gate_is_cancellable()
    {
        var (mesh, _) = PrintableStlBuilder.Build([Plate()]);
        Assert.NotNull(mesh);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => PrintableBoreEvidence.Confirms(mesh,
            mesh with { VolumeMm3 = mesh.VolumeMm3 - Math.PI * 2.5 * 2.5 * 5 }, 5, 5, cts.Token));
    }
}
