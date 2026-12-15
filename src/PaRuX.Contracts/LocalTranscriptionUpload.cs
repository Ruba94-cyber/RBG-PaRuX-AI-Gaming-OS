namespace PaRuX.Contracts;

/// <summary>Bounds the Create upload allocation before encoding the picked audio for local Core.</summary>
public static class LocalTranscriptionUpload
{
    // 45 MiB becomes 60 MiB in base64, leaving room in Core's 64 MiB JSON request limit.
    public const int MaximumBytes = 45 * 1024 * 1024;

    public static bool IsAllowedSize(long length) => length is > 0 and <= MaximumBytes;

    public static async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = file.Length;
        if (!IsAllowedSize(length))
            throw new InvalidDataException("The selected audio must be non-empty and at most 45 MiB.");
        byte[] bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await file.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The selected audio changed during the read.");
        ct.ThrowIfCancellationRequested();
        return bytes;
    }
}
