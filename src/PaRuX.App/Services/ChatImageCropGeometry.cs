using System.Threading;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace PaRuX.Services;

internal readonly record struct ChatImageCropBounds(int X, int Y, int Width, int Height);

internal static class ChatImageCropGeometry
{
    internal const int MaximumPixels = 12_000_000;
    internal const int MaximumPreviewWidth = 440;
    internal const int MaximumPreviewHeight = 310;

    internal static bool IsSupportedSize(int width, int height) =>
        width is > 0 and <= 8192 && height is > 0 and <= 8192 && (long)width * height <= MaximumPixels;

    internal static ChatImageCropBounds? Map(int width, int height, int previewWidth, int previewHeight,
        double x0, double y0, double x1, double y1)
    {
        if (!IsSupportedSize(width, height) || previewWidth <= 0 || previewHeight <= 0
            || !double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1))
            return null;
        double left = Math.Clamp(Math.Min(x0, x1), 0, previewWidth) * width / previewWidth;
        double right = Math.Clamp(Math.Max(x0, x1), 0, previewWidth) * width / previewWidth;
        double top = Math.Clamp(Math.Min(y0, y1), 0, previewHeight) * height / previewHeight;
        double bottom = Math.Clamp(Math.Max(y0, y1), 0, previewHeight) * height / previewHeight;
        if (right - left < 1 || bottom - top < 1) return null;
        int x = (int)Math.Floor(left), y = (int)Math.Floor(top);
        return new(x, y, (int)Math.Ceiling(right) - x, (int)Math.Ceiling(bottom) - y);
    }

    // A move operates on the original reviewed rectangle; it cannot change the
    // selected pixel width/height even when the preview or image edge clamps it.
    internal static ChatImageCropBounds? MoveFromPreview(int width, int height, int previewWidth, int previewHeight,
        ChatImageCropBounds area, double x0, double y0, double x1, double y1)
    {
        if (!IsInside(width, height, area) || previewWidth <= 0 || previewHeight <= 0
            || !double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1))
            return null;
        int dx = (int)Math.Round((Math.Clamp(x1, 0, previewWidth) - Math.Clamp(x0, 0, previewWidth)) * width / previewWidth,
            MidpointRounding.AwayFromZero);
        int dy = (int)Math.Round((Math.Clamp(y1, 0, previewHeight) - Math.Clamp(y0, 0, previewHeight)) * height / previewHeight,
            MidpointRounding.AwayFromZero);
        return MovePixels(width, height, area, dx, dy);
    }

    internal static ChatImageCropBounds? NudgePixels(int width, int height, ChatImageCropBounds area,
        int dx, int dy, bool coarse)
    {
        if (dx is < -1 or > 1 || dy is < -1 or > 1 || (dx == 0) == (dy == 0)) return null;
        int step = coarse ? 10 : 1;
        return MovePixels(width, height, area, dx * step, dy * step);
    }

    internal static ChatImageCropBounds? MovePixels(int width, int height, ChatImageCropBounds area, int dx, int dy)
    {
        if (!IsInside(width, height, area)) return null;
        return area with {
            X = (int)Math.Clamp((long)area.X + dx, 0, width - area.Width),
            Y = (int)Math.Clamp((long)area.Y + dy, 0, height - area.Height)
        };
    }

    internal static ChatImageCropBounds? CenterSelection(int width, int height, ChatImageCropBounds area) =>
        IsInside(width, height, area)
            ? area with { X = (width - area.Width) / 2, Y = (height - area.Height) / 2 }
            : null;

    // Swap only the selected dimensions. Keep the center to the nearest pixel
    // wherever possible, translating at an edge without changing the new size.
    internal static ChatImageCropBounds? SwapSelectionDimensions(int width, int height, ChatImageCropBounds area)
    {
        if (!IsInside(width, height, area) || area.Height > width || area.Width > height) return null;
        return new(
            Math.Clamp(area.X + (area.Width - area.Height) / 2, 0, width - area.Height),
            Math.Clamp(area.Y + (area.Height - area.Width) / 2, 0, height - area.Width),
            area.Height, area.Width);
    }

    // Largest exact ratio representable in whole source pixels. On odd remainders,
    // the left/top margins use floor, so the two margins differ by at most one pixel.
    internal static ChatImageCropBounds? CenteredAspect(int width, int height, int ratioWidth, int ratioHeight)
    {
        if ((ratioWidth, ratioHeight) is not ((1, 1) or (16, 9) or (9, 16))) return null;
        return CenteredReducedAspect(width, height, ratioWidth, ratioHeight);
    }

    internal static ChatImageCropBounds? CenteredCustomAspect(int width, int height, string? ratio)
    {
        if (ratio is null || ratio.Length is < 3 or > 9) return null;
        int separator = ratio.IndexOf(':');
        if (separator <= 0 || !TryReadPixelNumber(ratio.AsSpan(0, separator), out int horizontal)
            || !TryReadPixelNumber(ratio.AsSpan(separator + 1), out int vertical)
            || horizontal is < 1 or > 8192 || vertical is < 1 or > 8192)
            return null;

        int a = horizontal, b = vertical;
        while (b != 0) (a, b) = (b, a % b);
        return CenteredReducedAspect(width, height, horizontal / a, vertical / a);
    }

    private static ChatImageCropBounds? CenteredReducedAspect(int width, int height, int ratioWidth, int ratioHeight)
    {
        if (!IsSupportedSize(width, height)) return null;
        int scale = Math.Min(width / ratioWidth, height / ratioHeight);
        if (scale == 0) return null;
        int columns = ratioWidth * scale, rows = ratioHeight * scale;
        return new((width - columns) / 2, (height - rows) / 2, columns, rows);
    }

    internal static bool IsInside(int width, int height, ChatImageCropBounds area) =>
        IsSupportedSize(width, height) && area.X >= 0 && area.Y >= 0
        && area.Width > 0 && area.Height > 0 && area.Width <= width - area.X && area.Height <= height - area.Y;

    internal static ChatImageCropBounds? ResolveExact(int width, int height,
        string? x, string? y, string? cropWidth, string? cropHeight)
    {
        if (!TryReadPixelNumber(x.AsSpan(), out int left) || !TryReadPixelNumber(y.AsSpan(), out int top)
            || !TryReadPixelNumber(cropWidth.AsSpan(), out int columns)
            || !TryReadPixelNumber(cropHeight.AsSpan(), out int rows)) return null;
        var area = new ChatImageCropBounds(left, top, columns, rows);
        return IsInside(width, height, area) ? area : null;
    }

    private static bool TryReadPixelNumber(ReadOnlySpan<char> value, out int number)
    {
        number = 0;
        if (value.Length is < 1 or > 4) return false;
        foreach (char ch in value)
        {
            if (ch is < '0' or > '9') return false;
            number = number * 10 + ch - '0';
        }
        return true;
    }

    // Keep the existing nearest-neighbour coordinate rule. Map columns once
    // and copy packed BGRA pixels instead of making a method call per pixel.
    internal static void WritePreviewBgra(Stream destination, byte[] pixels, int width, int height,
        int previewWidth, int previewHeight)
    {
        if (!IsSupportedSize(width, height) || pixels.Length != width * height * 4
            || previewWidth is < 1 or > MaximumPreviewWidth || previewWidth > width
            || previewHeight is < 1 or > MaximumPreviewHeight || previewHeight > height)
            throw new ArgumentException("The pixel buffer or preview dimensions are invalid.");

        if (width == previewWidth && height == previewHeight)
        {
            destination.Write(pixels, 0, pixels.Length);
            return;
        }

        Span<int> columns = stackalloc int[previewWidth];
        for (int x = 0; x < previewWidth; x++) columns[x] = x * width / previewWidth;
        ReadOnlySpan<uint> source = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        var buffer = new byte[previewWidth * 4];
        Span<uint> row = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan());
        for (int y = 0; y < previewHeight; y++)
        {
            int sourceRow = (y * height / previewHeight) * width;
            for (int x = 0; x < previewWidth; x++) row[x] = source[sourceRow + columns[x]];
            destination.Write(buffer, 0, buffer.Length);
        }
    }

    // Use oriented source pixels, not the downsampled surface. Preserve every
    // nonzero alpha value, including the faint edge of antialiased artwork.
    internal static ChatImageCropBounds? TrimTransparentMargins(ReadOnlySpan<byte> pixels, int width, int height,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsSupportedSize(width, height) || pixels.Length != width * height * 4) return null;
        // Two visible opposing corners prove the bounds already fill the source.
        if (pixels[3] != 0 && pixels[^1] != 0
            || pixels[width * 4 - 1] != 0 && pixels[(height - 1) * width * 4 + 3] != 0)
            return null;
        int left = width, right = -1, top = height, bottom = -1;
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = pixels.Slice(y * width * 4, width * 4);
            int first = 0;
            while (first < width && row[first * 4 + 3] == 0) first++;
            if (first == width) continue;
            int last = width - 1;
            while (last > first && row[last * 4 + 3] == 0) last--;
            if (top == height) top = y;
            bottom = y;
            left = Math.Min(left, first);
            right = Math.Max(right, last);
        }

        ct.ThrowIfCancellationRequested();
        if (right < 0 || (left == 0 && top == 0 && right == width - 1 && bottom == height - 1)) return null;
        return new(left, top, right - left + 1, bottom - top + 1);
    }

    internal static byte[] CopyBgra(byte[] pixels, int width, int height, ChatImageCropBounds area,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsInside(width, height, area) || pixels.Length != width * height * 4)
            throw new ArgumentException("The selected area is outside the source image.");
        int stride = area.Width * 4;
        byte[] cropped = new byte[stride * area.Height];
        for (int row = 0; row < area.Height; row++)
        {
            ct.ThrowIfCancellationRequested();
            Buffer.BlockCopy(pixels, ((area.Y + row) * width + area.X) * 4, cropped, row * stride, stride);
        }
        ct.ThrowIfCancellationRequested();
        return cropped;
    }
}

