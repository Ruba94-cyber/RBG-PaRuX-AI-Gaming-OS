using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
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

    internal sealed record Receipt(long Length, string Digest);

    internal static Receipt? ReadReceipt(HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK
            || headers.NonValidated.Contains("Content-Range") || response.Headers.NonValidated.Contains("Content-Range")
            || headers.NonValidated.Contains("Content-Encoding") || response.Headers.NonValidated.Contains("Content-Encoding")
            || response.Headers.NonValidated.Contains("Transfer-Encoding")
            || !headers.NonValidated.TryGetValues("Content-Length", out var lengths) || lengths.Count != 1
            || !long.TryParse(lengths.First(), NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            || length is < MinimumBytes or > MaximumBytes || headers.ContentType?.MediaType != "video/mp4"
            || !response.Headers.NonValidated.TryGetValues("X-PaRuX-Story-SHA256", out var digests) || digests.Count != 1)
            return null;
        string digest = digests.First();
        return digest.Length == 64 && digest.All(char.IsAsciiHexDigit) ? new(length, digest) : null;
    }

    internal static async Task ShareCommittedAsync(Func<Stream> open, long length, string digest,
        Func<bool> ownsPublication, Func<Task> share)
    {
        if (!ownsPublication()) return;
        // A failed reopen after stage closure never reaches the ordinary sync delegate.
        await using Stream held = open();
        if (await VerifyCommittedAsync(held, length, digest, ownsPublication).ConfigureAwait(false)
            && ownsPublication()) await share().ConfigureAwait(false);
    }

    private static async Task<bool> VerifyCommittedAsync(Stream held, long length, string digest, Func<bool> ownsPublication)
    {
        if (!ownsPublication() || length is < MinimumBytes or > MaximumBytes || held.Length != length
            || held.Position != 0 || digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)) return false;
        byte[] actual = await SHA256.HashDataAsync(held).ConfigureAwait(false);
        return ownsPublication() && held.Length == length
            && CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(digest));
    }

    internal static async Task<bool> TryCopyAsync(Stream input, Stream staging, long length, byte[] expectedSha256,
        CancellationToken ct, bool requireNarration = false, bool requirePortraitCanvas = false)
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
        try { await CompleteMp4Envelope.RequireCompleteAsync(staging, ct, requireNarration, requirePortraitCanvas: requirePortraitCanvas).ConfigureAwait(false); }
        catch (InvalidDataException) { return false; }
        ct.ThrowIfCancellationRequested();
        return staging.Length == length;
    }
}
