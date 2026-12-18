using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Validates exact bounded Core response bytes and complete MP4 framing, optionally checking the declared narration tracks, not decoding them.
/// A false result leaves only caller-owned staging content; it must not be attached or retained.</summary>
internal static class StoryExportBody
{
    internal const int MinimumBytes = 24;
    internal const long MaximumBytes = 128L * 1024 * 1024;

    internal static async Task<bool> TryCopyAsync(Stream input, Stream staging, long length, byte[] expectedSha256,
        CancellationToken ct, bool requireNarration = false)
    {
        ct.ThrowIfCancellationRequested();
        if (length is < MinimumBytes or > MaximumBytes || expectedSha256.Length != 32 ||
            !staging.CanRead || !staging.CanWrite || !staging.CanSeek || staging.Position != 0 || staging.Length != 0)
            return false;
        byte[] buffer = new byte[64 * 1024];
        const int prefix = ChatVideoRangePolicy.Mp4InspectionBytes;
        int headerRead = await input.ReadAtLeastAsync(buffer.AsMemory(0, prefix), prefix,
            throwOnEndOfStream: false, cancellationToken: ct).ConfigureAwait(false);
        if (headerRead != prefix || !ChatVideoRangePolicy.HasPlausibleMp4TypeBox(buffer.AsSpan(0, prefix), length))
            return false;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(buffer.AsSpan(0, prefix));
        await staging.WriteAsync(buffer.AsMemory(0, prefix), ct).ConfigureAwait(false);
        long remaining = length - prefix;
        while (remaining > 0)
        {
            int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
            if (read == 0) return false;
            hash.AppendData(buffer.AsSpan(0, read));
            await staging.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }
        bool extra = await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0;
        ct.ThrowIfCancellationRequested();
        if (extra || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedSha256) ||
            staging.Length != length)
            return false;

        // A matching digest binds the received bytes but does not prove that the encoder
        // emitted a complete container. Check the same exclusive staging handle before publication.
        try { await CompleteMp4Envelope.RequireCompleteAsync(staging, ct, requireNarration).ConfigureAwait(false); }
        catch (InvalidDataException) { return false; }
        ct.ThrowIfCancellationRequested();
        return staging.Length == length;
    }
}
