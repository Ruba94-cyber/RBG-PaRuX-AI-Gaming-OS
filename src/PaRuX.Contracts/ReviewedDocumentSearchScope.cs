using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Contracts;

/// <summary>Wire commitment to an exact displayed folder registration; not an access token.</summary>
public static class ReviewedDocumentSearchScope
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsCanonicalFingerprint(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static string? Fingerprint(string id, string folderPath, DateTime addedUtc)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 200 || id.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(folderPath) || folderPath.Length > 32767 || folderPath.Any(char.IsControl)
            || addedUtc.Kind != DateTimeKind.Utc || addedUtc == DateTime.MinValue) return null;
        try
        {
            using var bytes = new MemoryStream();
            using (var writer = new BinaryWriter(bytes, StrictUtf8, leaveOpen: true))
            {
                writer.Write("parux-reviewed-document-search-v1");
                writer.Write(id);
                writer.Write(folderPath);
                writer.Write(addedUtc.Ticks);
            }
            return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length))).ToLowerInvariant();
        }
        catch (EncoderFallbackException) { return null; }
    }
}

public sealed record ReviewedDocumentSearchRequest(string? SourceId, string? Registration, string? Query, string? Mode, int Limit);

public sealed record ReviewedDocumentIndexProof(string? Registration, string? StateStamp);
public sealed record ReviewedDocumentIndexReceipt(string? Registration, Guid Revision);

public sealed record ReviewedDocumentIndexControl(ReviewedDocumentIndexProof? Review, Guid Revision, string? Action);
