using System.Security.Cryptography;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableRemoveBoreTests
{
    private const string Remove = "Remove the last added through hole";
    private const string Stand = "Create a tilted phone stand for a phone 72 mm wide and 8 mm thick";
    private const string Clip = "Create a cable clip for a 5 mm cable";

    private static PrintableDesignService Local() =>
        new((_, _) => throw new InvalidOperationException("A deterministic bore undo must not call a model."));

    [Fact]
    public async Task Undo_makes_the_exact_previous_stand_with_one_hole_and_the_same_height_scale()
    {
        var service = Local();
        var raised = Reference(Stand) with { HeightScale = 1.10 };
        var first = await service.ReviseAsync("Add a 5 mm through hole at X=-16 Y=-25 mm", raised.Serialize(), default);
        Assert.True(first.ErrorCode == "", first.Error);
        var second = await service.ReviseAsync("Add a 5 mm through hole at X=16 Y=-25 mm", first.RecipeJson!, default);
        Assert.True(second.ErrorCode == "", second.Error);
        Assert.NotEqual(first.StlBase64, second.StlBase64);
        var wrongReceipt = await service.ReviseAsync(Remove, second.RecipeJson!, default, Digest(first));
        Assert.Equal("hole_undo_receipt_changed", wrongReceipt.ErrorCode);
        Assert.Empty(wrongReceipt.StlBase64);
        var undo = await service.ReviseAsync(Remove, second.RecipeJson!, default, Digest(second));
        Assert.True(undo.ErrorCode == "", undo.Error);
        Assert.Equal("deterministic_revision", undo.GenerationKind);
        Assert.Equal(first.StlBase64, undo.StlBase64);
        Assert.Equal(first.RecipeJson, undo.RecipeJson);
        Assert.Equal(1.10, PrintableRecipe.Read(undo.RecipeJson!)!.HeightScale);
        Assert.Equal((second.WidthMm, second.DepthMm, second.HeightMm), (undo.WidthMm, undo.DepthMm, undo.HeightMm));
        Assert.True(undo.VolumeCm3 > second.VolumeCm3);
        Assert.Equal(5, PrintableRecipe.Read(second.RecipeJson!)!.Parts.Length);
    }

    [Fact]
    public async Task No_bore_clip_title_only_mismatch_and_altered_cutter_never_emit_a_copy()
    {
        var stand = Reference(Stand);
        var service = Local();
        var valid = PrintableStlBuilder.PlanThroughHole(stand.Parts, new(-16, -29), 5)!;
        Assert.NotNull(valid);
        foreach (var bad in new[]
        {
            Reference(Clip), stand,
            stand with { Parts = [..stand.Parts, valid with { Rz = 10 }] },
            stand with { Parts = [..stand.Parts, valid with { Z = 0 }] },
            stand with { Parts = [stand.Parts[0] with { Width = 80 }, .. stand.Parts[1..], valid] }
        })
        {
            var refused = await service.ReviseAsync(Remove, bad.Serialize(), default, new string('a', 64));
            Assert.Equal("hole_undo_unavailable", refused.ErrorCode);
            Assert.Empty(refused.StlBase64);
        }
    }

    [Fact]
    public async Task Missing_target_invalid_recipe_and_cancellation_fail_without_a_model()
    {
        var service = Local();
        var missing = await service.DesignAsync(Remove, default);
        Assert.Equal("revision_target_required", missing.ErrorCode);
        Assert.Empty(missing.StlBase64);
        var noReceipt = await service.ReviseAsync(Remove, Reference(Stand).Serialize(), default);
        Assert.Equal("hole_undo_receipt_required", noReceipt.ErrorCode);
        Assert.Empty(noReceipt.StlBase64);
        var invalid = await service.ReviseAsync(Remove, "{}", default, new string('a', 64));
        Assert.Equal("invalid_recipe", invalid.ErrorCode);
        Assert.Empty(invalid.StlBase64);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ReviseAsync(Remove, Reference(Stand).Serialize(), new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Command_is_explicit_bilingual_and_cannot_parse_as_a_new_bore()
    {
        Assert.True(PrintableHoleRevision.IsSupportedRevision(Remove));
        Assert.True(PrintableHoleRevision.IsRemoveLatestBore("Rimuovi l’ultimo foro passante aggiunto."));
        Assert.False(PrintableHoleRevision.IsRemoveLatestBore(Remove + " and resize the STL"));
        Assert.False(PrintableHoleRevision.IsRemoveLatestBore(Remove + "\n"));
        Assert.False(PrintableHoleRevision.TryParse(Remove, out _));
    }

    private static string Digest(PrintableModelResponse result) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(result.StlBase64)));

    private static PrintableRecipe Reference(string prompt)
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(prompt, out var recipe, out _));
        return Assert.IsType<PrintableRecipe>(recipe);
    }
}