/// <summary>Physically overwrites the selected BGRA pixels in a bounded, separate image buffer.</summary>
internal static class ChatImageOpaqueCover
{
    internal const int MaximumPixels = 8_500_000;

    internal static bool SupportsSize(int width, int height) =>
        ChatImageCropGeometry.IsSupportedSize(width, height) && (long)width * height <= MaximumPixels;

    private static bool Valid(ReadOnlySpan<byte> pixels, int width, int height, ChatImageCropBounds area) =>
        SupportsSize(width, height) && ChatImageCropGeometry.IsInside(width, height, area) && pixels.Length == width * height * 4;

    internal static byte[] CopyCoveredBgra(ReadOnlySpan<byte> source, int width, int height, ChatImageCropBounds area,
        System.Threading.CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Valid(source, width, height, area)) throw new ArgumentException("The opaque cover selection is invalid.");
        byte[] copy = source.ToArray();
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            Span<byte> row = copy.AsSpan((y * width + area.X) * 4, area.Width * 4);
            row.Clear();
            for (int i = 3; i < row.Length; i += 4) row[i] = 255;
        }
        ct.ThrowIfCancellationRequested();
        return copy;
    }

    internal static bool HasExactOpaqueCover(ReadOnlySpan<byte> output, int width, int height, ChatImageCropBounds area,
        System.Threading.CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Valid(output, width, height, area)) return false;
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = output.Slice((y * width + area.X) * 4, area.Width * 4);
            for (int i = 0; i < row.Length; i += 4)
                if ((row[i] | row[i + 1] | row[i + 2]) != 0 || row[i + 3] != 255) return false;
        }
        ct.ThrowIfCancellationRequested();
        return true;
    }
}

