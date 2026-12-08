using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>V1 keeps the original CSG plus an orthogonal output Z scale. Stretching the final
/// world-space mesh preserves XY and every sloped/hollow feature without approximating a rotated
/// primitive or asking a model to rebuild it. Only numbers and recognized primitives reach meshing.</summary>
internal sealed record PrintableRecipe(
    int Version, string Title, string Use, PrintablePart[] Parts, double HeightScale)
{
    internal const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    internal string Serialize()
    {
        string json = JsonSerializer.Serialize(this, Options);
        if (json.Length > PrintableHeightRevision.MaximumRecipeCharacters)
            throw new InvalidDataException("The generated geometry exceeded its recipe limit.");
        return json;
    }

    internal static PrintableRecipe? Read(string json)
    {
        if (json.Length is 0 or > PrintableHeightRevision.MaximumRecipeCharacters) return null;
        try
        {
            var recipe = JsonSerializer.Deserialize<PrintableRecipe>(json, Options);
            if (recipe is not { Version: CurrentVersion, Title.Length: > 0 and <= 80,
                    Use.Length: <= 300, Parts.Length: > 0 and <= PrintableStlBuilder.MaximumParts }
                || string.IsNullOrWhiteSpace(recipe.Title) || !double.IsFinite(recipe.HeightScale)
                || recipe.HeightScale is < 1 or > PrintableStlBuilder.MaximumHeightScale)
                return null;
            // Build owns validation of every primitive and its bounds before any grid allocation.
            return recipe;
        }
        catch (JsonException) { return null; }
    }
}
