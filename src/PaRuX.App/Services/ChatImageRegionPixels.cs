using System;
using System.Collections.Generic;
using System.Threading;

namespace PaRuX.Services;

internal readonly record struct ChatImageLassoPoint(int X, int Y);

internal static class ChatImageRegionPixels
{
    internal const int MaximumLassoPoints = 256;

    // Keep source, opacity mask, candidate and composed image bounded together.
    internal static bool Supports(int width, int height, ChatImageCropBounds area) =>
        width is >= 8 and <= 4096 && height is >= 8 and <= 4096 && (long)width * height <= 4_000_000
        && area.X >= 0 && area.Y >= 0 && area.Width >= 1 && area.Height >= 1
        && area.Width <= width - area.X && area.Height <= height - area.Y
        && ((long)area.Width * area.Height) < (long)width * height;

    internal static bool SupportsGrayscaleRectangle(int width, int height, ChatImageCropBounds area) =>
        width is >= 1 and <= 4096 && height is >= 1 and <= 4096 && (long)width * height <= 4_000_000
        && area.X >= 0 && area.Y >= 0 && area.Width >= 1 && area.Height >= 1
        && area.Width <= width - area.X && area.Height <= height - area.Y;

    // Produce a separate BGRA image. The same weighted luma as the existing
    // whole-image editor is applied only inside the exact half-open rectangle.
    internal static byte[]? CopyGrayscaleRectangle(ReadOnlySpan<byte> original, int width, int height,
        ChatImageCropBounds area, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!SupportsGrayscaleRectangle(width, height, area) || original.Length != checked(width * height * 4))
            throw new ArgumentException("The selected image or grayscale rectangle is invalid.");
        byte[] edited = original.ToArray();
        bool changed = false;
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int begin = (y * width + area.X) * 4;
            int end = begin + area.Width * 4;
            for (int offset = begin; offset < end; offset += 4)
            {
                byte blue = original[offset], green = original[offset + 1], red = original[offset + 2], alpha = original[offset + 3];
                if (blue > alpha || green > alpha || red > alpha)
                    throw new ArgumentException("Expected premultiplied grayscale input.");
                byte gray = ChatImageQuarterTurn.PremultipliedLuma(blue, green, red);
                changed |= blue != gray || green != gray || red != gray;
                edited[offset] = edited[offset + 1] = edited[offset + 2] = gray;
            }
        }
        ct.ThrowIfCancellationRequested();
        return changed ? edited : null;
    }

    // Verify the actual decoded PNG, not just the bytes expected by the encoder.
    internal static bool MatchesGrayscaleRectangle(ReadOnlySpan<byte> original, ReadOnlySpan<byte> decoded,
        int width, int height, ChatImageCropBounds area, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!SupportsGrayscaleRectangle(width, height, area) || original.Length != width * height * 4
            || decoded.Length != original.Length) return false;
        int right = area.X + area.Width, bottom = area.Y + area.Height;
        bool changed = false;
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var from = original.Slice(y * width * 4, width * 4);
            var to = decoded.Slice(y * width * 4, width * 4);
            if (y < area.Y || y >= bottom)
            {
                if (!from.SequenceEqual(to)) return false;
                continue;
            }
            if (!from[..(area.X * 4)].SequenceEqual(to[..(area.X * 4)])
                || !from[(right * 4)..].SequenceEqual(to[(right * 4)..])) return false;
            for (int i = area.X * 4; i < right * 4; i += 4)
            {
                byte blue = from[i], green = from[i + 1], red = from[i + 2], alpha = from[i + 3];
                if (blue > alpha || green > alpha || red > alpha) return false;
                byte gray = ChatImageQuarterTurn.PremultipliedLuma(blue, green, red);
                if (to[i] != gray || to[i + 1] != gray || to[i + 2] != gray || to[i + 3] != alpha) return false;
                changed |= blue != gray || green != gray || red != gray;
            }
        }
        ct.ThrowIfCancellationRequested();
        return changed;
    }

    internal static byte[] BuildMask(int width, int height, ChatImageCropBounds area, bool oval = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Supports(width, height, area)) throw new ArgumentOutOfRangeException(nameof(area));
        var result = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = y * width * 4 + 3, end = (y + 1) * width * 4; i < end; i += 4)
                result[i] = 255;
        }
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (!oval)
            {
                result.AsSpan((y * width + area.X) * 4, area.Width * 4).Fill(255);
                continue;
            }
            for (int x = area.X; x < area.X + area.Width; x++)
                if (InOval(area, x, y)) result.AsSpan((y * width + x) * 4, 4).Fill(255);
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    internal static ChatImageCropBounds? LassoBounds(int width, int height, IReadOnlyList<ChatImageLassoPoint> points)
    {
        if (points.Count is < 3 or > MaximumLassoPoints) return null;
        int left = width, top = height, right = 0, bottom = 0;
        foreach (ChatImageLassoPoint point in points)
        {
            if (point.X < 0 || point.X > width || point.Y < 0 || point.Y > height) return null;
            left = Math.Min(left, point.X);
            top = Math.Min(top, point.Y);
            right = Math.Max(right, point.X);
            bottom = Math.Max(bottom, point.Y);
        }
        var bounds = new ChatImageCropBounds(left, top, right - left, bottom - top);
        return Supports(width, height, bounds) ? bounds : null;
    }

    internal static byte[] BuildLassoMask(int width, int height, ChatImageCropBounds area,
        IReadOnlyList<ChatImageLassoPoint> points, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (LassoBounds(width, height, points) != area)
            throw new ArgumentException("The lasso is outside the image or has no supported bounds.");
        var pixels = new byte[width * height * 4];
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var crossings = new double[points.Count];
        bool any = false;
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            double row = y + 0.5;
            int count = 0;
            for (int i = 0; i < points.Count; i++)
            {
                ChatImageLassoPoint a = points[i], b = points[(i + 1) % points.Count];
                if ((a.Y > row) == (b.Y > row)) continue;
                crossings[count++] = a.X + (row - a.Y) * (b.X - a.X) / (b.Y - a.Y);
            }
            Array.Sort(crossings, 0, count);
            for (int i = 0; i + 1 < count; i += 2)
            {
                // Even/odd fill at pixel centres. Half-open spans also handle shared edges consistently.
                int first = Math.Clamp((int)Math.Ceiling(crossings[i] - 0.5), area.X, area.X + area.Width);
                int past = Math.Clamp((int)Math.Ceiling(crossings[i + 1] - 0.5), first, area.X + area.Width);
                if (past <= first) continue;
                pixels.AsSpan((y * width + first) * 4, (past - first) * 4).Fill(255);
                any = true;
            }
        }
        if (!any) throw new ArgumentException("The lasso enclosed no image pixels.");
        return pixels;
    }

    internal static byte[] Compose(ReadOnlySpan<byte> original, int width, int height,
        ReadOnlySpan<byte> rendered, int renderedWidth, int renderedHeight, ChatImageCropBounds area, bool oval = false, byte[]? lassoMask = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Supports(width, height, area) || original.Length != checked(width * height * 4)
            || (lassoMask is not null && (oval || lassoMask.Length != original.Length))
            || renderedWidth is < 8 or > 4096 || renderedHeight is < 8 or > 4096
            || (long)renderedWidth * renderedHeight > 4_000_000
            || rendered.Length != renderedWidth * renderedHeight * 4
            || Math.Abs((double)renderedWidth * height / ((double)renderedHeight * width) - 1) > 0.02)
            throw new ArgumentException("The generated image does not align with the reviewed region.");
        byte[] composed = original.ToArray();
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int fromY = Math.Clamp((int)(((y + 0.5) * renderedHeight) / height), 0, renderedHeight - 1);
            for (int x = area.X; x < area.X + area.Width; x++)
            {
                if ((oval && !InOval(area, x, y)) || (lassoMask is not null && lassoMask[(y * width + x) * 4] != 255)) continue;
                int fromX = Math.Clamp((int)(((x + 0.5) * renderedWidth) / width), 0, renderedWidth - 1);
                rendered.Slice((fromY * renderedWidth + fromX) * 4, 4)
                    .CopyTo(composed.AsSpan((y * width + x) * 4, 4));
            }
        }
        ct.ThrowIfCancellationRequested();
        return composed;
    }

    // Test the pixel centre using bounded integer arithmetic. Both mask and composition use this exact predicate.
    private static bool InOval(ChatImageCropBounds area, int x, int y)
    {
        long dx = 2L * (x - area.X) + 1 - area.Width;
        long dy = 2L * (y - area.Y) + 1 - area.Height;
        long w2 = (long)area.Width * area.Width, h2 = (long)area.Height * area.Height;
        return dx * dx * h2 + dy * dy * w2 <= w2 * h2;
    }
}
