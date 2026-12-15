using System.Security.Cryptography;

namespace PaRuX.Contracts;

/// <summary>Exact byte identity of the image decoded for the desktop mask canvas.</summary>
internal sealed record InpaintSourceSnapshot(string Path, long Selection, int Width, int Height, long Length, string Sha256)
{
    internal static InpaintSourceSnapshot? Capture(string path, long selection, byte[] bytes)
    {
        if (!VideoStartImageUpload.IsAllowedSize(bytes.Length)
            || VideoStartImageHeader.TryReadInfo(bytes) is not { Width: > 0 and <= 8192, Height: > 0 and <= 8192 } image
            || (long)image.Width * image.Height > 40_000_000) return null;
        return new(path, selection, image.Width, image.Height, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal static bool Matches(InpaintSourceSnapshot snapshot, byte[] bytes) =>
        snapshot.Length == bytes.LongLength
        && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(snapshot.Sha256), SHA256.HashData(bytes));
}
