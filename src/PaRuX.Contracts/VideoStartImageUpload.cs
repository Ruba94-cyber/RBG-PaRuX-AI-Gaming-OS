namespace PaRuX.Contracts;

/// <summary>The live upload limit shared by the desktop intake and Core validation.</summary>
public static class VideoStartImageUpload
{
    public const long MaximumBytes = 25L * 1024 * 1024;

    public static bool IsAllowedSize(long length) => length is > 0 and <= MaximumBytes;

    /// <summary>Open once, bound the allocation before reading and reject growth or truncation.</summary>
    public static async Task<byte[]> ReadPickedFileAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = file.Length;
        if (!IsAllowedSize(length))
            throw new InvalidDataException("The selected start image must contain at most 25 MiB.");
        byte[] bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await file.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The selected start image changed during the read.");
        return bytes;
    }
}