/// <summary>Exact centered transparent padding. Source pixels are never resampled for saving.</summary>
internal static class ChatImageCanvasFit
{
    internal const int MaximumPixels = 8_500_000;

    internal enum Background { Transparent, White, Black, Custom }
    internal enum Placement { Center, Top, Bottom, Left, Right }

    internal readonly record struct Layout(int Width, int Height, int Left, int Top);

    internal readonly record struct Rgb(byte Red, byte Green, byte Blue)
    {
        internal string Hex => $"#{Red:X2}{Green:X2}{Blue:X2}";
    }

    internal readonly record struct Choice(Layout Layout, Background Background, Rgb? Custom = null);

    internal static Rgb? ParseCustomColor(string? text)
    {
        if (text is not { Length: 7 } || text[0] != '#' || !text[1..].All(char.IsAsciiHexDigit)) return null;
        int rgb = int.Parse(text.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture);
        return new((byte)(rgb >> 16), (byte)((rgb >> 8) & 255), (byte)(rgb & 255));
    }

    internal static bool IsValidBackground(Background background, Rgb? custom) =>
        IsBackground(background) && (background == Background.Custom) == custom.HasValue;

    internal sealed class Review
    {
        private Choice? _visible;
        internal Choice? Accepted { get; private set; }

        // Any UI change after confirmation permanently retires the admitted preview.
        internal bool RetirePreview()
        {
            _visible = null;
            return Accepted is not null;
        }

