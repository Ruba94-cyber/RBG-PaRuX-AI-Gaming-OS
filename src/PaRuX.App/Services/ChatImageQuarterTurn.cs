using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PaRuX.Services;

internal static class ChatImageQuarterTurn
{
    internal static bool IsIdentity(int clockwiseTurns, bool mirrorHorizontally, bool mirrorVertically) =>
        (clockwiseTurns == 0 && !mirrorHorizontally && !mirrorVertically)
        || (clockwiseTurns == 2 && mirrorHorizontally && mirrorVertically);

    internal static (byte[] Pixels, int Width, int Height) CopyBgra(
        byte[] source, int width, int height, int clockwiseTurns, CancellationToken ct = default,
        bool mirrorHorizontally = false, bool mirrorVertically = false, bool grayscale = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!ChatImageCropGeometry.IsSupportedSize(width, height)
            || source.Length != width * height * 4 || clockwiseTurns is < 0 or > 3)
            throw new ArgumentException("The image buffer or rotation is invalid.");
        int destinationWidth = (clockwiseTurns & 1) == 0 ? width : height;
        int destinationHeight = (clockwiseTurns & 1) == 0 ? height : width;
        var rotated = new byte[source.Length];
        ReadOnlySpan<uint> input = MemoryMarshal.Cast<byte, uint>(source.AsSpan());
        Span<uint> output = MemoryMarshal.Cast<byte, uint>(rotated.AsSpan());
        for (int y = 0; y < destinationHeight; y++)
        {
            ct.ThrowIfCancellationRequested();
            int offset = y * destinationWidth;
            int rotatedY = mirrorVertically ? destinationHeight - 1 - y : y;
            for (int x = 0; x < destinationWidth; x++)
            {
                // Mirror in the displayed frame, after applying the selected rotation.
                int rotatedX = mirrorHorizontally ? destinationWidth - 1 - x : x;
                int from = clockwiseTurns switch
                {
                    1 => (height - 1 - rotatedX) * width + rotatedY,
                    2 => (height - 1 - rotatedY) * width + width - 1 - rotatedX,
                    3 => rotatedX * width + width - 1 - rotatedY,
                    _ => rotatedY * width + rotatedX
                };
                output[offset + x] = input[from];
            }
        }
        if (grayscale)
        {
            // Apply sRGB luma to the premultiplied B, G and R bytes of the owned copy.
            // The nonnegative coefficients sum to 256, keeping color at or below alpha.
            int rowBytes = destinationWidth * 4;
            for (int begin = 0; begin < rotated.Length; begin += rowBytes)
            {
                ct.ThrowIfCancellationRequested();
                for (int i = begin, end = begin + rowBytes; i < end; i += 4)
                {
                    byte y = (byte)((19 * rotated[i] + 183 * rotated[i + 1] + 54 * rotated[i + 2] + 128) >> 8);
                    rotated[i] = rotated[i + 1] = rotated[i + 2] = y;
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return (rotated, destinationWidth, destinationHeight);
    }
}
