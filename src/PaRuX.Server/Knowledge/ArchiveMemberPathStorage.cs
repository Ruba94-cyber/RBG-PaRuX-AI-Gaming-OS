using System.Collections.Immutable;
using System.Text.Json;

namespace PaRuX.Server.Knowledge;

/// <summary>Bounded local representation; never reconstruct identities from rendered headings.</summary>
internal static class ArchiveMemberPathStorage
{
    private const int MaxEncodedCharacters = 16 * 1024;
    private const int MaxArchiveMemberDepth = 2;

    internal static string? Encode(ImmutableArray<string> parts) =>
        parts.IsDefaultOrEmpty || !Valid(parts) ? null : JsonSerializer.Serialize(parts);

    internal static ImmutableArray<string> Decode(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > MaxEncodedCharacters) return [];
        try
        {
            var parts = JsonSerializer.Deserialize<ImmutableArray<string>>(json);
            return !parts.IsDefaultOrEmpty && Valid(parts) ? parts : [];
        }
        catch (JsonException) { return []; }
    }

    private static bool Valid(ImmutableArray<string> parts) =>
        parts.Length <= MaxArchiveMemberDepth &&
        parts.All(name => name is { Length: > 0 and <= 1024 } &&
            string.Equals(ArchiveExtractor.Normalize(name), name, StringComparison.Ordinal));
}
