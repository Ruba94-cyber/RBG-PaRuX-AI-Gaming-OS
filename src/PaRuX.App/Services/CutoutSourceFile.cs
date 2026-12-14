using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class CutoutSourceFile
{
    internal static async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadOpenedAsync(source, ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadOpenedAsync(Stream source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long length = source.Length;
        if (length is <= 0 or > CutoutRemoveRequest.MaximumEncodedBytes)
            throw new InvalidDataException("Choose a non-empty image no larger than 25 MB.");
        byte[] bytes = new byte[(int)length];
        await source.ReadExactlyAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (source.Length != length)
            throw new InvalidDataException("The selected source image changed while it was being read.");
        return bytes;
    }
}
