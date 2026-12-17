using System.Security.Cryptography;

namespace PaRuX.Contracts;

/// <summary>The live upload limit shared by the desktop intake and Core validation.</summary>
public static class VideoStartImageUpload
{
    public const long MaximumBytes = 25L * 1024 * 1024;

    public static bool IsAllowedSize(long length) => length is > 0 and <= MaximumBytes;

    /// <summary>Format offer for a saved result; the picker and Core still validate the bytes.</summary>
    internal static bool IsSupportedGeneratedFileName(string? path)
    {
        string? extension = Path.GetExtension(path);
        return string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".webp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compare image proportions to an output size without claiming the chosen graph supports it.</summary>
    public static bool MatchesAspectRatio(int imageWidth, int imageHeight, int outputWidth, int outputHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || outputWidth <= 0 || outputHeight <= 0) return false;
        long sourceCross = (long)imageWidth * outputHeight;
        long outputCross = (long)imageHeight * outputWidth;
        // |sourceCross/outputCross - 1| <= 2%. For integer products,
        // flooring the permitted difference is exact and avoids overflow.
        return Math.Abs(sourceCross - outputCross) <= outputCross / 50;
    }

    /// <summary>In-memory custody of reviewed bytes, not a path, decoded image or filesystem lease.</summary>
    internal sealed class ReviewedBytes
    {
        private readonly byte[] _digest;
        private readonly int _length;

        internal ReviewedBytes(ReadOnlySpan<byte> bytes)
        {
            if (!IsAllowedSize(bytes.Length))
                throw new InvalidDataException("The selected start image must contain at most 25 MiB.");
            _length = bytes.Length;
            _digest = SHA256.HashData(bytes);
        }

        internal bool Matches(ReadOnlySpan<byte> current) => current.Length == _length
            && CryptographicOperations.FixedTimeEquals(_digest, SHA256.HashData(current));
    }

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
