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

        // Validate the directory envelope on the exact held stage. Reads
        // stay bounded to signatures and one tail; entries are never inflated.
        stage.Position = 0;
        await stage.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != 0x04034b50) throw InvalidArchiveResponse();
        int tailSize = (int)Math.Min(MaximumExportTailBytes, total - 4);
        byte[] tail = tailSize <= buffer.Length ? buffer : new byte[tailSize];
        long tailStart = total - tailSize;
        stage.Position = tailStart;
        await stage.ReadExactlyAsync(tail.AsMemory(0, tailSize), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!TryFindExportDirectory(tail.AsSpan(0, tailSize), tailStart, out long directoryOffset))
            throw InvalidArchiveResponse();
        stage.Position = directoryOffset;
        await stage.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != 0x02014b50) throw InvalidArchiveResponse();
        stage.Position = total;
        return total;
    }

    private static LocalAiException InvalidArchiveResponse() =>
        new("Core did not return a complete ZIP backup. The download was not handed off for saving.");

    private const int EndRecordSize = 22;
    private const int Zip64EndSize = 56;
    private const int Zip64LocatorSize = 20;
    private const int MaximumExportTailBytes = EndRecordSize + ushort.MaxValue + Zip64EndSize + Zip64LocatorSize;

    // This checks the single-disk directory envelope written by Core's
    // ZipArchive, not the contents, CRCs, or suitability for restoring.
    private static bool HasCompleteExportFraming(ReadOnlySpan<byte> archive)
    {
        if (archive.Length < EndRecordSize + sizeof(uint) ||
            BinaryPrimitives.ReadUInt32LittleEndian(archive) != 0x04034b50) return false;

        int tailStart = Math.Max(sizeof(uint), archive.Length - MaximumExportTailBytes);
        return TryFindExportDirectory(archive[tailStart..], tailStart, out long directoryOffset)
            && BinaryPrimitives.ReadUInt32LittleEndian(archive[(int)directoryOffset..]) == 0x02014b50;
    }

    private static bool TryFindExportDirectory(ReadOnlySpan<byte> tail, long tailStart, out long directoryOffset)
    {
        directoryOffset = -1;
        int last = tail.Length - EndRecordSize;
        for (int i = last; i >= Math.Max(0, last - ushort.MaxValue); i--)
        {
            ReadOnlySpan<byte> end = tail[i..];
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054b50
                || BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != last - i)
                continue;
            if (DescribeBackupDirectory(end[..EndRecordSize], tail[..i], tailStart + i) is not { Offset: var offset })
                continue;
            if (directoryOffset != -1) return false; // Ambiguous end records are not a complete receipt.
            directoryOffset = offset;
        }
        return directoryOffset != -1;
    }

    internal readonly record struct BackupDirectory(long Offset, long Size, ulong Count);

    internal static BackupDirectory? DescribeBackupDirectory(ReadOnlySpan<byte> end, ReadOnlySpan<byte> beforeEnd, long endOffset)
    {
        if (end.Length != EndRecordSize || endOffset < EndRecordSize
            || BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054b50
            || BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0) return null;
        ushort classicCount = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        if (classicCount == 0 || BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) != classicCount) return null;
        uint classicSize = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        uint classicOffset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);

        ulong count = classicCount, size = classicSize, offset = classicOffset;
        ulong directoryEnd = (ulong)endOffset;
        if (classicCount == ushort.MaxValue || classicSize == uint.MaxValue || classicOffset == uint.MaxValue)
        {
            // Core's ZipArchive writes the fixed-size ZIP64 end record and a
            // locator immediately before the classic record when fields saturate.
            if (beforeEnd.Length < Zip64EndSize + Zip64LocatorSize) return null;
            var locator = beforeEnd[^Zip64LocatorSize..];
            directoryEnd -= Zip64EndSize + Zip64LocatorSize;
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != 0x07064b50
                || BinaryPrimitives.ReadUInt32LittleEndian(locator[4..]) != 0
                || BinaryPrimitives.ReadUInt64LittleEndian(locator[8..]) != directoryEnd
                || BinaryPrimitives.ReadUInt32LittleEndian(locator[16..]) != 1) return null;
            var zip64 = beforeEnd[^(Zip64EndSize + Zip64LocatorSize)..^Zip64LocatorSize];
            if (BinaryPrimitives.ReadUInt32LittleEndian(zip64) != 0x06064b50
                || BinaryPrimitives.ReadUInt64LittleEndian(zip64[4..]) != Zip64EndSize - 12
                || BinaryPrimitives.ReadUInt64LittleEndian(zip64[16..]) != 0) return null;
            count = BinaryPrimitives.ReadUInt64LittleEndian(zip64[32..]);
            size = BinaryPrimitives.ReadUInt64LittleEndian(zip64[40..]);
            offset = BinaryPrimitives.ReadUInt64LittleEndian(zip64[48..]);
            if (BinaryPrimitives.ReadUInt64LittleEndian(zip64[24..]) != count
                || Math.Min(count, ushort.MaxValue) != classicCount
                || Math.Min(size, uint.MaxValue) != classicSize
                || Math.Min(offset, uint.MaxValue) != classicOffset) return null;
        }

        // Every central entry needs 46 fixed bytes, and the directory must
        // directly precede this end record (or its ZIP64 counterpart).
        return count != 0 && count <= size / 46 && offset >= 30 && offset <= directoryEnd
            && size == directoryEnd - offset ? new((long)offset, (long)size, count) : null;
    }
}
