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
