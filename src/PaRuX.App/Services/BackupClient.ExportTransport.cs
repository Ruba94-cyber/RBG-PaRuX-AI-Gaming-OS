using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

public sealed partial class BackupClient
{
    internal static async Task<byte[]> SendExportForArchiveAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Headers-first keeps refusal bodies out of the backup buffer. Preserve the same client
        // deadline and existing buffer limit, including while reading the successful body.
        using var deadline = client.Timeout == Timeout.InfiniteTimeSpan ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline?.CancelAfter(client.Timeout);
        CancellationToken token = deadline?.Token ?? ct;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new LocalAiException("Core did not return a complete backup archive (HTTP " + (int)response.StatusCode + ").");

        HttpContent payload = response.Content;
        long? length = payload.Headers.ContentLength;
        if (!string.Equals(payload.Headers.ContentType?.MediaType, "application/zip", StringComparison.OrdinalIgnoreCase) ||
            payload.Headers.Contains("Content-Range") ||
            (length is null && payload.Headers.Contains("Content-Length")) ||
            length is < 26 || length > client.MaxResponseContentBufferSize)
            throw InvalidArchiveResponse();

        await payload.LoadIntoBufferAsync(client.MaxResponseContentBufferSize, token).ConfigureAwait(false);
        byte[] archive = await payload.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if ((length is long expected && expected != archive.LongLength) || !HasCompleteExportFraming(archive))
            throw InvalidArchiveResponse();
        return archive;
    }

    internal static async Task<long> SendExportToStageAsync(HttpClient client, HttpRequestMessage request,
        Stream stage, CancellationToken ct, long limit = BackupTransferLimits.MaximumCompressedImportBytes)
    {
        ct.ThrowIfCancellationRequested();
        if (!stage.CanSeek || !stage.CanRead || !stage.CanWrite || stage.Position != 0 || stage.Length != 0
            || limit <= 0 || limit > BackupTransferLimits.MaximumCompressedImportBytes)
            throw InvalidArchiveResponse();

        using var deadline = client.Timeout == Timeout.InfiniteTimeSpan ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline?.CancelAfter(client.Timeout);
        CancellationToken token = deadline?.Token ?? ct;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new LocalAiException("Core did not return a complete backup archive (HTTP " + (int)response.StatusCode + ").");

        HttpContent payload = response.Content;
        long? expected = payload.Headers.ContentLength;
        if (!string.Equals(payload.Headers.ContentType?.MediaType, "application/zip", StringComparison.OrdinalIgnoreCase)
            || payload.Headers.Contains("Content-Range") || (expected is null && payload.Headers.Contains("Content-Length"))
            || expected is < 26 || expected > limit)
            throw InvalidArchiveResponse();

        long total = 0;
        var buffer = new byte[64 * 1024];
        using Stream body = await payload.ReadAsStreamAsync(token).ConfigureAwait(false);
        while (true)
        {
            int read = await body.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > limit || total > expected) throw InvalidArchiveResponse();
            await stage.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (total < 26 || (expected is long count && total != count) || stage.Length != total)
            throw InvalidArchiveResponse();

        // The private stage is still the exact open handle. Validate only the
        // four-byte prefix and the bounded EOCD/comment tail; never inflate.
        stage.Position = 0;
        await stage.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != 0x04034b50) throw InvalidArchiveResponse();
        int tailSize = (int)Math.Min(22L + ushort.MaxValue, total - 4);
        byte[] tail = tailSize <= buffer.Length ? buffer : new byte[tailSize];
        stage.Position = total - tailSize;
        await stage.ReadExactlyAsync(tail.AsMemory(0, tailSize), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!HasEndRecord(tail.AsSpan(0, tailSize))) throw InvalidArchiveResponse();
        return total;
    }

    private static LocalAiException InvalidArchiveResponse() =>
        new("Core did not return a complete ZIP backup. The download was not handed off for saving.");

    // A conservative framing check for Core's nonempty ZIP; not a second restore validation.
    // The local file header precedes entries and the end record plus any optional ZIP comment
    // must finish at the final byte. Do not inflate or enumerate archive entries in Desktop.
    private static bool HasCompleteExportFraming(ReadOnlySpan<byte> archive)
    {
        const int endRecordSize = 22;
        if (archive.Length < endRecordSize + sizeof(uint) ||
            BinaryPrimitives.ReadUInt32LittleEndian(archive) != 0x04034b50) return false;

        return HasEndRecord(archive[sizeof(uint)..]);
    }

    private static bool HasEndRecord(ReadOnlySpan<byte> tail)
    {
        int start = tail.Length - 22;
        for (int i = start; i >= Math.Max(0, start - ushort.MaxValue); i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail[i..]) != 0x06054b50) continue;
            if (BinaryPrimitives.ReadUInt16LittleEndian(tail[(i + 20)..]) == start - i &&
                BinaryPrimitives.ReadUInt16LittleEndian(tail[(i + 10)..]) > 0) return true;
        }
        return false;
    }
}
