using System;
using System.IO;
using PaRuX.Intelligence;

namespace PaRuX.Services;

/// <summary>Exact local single-file observation for the onboarding fallback. A bundled or user-imported
/// single file is an explicit local choice; this is not publisher integrity verification.</summary>
internal sealed record OnboardingChatAssignmentFile(string Path, long InventoryBytes, DateTime WriteUtc, bool IsSplit)
{
    internal static bool IsUnreviewableSplit(string fileNameOrPath, bool inventorySaysSplit) =>
        inventorySaysSplit || GgufFileNaming.TryParseSplitPart(fileNameOrPath, out _);

    internal FileStream? TryOpen()
    {
        // The picker has no exact identities or leases for sibling shards. Never treat an
        // entry shard as a standalone fallback, including on older/incomplete inventory DTOs.
        if (IsUnreviewableSplit(Path, IsSplit) || InventoryBytes <= 0 || WriteUtc == default || WriteUtc.Kind != DateTimeKind.Utc)
            return null;

        FileStream? lease = null;
        try
        {
            lease = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[4];
            if (lease.Length != InventoryBytes
                || File.GetLastWriteTimeUtc(lease.SafeFileHandle) != WriteUtc
                || lease.Read(header) != header.Length || !header.SequenceEqual("GGUF"u8))
                return null;

            FileStream accepted = lease;
            lease = null;
            return accepted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally { lease?.Dispose(); }
    }
}
