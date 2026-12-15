using System;
using System.IO;

namespace PaRuX.Services;

/// <summary>The existing inventory observation of the one GGUF opened by Chat assignment.
/// For split models the size is an aggregate, so only the entry shard's timestamp is known.</summary>
internal sealed record OnboardingChatAssignmentFile(string Path, long InventoryBytes, DateTime WriteUtc, bool IsSplit)
{
    internal FileStream? TryOpen()
    {
        if (InventoryBytes <= 0 || WriteUtc == default || WriteUtc.Kind != DateTimeKind.Utc)
            return null;

        FileStream? lease = null;
        try
        {
            lease = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[4];
            if (lease.Length <= 0 || (IsSplit ? lease.Length >= InventoryBytes : lease.Length != InventoryBytes)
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