        internal void MarkPreviewed(Choice choice)
        {
            if (Accepted is null) _visible = IsValidBackground(choice.Background, choice.Custom) ? choice : null;
        }

        internal bool TryConfirm(Choice? current)
        {
            if (Accepted is not null || _visible is null || _visible != current) return false;
            Accepted = _visible;
            return true;
        }

        internal bool CanUse(Choice? current) => Accepted is not null && Accepted == _visible && Accepted == current;
    }

    internal static bool SupportsSize(int width, int height) =>
        ChatImageCropGeometry.IsSupportedSize(width, height) && (long)width * height <= MaximumPixels;

    internal static Layout? Plan(int width, int height, int ratioWidth, int ratioHeight,
        Background background = Background.Transparent, Placement placement = Placement.Center)
    {
        if (!SupportsSize(width, height) || (ratioWidth, ratioHeight) is not ((1, 1) or (16, 9) or (9, 16)))
            return null;
        int scale = Math.Max((width + ratioWidth - 1) / ratioWidth, (height + ratioHeight - 1) / ratioHeight);
        return PlanExact(width, height, scale * ratioWidth, scale * ratioHeight, background, placement);
    }

    internal static Layout? PlanExact(int width, int height, string columns, string rows,
        Background background, Placement placement)
    {
        return TryPixels(columns, out int targetWidth) && TryPixels(rows, out int targetHeight)
            ? PlanExact(width, height, targetWidth, targetHeight, background, placement) : null;

        static bool TryPixels(string raw, out int pixels)
        {
            pixels = 0;
            string value = raw.Trim();
            return value is { Length: > 0 and <= 4 } && value.All(char.IsAsciiDigit)
                && int.TryParse(value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out pixels);
        }
    }

    private static Layout? PlanExact(int width, int height, int columns, int rows,
        Background background, Placement placement)
    {
        if (!SupportsSize(width, height) || !SupportsSize(columns, rows) || columns < width || rows < height
            || !IsBackground(background) || !Enum.IsDefined(placement)
            || (background == Background.Transparent && columns == width && rows == height)) return null;
        int extraWidth = columns - width, extraHeight = rows - height;
        var (left, top) = placement switch
        {
            Placement.Left => (0, extraHeight / 2),
            Placement.Right => (extraWidth, extraHeight / 2),
            Placement.Top => (extraWidth / 2, 0),
            Placement.Bottom => (extraWidth / 2, extraHeight),
            _ => (extraWidth / 2, extraHeight / 2)
        };
        return new(columns, rows, left, top);
    }

