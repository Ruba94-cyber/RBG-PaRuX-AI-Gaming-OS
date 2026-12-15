using System.Buffers;
using System.Globalization;
using System.Text;

namespace PaRuX.Contracts;

/// <summary>Change only the display alias of the exact installed model reviewed in the Desktop owner UI.</summary>
public sealed record ManagedModelAliasReview(string FileName, long SizeBytes, DateTime LastWriteUtc,
    string? PreviousAlias, string? Alias);

public sealed record ManagedModelAliasReceipt(string FileName, long SizeBytes, DateTime LastWriteUtc, string? Alias);

public static class ManagedModelAliasText
{
    public const int MaxLength = 64;

    public static bool TryNormalize(string? input, out string? alias)
    {
        alias = null;
        if (input is null) return true;
        if (input.Length > MaxLength) return false;
        for (ReadOnlySpan<char> pending = input.AsSpan(); !pending.IsEmpty;)
        {
            if (Rune.DecodeFromUtf16(pending, out Rune rune, out int used) != OperationStatus.Done
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
            pending = pending[used..];
        }
        string trimmed = input.Trim();
        alias = trimmed.Length == 0 ? null : trimmed;
        return true;
    }

    public static bool Confirms(ManagedModelAliasReview review, ManagedModelAliasReceipt? receipt) =>
        receipt is { LastWriteUtc.Kind: DateTimeKind.Utc }
        && receipt.FileName == review.FileName && receipt.SizeBytes == review.SizeBytes
        && receipt.LastWriteUtc == review.LastWriteUtc && receipt.Alias == review.Alias;
}
