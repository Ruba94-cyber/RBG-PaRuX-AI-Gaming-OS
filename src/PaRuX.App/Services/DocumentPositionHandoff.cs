using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>One verified read lease through the start of a positioned handoff, not a receipt from the external viewer.</summary>
internal static class DocumentPositionHandoff
{
    internal const long MaximumFileBytes = 64 * 1024 * 1024;

    internal static string? ReadDigest(string? digest) =>
        digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit) ? digest : null;

    internal static async Task<VerifiedRead?> VerifyAsync(string path, string? digest,
        Func<string, CorporateDocumentHandoff.Review?> observe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ReadDigest(digest) is null || observe(path) is not { } before
            || !string.Equals(before.Path, path, StringComparison.Ordinal)
            || before.Stamp.Length is <= 0 or > MaximumFileBytes)
            return null;

        FileStream? stream = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != before.Stamp.Length || observe(path) != before) return null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] bytes = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long remaining = before.Stamp.Length;
                while (remaining > 0)
                {
                    int read = await stream.ReadAsync(bytes.AsMemory(0, (int)Math.Min(bytes.Length, remaining)), ct)
                        .ConfigureAwait(false);
                    if (read == 0) return null;
                    hash.AppendData(bytes, 0, read);
                    remaining -= read;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }

            ct.ThrowIfCancellationRequested();
            if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), digest, StringComparison.OrdinalIgnoreCase)
                || stream.Length != before.Stamp.Length || observe(path) != before)
                return null;
            var lease = new VerifiedRead(stream, before, observe);
            stream = null;
            return lease;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
        finally { stream?.Dispose(); }
    }

    internal sealed class VerifiedRead(FileStream stream, CorporateDocumentHandoff.Review stamp,
        Func<string, CorporateDocumentHandoff.Review?> observe) : IDisposable
    {
        private bool _disposed;

        internal async Task<string?> OpenCurrentAsync(Func<bool> current, Func<Task<string>> open)
        {
            if (_disposed || !current() || observe(stamp.Path) != stamp || !current()) return null;
            return await open();
        }

        public void Dispose()
        {
            _disposed = true;
            stream.Dispose();
        }
    }
}