    internal static Layout? PlanAtOriginalSize(int width, int height, Background background) =>
        IsBackground(background) && background != Background.Transparent && SupportsSize(width, height)
            ? new(width, height, 0, 0) : null;

    internal static bool HasTransparency(byte[] source, int width, int height, CancellationToken ct)
    {
        ValidateSource(source, width, height, ct);
        int rowBytes = width * 4;
        for (int row = 0; row < source.Length; row += rowBytes)
        {
            ct.ThrowIfCancellationRequested();
            for (int alpha = row + 3; alpha < row + rowBytes; alpha += 4)
                if (source[alpha] != 255) return true;
        }
        ct.ThrowIfCancellationRequested();
        return false;
    }

    internal static byte[] CopyBgra(byte[] source, int width, int height, Layout layout, CancellationToken ct,
        Background background = Background.Transparent, Rgb? custom = null)
    {
        Validate(source, width, height, layout, background, custom, ct);
        var pixels = new byte[layout.Width * layout.Height * 4];
        if (background == Background.Transparent)
        {
            for (int y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                source.AsSpan(y * width * 4, width * 4)
                    .CopyTo(pixels.AsSpan(((layout.Top + y) * layout.Width + layout.Left) * 4));
            }
        }
        else
        {
            Rgb solid = SolidColor(background, custom);
            for (int y = 0; y < layout.Height; y++)
            {
                ct.ThrowIfCancellationRequested();
                for (int x = 0; x < layout.Width; x++)
                    PaintSample(source, width, height, x - layout.Left, y - layout.Top,
                        pixels, (y * layout.Width + x) * 4, background, solid);
            }
        }
        ct.ThrowIfCancellationRequested();
        return pixels;
    }

    /// <summary>Small display-only sample, with straight source alpha converted to premultiplied BGRA.</summary>
    internal static (byte[] Pixels, int Width, int Height) Preview(byte[] source, int width, int height,
        Layout layout, CancellationToken ct, Background background = Background.Transparent, Rgb? custom = null)
    {
        Validate(source, width, height, layout, background, custom, ct);
        return RenderPreview(source, width, height, layout, background, custom, ct);
    }

    /// <summary>A bounded, display-only sample of the same decoded source, preserving its original alpha.</summary>
    internal static (byte[] Pixels, int Width, int Height) PreviewOriginal(byte[] source, int width, int height,
        CancellationToken ct)
    {
        ValidateSource(source, width, height, ct);
        // Original dimensions are not an admissible no-op canvas edit.
        return RenderPreview(source, width, height, new(width, height, 0, 0), Background.Transparent, null, ct);
    }

    private static (byte[] Pixels, int Width, int Height) RenderPreview(byte[] source, int width, int height,
        Layout layout, Background background, Rgb? custom, CancellationToken ct)
    {
        double scale = Math.Min(1, Math.Min(440d / layout.Width, 310d / layout.Height));
        int columns = Math.Max(1, (int)Math.Round(layout.Width * scale));
        int rows = Math.Max(1, (int)Math.Round(layout.Height * scale));
        var pixels = new byte[columns * rows * 4];
        Rgb solid = SolidColor(background, custom);
        for (int y = 0; y < rows; y++)
        {
            ct.ThrowIfCancellationRequested();
            int sy = y * layout.Height / rows - layout.Top;
            for (int x = 0; x < columns; x++)
                PaintSample(source, width, height, x * layout.Width / columns - layout.Left, sy,
                    pixels, (y * columns + x) * 4, background, solid);
        }
        ct.ThrowIfCancellationRequested();
        return (pixels, columns, rows);
    }

