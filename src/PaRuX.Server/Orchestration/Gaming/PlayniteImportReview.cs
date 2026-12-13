using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>Stable batch receipt for already translated importable rows. It is not a token,
/// file identity, revalidation of a game executable, or additional authority to import.</summary>
internal static class PlayniteImportReview
{
    private const int MaximumReviewCharacters = 4 * 1024 * 1024;

    internal static bool Matches(IReadOnlyList<PlayniteImportGame> games, string? receipt) =>
        PlayniteReviewedImportRequest.IsCanonicalReceipt(receipt)
        && string.Equals(receipt, Create(games), StringComparison.Ordinal);

    internal static string? Create(IReadOnlyList<PlayniteImportGame> games)
    {
        if (games.Count is 0 or > PlayniteReviewedLibraryPreview.MaximumGames) return null;
        var eligible = games.Where(game => game.Importable).ToArray();
        if (eligible.Length == 0) return null;
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int remaining = MaximumReviewCharacters;
        using var sha = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true);
        writer.Write("parux-playnite-reviewed-import-v1");
        writer.Write(eligible.Length);
        try
        {
            foreach (PlayniteImportGame game in eligible)
            {
                if (game.Id.Length is 0 or > 256 || !identities.Add(game.Id)) return null;
                string[] fields = [game.Id, game.Name, game.Platform, game.Kind, game.ExecutablePath, game.Arguments,
                    game.WorkingDirectory, game.EmulatorId, game.GameFilePath, game.CoverPath];
                foreach (string field in fields)
                {
                    if (field.Length > remaining) return null;
                    remaining -= field.Length;
                    writer.Write(field);
                }
                writer.Write(game.Favorite);
                writer.Write(game.Hidden);
                writer.Write(game.PlaySeconds);
                writer.Write(game.LastPlayedUtc.HasValue);
                if (game.LastPlayedUtc is { } time)
                {
                    writer.Write(time.Ticks);
                    writer.Write((byte)time.Kind);
                }
            }
        }
        catch (EncoderFallbackException) { return null; }
        writer.Flush();
        stream.FlushFinalBlock();
        return Convert.ToHexStringLower(sha.Hash!);
    }
}
