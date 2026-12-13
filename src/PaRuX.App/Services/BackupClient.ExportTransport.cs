using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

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

        int start = archive.Length - endRecordSize;
        for (int i = start; i >= Math.Max(sizeof(uint), start - ushort.MaxValue); i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(archive[i..]) != 0x06054b50) continue;
            if (BinaryPrimitives.ReadUInt16LittleEndian(archive[(i + 20)..]) == start - i &&
                BinaryPrimitives.ReadUInt16LittleEndian(archive[(i + 10)..]) > 0) return true;
        }
        return false;
    }
}