    private static void PaintSample(byte[] source, int width, int height, int x, int y,
        byte[] destination, int to, Background background, Rgb solid)
    {
        bool inSource = (uint)x < width && (uint)y < height;
        bool opaque = background != Background.Transparent;
        if (!inSource)
        {
            if (opaque)
            {
                destination[to] = solid.Blue;
                destination[to + 1] = solid.Green;
                destination[to + 2] = solid.Red;
                destination[to + 3] = 255;
            }
            return;
        }

        int from = (y * width + x) * 4;
        int alpha = source[from + 3];
        int backdrop = opaque ? 255 - alpha : 0;
        // Straight-alpha source. The same integer sRGB blend powers preview and saved opaque pixels.
        destination[to] = (byte)((source[from] * alpha + solid.Blue * backdrop + 127) / 255);
        destination[to + 1] = (byte)((source[from + 1] * alpha + solid.Green * backdrop + 127) / 255);
        destination[to + 2] = (byte)((source[from + 2] * alpha + solid.Red * backdrop + 127) / 255);
        destination[to + 3] = opaque ? (byte)255 : (byte)alpha;
    }

    private static bool IsBackground(Background background) =>
        background is Background.Transparent or Background.White or Background.Black or Background.Custom;

    private static Rgb SolidColor(Background background, Rgb? custom) => background switch
    {
        Background.White => new(255, 255, 255),
        Background.Custom => custom!.Value,
        _ => default
    };

    private static void ValidateSource(byte[] source, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!SupportsSize(width, height) || source.Length != width * height * 4)
            throw new InvalidDataException("The source pixels do not match the bounded canvas.");
    }

    private static void Validate(byte[] source, int width, int height, Layout layout, Background background,
        Rgb? custom, CancellationToken ct)
    {
        ValidateSource(source, width, height, ct);
        if (!IsValidBackground(background, custom) || !Enum.GetValues<Placement>().Any(placement =>
            PlanExact(width, height, layout.Width, layout.Height, background, placement) == layout))
            throw new InvalidDataException("The reviewed image does not fit the bounded canvas.");
    }
}

/// <summary>Bounded area downsampling of straight-alpha BGRA, without changing source pixels.</summary>
internal static class ChatImageDownsize
{
    private const int LinearMaximum = ushort.MaxValue;

    // The decoder hands us straight-alpha sRGB. Look up linear-light sample
    // values before area averaging, then encode straight-alpha sRGB again.
    // Use bounded fixed-point weights and one small lookup per output channel.
    private static class Srgb
    {
        internal static readonly ushort[] ToLinear = BuildToLinear();
        internal static readonly byte[] FromLinear = BuildFromLinear();

        private static ushort[] BuildToLinear()
        {
            var values = new ushort[256];
            for (int i = 0; i < values.Length; i++)
            {
                double encoded = i / 255d;
                double linear = encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);
                values[i] = (ushort)Math.Round(linear * LinearMaximum, MidpointRounding.AwayFromZero);
            }
            return values;
        }

