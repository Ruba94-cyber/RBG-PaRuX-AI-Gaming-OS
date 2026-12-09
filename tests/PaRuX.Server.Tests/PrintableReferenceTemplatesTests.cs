using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableReferenceTemplatesTests
{
    [Fact]
    public async Task Cable_clip_builds_a_manifold_recipe_with_a_narrow_opening_and_cable_clearance()
    {
        var noModel = new PrintableDesignService((_, _) => throw new InvalidOperationException("The explicit template is local geometry."));
        PrintableModelResponse result = await noModel.DesignAsync("Crea una clip per un cavo da 5 mm", default);
        Assert.Equal(string.Empty, result.ErrorCode);
        Assert.Equal("reference_template", result.GenerationKind);
        Assert.Empty(result.ModelFile);
        Assert.Equal(new GoalResearchDesignObservation("reference_template"), result.DesignObservation);
        Assert.NotEmpty(result.StlBase64);
        var recipe = PrintableRecipe.Read(result.RecipeJson!);
        Assert.NotNull(recipe);
        Assert.Equal(3, recipe.Parts.Length);
        Assert.Equal("cylinder_y", recipe.Parts[1].Shape);
        Assert.Equal(5.6, recipe.Parts[1].Width, 8);
        Assert.Equal(3.75, recipe.Parts[2].Width, 8);
        Assert.InRange(result.WidthMm, 11.4, 11.8);
        Assert.InRange(result.DepthMm, 11.8, 12.2);
        Assert.True(result.VolumeCm3 > 0);
    }

    [Fact]
    public async Task Phone_stand_builds_one_connected_mesh_with_flat_base_tilted_back_and_lip()
    {
        var noModel = new PrintableDesignService((_, _) => throw new InvalidOperationException("The explicit template is local geometry."));
        PrintableModelResponse result = await noModel.DesignAsync(
            "Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", default);
        Assert.Equal(string.Empty, result.ErrorCode);
        Assert.Equal("reference_template", result.GenerationKind);
        var recipe = PrintableRecipe.Read(result.RecipeJson!);
        Assert.NotNull(recipe);
        Assert.Equal(3, recipe.Parts.Length);
        Assert.Equal(0d, recipe.Parts[0].Z);
        Assert.Equal(-20d, recipe.Parts[1].Rx);
        Assert.True(recipe.Parts[2].Y < recipe.Parts[1].Y);
        Assert.InRange(result.WidthMm, 81.8, 82.2);
        Assert.InRange(result.DepthMm, 77.8, 78.2);
        Assert.InRange(result.HeightMm, 50, 70);
        Assert.NotEmpty(result.StlBase64);
    }

    [Theory]
    [InlineData("Create a cable clip for a 40 mm cable")]
    [InlineData("Crea un supporto inclinato per un telefono largo 150 mm e spesso 8 mm")]
    public async Task Explicit_out_of_scope_dimensions_do_not_fall_back_to_the_model(string prompt)
    {
        var noModel = new PrintableDesignService((_, _) => throw new InvalidOperationException("Invalid dimensions are refused."));
        var result = await noModel.DesignAsync(prompt, default);
        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Empty(result.StlBase64);
    }

    [Fact]
    public async Task Successful_recipe_keeps_only_the_route_of_the_attempt_that_built_it()
    {
        const string recipe = """
            {"title":"Spacer","use":"Holds objects apart","parts":[{"op":"add","shape":"box",
            "x":0,"y":0,"z":0,"width":10,"depth":10,"height":3,"rx":0,"ry":0,"rz":0}]}
            """;
        int calls = 0;
        var service = new PrintableDesignService((_, _) =>
            Task.FromResult<PaRuX.Server.Workflow.GoalResearchStageOutput?>(++calls == 1
                ? new("invalid json", "discarded.gguf", "coding", false, "text-vulkan")
                : new(recipe, "observed.gguf", "standard", true, "text-cuda")));
        var result = await service.DesignAsync("Create a workshop spacer", default);
        Assert.Equal(2, calls);
        Assert.Equal(string.Empty, result.ErrorCode);
        Assert.Equal(new GoalResearchDesignObservation("local_model", "observed.gguf", true,
            new("coding", "standard", "text-cuda")), result.DesignObservation);
    }

    [Fact]
    public async Task A_general_request_remains_a_model_task()
    {
        int calls = 0;
        var service = new PrintableDesignService((_, _) =>
        {
            calls++;
            return Task.FromResult<PaRuX.Server.Workflow.GoalResearchStageOutput?>(null);
        });
        var result = await service.DesignAsync("Design a two-slot phone stand with an integrated cable tray", default);
        Assert.Equal("model_unavailable", result.ErrorCode);
        Assert.Equal(1, calls);
    }
}
