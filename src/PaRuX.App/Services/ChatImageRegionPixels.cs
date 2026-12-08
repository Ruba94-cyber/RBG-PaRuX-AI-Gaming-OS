using System;

namespace PaRuX.Services;

internal static class ChatImageRegionPixels
{
    // Keep source, opacity mask, candidate and composed image bounded together.
    internal static bool Supports(int width, int height, ChatImageCropBounds area) =>
        width is >= 8 and <= 4096 && height is >= 8 and <= 4096 && (long)width * height <= 4_000_000
        && area.X >= 0 && area.Y >= 0 && area.Width >= 1 && area.Height >= 1
        && area.Width <= width - area.X && area.Height <= height - area.Y
        && ((long)area.Width * area.Height) < (long)width * height;

    internal static byte[] BuildMask(int width, int height, ChatImageCropBounds area)
    {
        if (!Supports(width, height, area)) throw new ArgumentOutOfRangeException(nameof(area));
        var result = new byte[width * height * 4];
        for (int i = 3; i < result.Length; i += 4) result[i] = 255;
        for (int y = area.Y; y < area.Y + area.Height; y++)
            result.AsSpan((y * width + area.X) * 4, area.Width * 4).Fill(255);
        return result;
    }

    internal static byte[] Compose(ReadOnlySpan<byte> original, int width, int height,
        ReadOnlySpan<byte> rendered, int renderedWidth, int renderedHeight, ChatImageCropBounds area)
    {
        if (!Supports(width, height, area) || original.Length != checked(width * height * 4)
            || renderedWidth is < 8 or > 4096 || renderedHeight is < 8 or > 4096
            || (long)renderedWidth * renderedHeight > 4_000_000
            || rendered.Length != renderedWidth * renderedHeight * 4
            || Math.Abs((double)renderedWidth * height / ((double)renderedHeight * width) - 1) > 0.02)
            throw new ArgumentException("The generated image does not align with the reviewed region.");
        byte[] composed = original.ToArray();
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            int fromY = Math.Clamp((int)(((y + 0.5) * renderedHeight) / height), 0, renderedHeight - 1);
            for (int x = area.X; x < area.X + area.Width; x++)
            {
                int fromX = Math.Clamp((int)(((x + 0.5) * renderedWidth) / width), 0, renderedWidth - 1);
                rendered.Slice((fromY * renderedWidth + fromX) * 4, 4)
                    .CopyTo(composed.AsSpan((y * width + x) * 4, 4));
            }
        }
        return composed;
    }
}