        private static byte[] BuildFromLinear()
        {
            var values = new byte[LinearMaximum + 1];
            // Invert at the 255 half-byte boundaries instead of evaluating
            // powers for every table entry. Round the blended fixed-point
            // linear sample before indexing this table.
            int begin = 0;
            for (int code = 0; code < byte.MaxValue; code++)
            {
                double encoded = (code + 0.5) / 255d;
                double linear = encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);
                int next = (int)Math.Ceiling(linear * LinearMaximum);
                values.AsSpan(begin, next - begin).Fill((byte)code);
                begin = next;
            }
            values.AsSpan(begin).Fill(byte.MaxValue);
            return values;
        }
    }

    internal readonly record struct Layout(int Width, int Height)
    {
        internal int LongEdge => Math.Max(Width, Height);
    }

    internal enum TargetAxis { Longest, Width, Height }

    internal static Layout? Plan(int width, int height, string text, TargetAxis axis = TargetAxis.Longest)
    {
        string value = text.Trim();
        return value is { Length: > 0 and <= 5 } && value.All(char.IsAsciiDigit)
            && int.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int target)
            ? Plan(width, height, target, axis) : null;
    }

    private static Layout? Plan(int width, int height, int target, TargetAxis axis)
    {
        if (!ChatImageCanvasFit.SupportsSize(width, height) || target < 1
            || axis is not (TargetAxis.Longest or TargetAxis.Width or TargetAxis.Height)) return null;
        bool useWidth = axis == TargetAxis.Width || (axis == TargetAxis.Longest && width >= height);
        int selected = useWidth ? width : height;
        if (target >= selected) return null;
        int other = useWidth ? height : width;
        int scaled = Math.Max(1, (int)(((long)other * target + selected / 2) / selected));
        return useWidth ? new(target, scaled) : new(scaled, target);
    }

    internal static byte[] CopyBgra(byte[] source, int width, int height, Layout layout, CancellationToken ct,
        TargetAxis axis = TargetAxis.Longest)
    {
        ct.ThrowIfCancellationRequested();
        int selected = axis switch
        {
            TargetAxis.Width => layout.Width,
            TargetAxis.Height => layout.Height,
            _ => layout.LongEdge
        };
        if (Plan(width, height, selected, axis) != layout || source.Length != width * height * 4)
            throw new InvalidDataException("The source does not match the reviewed resize.");

        int columns = layout.Width, rows = layout.Height;
        long totalWeight = (long)width * height;
        var output = new byte[columns * rows * 4];
        ushort[] toLinear = Srgb.ToLinear;
        byte[] fromLinear = Srgb.FromLinear;
        for (int y = 0; y < rows; y++)
        {
            ct.ThrowIfCancellationRequested();
            int top = y * height, bottom = (y + 1) * height;
            int firstRow = top / rows, lastRow = (bottom - 1) / rows;
            for (int x = 0; x < columns; x++)
            {
                int left = x * width, right = (x + 1) * width;
                int firstColumn = left / columns, lastColumn = (right - 1) / columns;
                long alpha = 0, blue = 0, green = 0, red = 0;
                for (int sy = firstRow; sy <= lastRow; sy++)
                {
                    if ((sy & 255) == 0) ct.ThrowIfCancellationRequested();
                    long dy = Math.Min(bottom, (sy + 1) * rows) - Math.Max(top, sy * rows);
                    for (int sx = firstColumn; sx <= lastColumn; sx++)
                    {
                        long weight = dy * (Math.Min(right, (sx + 1) * columns) - Math.Max(left, sx * columns));
                        int from = (sy * width + sx) * 4;
                        long weightedAlpha = source[from + 3] * weight;
                        alpha += weightedAlpha;
                        blue += toLinear[source[from]] * weightedAlpha;
                        green += toLinear[source[from + 1]] * weightedAlpha;
                        red += toLinear[source[from + 2]] * weightedAlpha;
                    }
                }
                int to = (y * columns + x) * 4;
                byte a = (byte)((alpha + totalWeight / 2) / totalWeight);
                output[to + 3] = a;
                if (a == 0) continue;
                output[to] = fromLinear[(int)((blue + alpha / 2) / alpha)];
                output[to + 1] = fromLinear[(int)((green + alpha / 2) / alpha)];
                output[to + 2] = fromLinear[(int)((red + alpha / 2) / alpha)];
            }
        }
        ct.ThrowIfCancellationRequested();
        return output;
    }

    internal static (byte[] Pixels, int Width, int Height) Preview(byte[] source, Layout layout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ChatImageCanvasFit.SupportsSize(layout.Width, layout.Height) || source.Length != layout.Width * layout.Height * 4)
            throw new InvalidDataException("The resized pixels are incomplete.");
        double scale = Math.Min(1, Math.Min(440d / layout.Width, 310d / layout.Height));
        int width = Math.Max(1, (int)Math.Round(layout.Width * scale));
        int height = Math.Max(1, (int)Math.Round(layout.Height * scale));
        var output = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int from = (y * layout.Height / height * layout.Width + x * layout.Width / width) * 4;
                int to = (y * width + x) * 4;
                int alpha = output[to + 3] = source[from + 3];
                for (int i = 0; i < 3; i++) output[to + i] = (byte)((source[from + i] * alpha + 127) / 255);
            }
        }
        return (output, width, height);
    }
}
