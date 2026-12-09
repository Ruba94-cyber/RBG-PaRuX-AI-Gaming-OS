using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PaRuX.Services;

internal static class ChatImageQuarterTurn
{
    internal static (byte[] Pixels, int Width, int Height) CopyBgra(
        byte[] source, int width, int height, int clockwiseTurns, CancellationToken ct = default)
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
            for (int x = 0; x < destinationWidth; x++)
            {
                int from = clockwiseTurns switch
                {
                    1 => (height - 1 - x) * width + y,
                    2 => (height - 1 - y) * width + width - 1 - x,
                    3 => x * width + width - 1 - y,
                    _ => offset + x
                };
                output[offset + x] = input[from];
            }
        }
        ct.ThrowIfCancellationRequested();
        return (rotated, destinationWidth, destinationHeight);
    }
}
