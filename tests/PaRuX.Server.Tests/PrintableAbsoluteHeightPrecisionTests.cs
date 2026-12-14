using System.Buffers.Binary;
using System.Security.Cryptography;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableAbsoluteHeightPrecisionTests
{
    [Theory]
    [InlineData("Set height to 12.01 mm", 12.01)]
    [InlineData("Imposta l’altezza a 11,99 mm", 11.99)]
    public async Task Verified_binary_source_can_move_by_one_hundredth_in_either_direction(string command, double height)
    {
        var (service, recipe, source) = Fixture();
        var result = await service.ReviseBoundAsync(command, recipe, Digest(source), default);
        Assert.True(result.ErrorCode == "", result.Error);
        Assert.Equal("deterministic_revision", result.GenerationKind);
        byte[] output = Convert.FromBase64String(result.StlBase64);
        Assert.InRange(Height(output), height - 0.001, height + 0.001);
        Assert.Equal(Math.Sign(height - 12), Math.Sign(Height(output) - Height(source)));
        Assert.Equal(PrintableRecipe.Read(recipe)!.Parts, PrintableRecipe.Read(result.RecipeJson!)!.Parts);

        var repeated = await service.ReviseBoundAsync(command, result.RecipeJson!, Digest(output), default);
        Assert.Equal("height_unchanged", repeated.ErrorCode);
        Assert.Empty(repeated.StlBase64);
    }

    [Fact]
    public async Task Fine_changes_require_exact_receipt_and_cannot_compress_stock()
    {
        var (service, recipe, source) = Fixture();
        var unbound = await service.ReviseHeightAsync("Set height to 12.01 mm", recipe, default);
        Assert.Equal("revision_receipt_required", unbound.ErrorCode);
        Assert.Empty(unbound.StlBase64);

        var mismatched = await service.ReviseBoundAsync("Set height to 12.01 mm", recipe, new string('0', 64), default);
        Assert.Equal("revision_receipt_changed", mismatched.ErrorCode);
        Assert.Empty(mismatched.StlBase64);

        var compressed = await service.ReviseBoundAsync("Set height to 11.59 mm", recipe, Digest(source), default);
        Assert.Equal("not_printable", compressed.ErrorCode);
        Assert.Empty(compressed.StlBase64);
    }

    [Fact]
    public async Task Nominal_stock_height_restores_the_exact_reference_bytes()
    {
        var (service, recipe, source) = Fixture();
        var result = await service.ReviseBoundAsync("Set height to 11.60 mm", recipe, Digest(source), default);
        Assert.True(result.ErrorCode == "", result.Error);
        var stock = PrintableRecipe.Read(recipe)! with { HeightScale = 1 };
        Assert.Equal(stock.Serialize(), result.RecipeJson);
        Assert.Equal(Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(stock.Parts).Mesh).Stl,
            Convert.FromBase64String(result.StlBase64));
    }

    private static (PrintableDesignService Service, string Recipe, byte[] Stl) Fixture()
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret("Create a cable clip for a 5 mm cable", out var original, out _));
        var stock = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(original!.Parts).Mesh);
        var raised = original with { HeightScale = 12d / stock.UnscaledHeightMm };
        var output = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(raised.Parts, heightScale: raised.HeightScale).Mesh).Stl;
        Assert.InRange(Height(output), 11.999, 12.001);
        return (new((_, _) => throw new InvalidOperationException("A deterministic edit cannot call a model.")),
            raised.Serialize(), output);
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
