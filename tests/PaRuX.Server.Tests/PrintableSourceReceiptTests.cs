using System.Security.Cryptography;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableSourceReceiptTests
{
    private static PrintableDesignService Local() =>
        new((_, _) => throw new InvalidOperationException("A bound edit must not call a model."));

    [Theory]
    [InlineData("Make it taller")]
    [InlineData("Set height to 14 mm")]
    [InlineData("Add a centered 5 mm through hole")]
    [InlineData("Restore the original height")]
    public async Task Original_recipe_must_reproduce_the_selected_binary_before_a_revision(string prompt)
    {
        var source = new PrintableRecipe(PrintableRecipe.CurrentVersion, "Plate", "A test plate.",
            [new("add", "box", 0, 0, 0, 24, 21, 10)], 1.15);
        var other = source with { Parts = [source.Parts[0] with { Width = 26 }] };
        static string Hash(PrintableRecipe recipe) => Convert.ToHexString(SHA256.HashData(
            PrintableStlBuilder.Build(recipe.Parts, default, recipe.HeightScale).Mesh!.Stl));

        var service = Local();
        string sourceHash = Hash(source);
        var mismatched = await service.ReviseBoundAsync(prompt, other.Serialize(), sourceHash, default);
        Assert.Equal("revision_receipt_changed", mismatched.ErrorCode);
        Assert.Empty(mismatched.StlBase64);
        Assert.Null(mismatched.RecipeJson);
        var match = await service.ReviseBoundAsync(prompt, source.Serialize(), sourceHash.ToLowerInvariant(), default);
        Assert.Empty(match.ErrorCode);
        Assert.NotEmpty(match.StlBase64!);
        Assert.NotEqual(sourceHash, Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(match.StlBase64!))));
    }

    [Fact]
    public async Task Missing_or_noncanonical_receipt_and_cancel_never_open_the_edit_path()
    {
        var service = Local();
        foreach (string? receipt in new[] { null, "", new string('g', 64), new string('0', 65) })
        {
            var refused = await service.ReviseBoundAsync("Make it taller", "{}", receipt, default);
            Assert.Equal("revision_receipt_required", refused.ErrorCode);
            Assert.Empty(refused.StlBase64);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await service.ReviseBoundAsync("Make it taller", "{}", new string('a', 64), new(canceled: true)));
    }

    [Fact]
    public void The_desktop_supplies_the_verified_receipt_for_every_API_revision()
    {
        const string appPath = "src/PaRuX.App/Services/ChatSession.PrintableRevision.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, appPath))) root = root.Parent;
        Assert.NotNull(root);
        string app = File.ReadAllText(Path.Combine(root.FullName, appPath));
        Assert.Contains("VerifyGeneratedReceipt", app);
        Assert.Contains("DesignAsync(source.Instruction, ct,", app);
        Assert.Contains("source.Recipe, source.Sha256)", app);
        string core = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.Server/Program.cs"));
        Assert.Contains("designer.ReviseBoundAsync(request.Prompt, recipe, request.PreviousStlSha256, linked.Token)", core);
    }
}
