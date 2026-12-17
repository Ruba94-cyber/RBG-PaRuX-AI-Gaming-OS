using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace PaRuX.Services;

internal static class ChatImageQuarterTurn
{
    internal const int NeutralBrightness = 100;
    internal const int MinimumBrightness = 50;
    internal const int MaximumBrightness = 150;
    internal const int NeutralSaturation = 100;
    internal const int MaximumSaturation = 200;

    internal const int NeutralMidtones = 100;
    internal const int MinimumMidtones = 50;
    internal const int MaximumMidtones = 200;

    internal static bool IsSupportedMidtones(int percent) => percent is >= MinimumMidtones and <= MaximumMidtones;

    internal const int NeutralContrast = 100;
    internal const int MinimumContrast = 50;
    internal const int MaximumContrast = 150;

    internal const int MaximumWarmth = 20;
    internal static bool IsSupportedWarmth(int percent) => percent is >= -MaximumWarmth and <= MaximumWarmth;
    internal static bool UsesColorWarmth(bool grayscale, int saturationPercent, int warmthPercent) =>
        !grayscale && saturationPercent != 0 && warmthPercent != 0;

    internal static bool IsSupportedContrast(int percent) => percent is >= MinimumContrast and <= MaximumContrast;

    internal static bool IsSupportedSaturation(int percent) => percent is >= 0 and <= MaximumSaturation;

    internal static bool IsSupportedBrightness(int percent) =>
        percent is >= MinimumBrightness and <= MaximumBrightness;

    internal static bool IsIdentity(int clockwiseTurns, bool mirrorHorizontally, bool mirrorVertically) =>
        (clockwiseTurns == 0 && !mirrorHorizontally && !mirrorVertically)
        || (clockwiseTurns == 2 && mirrorHorizontally && mirrorVertically);

    internal readonly record struct Choice(int Turns, bool Mirror, bool VerticalMirror, bool Grayscale, int Brightness,
        int Saturation = NeutralSaturation, int Contrast = NeutralContrast, int Midtones = NeutralMidtones, int Warmth = 0)
    {
        internal bool IsIdentity => HasIdenticalGeometry && !Grayscale
            && Brightness == NeutralBrightness && Saturation == NeutralSaturation && Contrast == NeutralContrast && Midtones == NeutralMidtones && Warmth == 0;
        internal bool HasIdenticalGeometry => ChatImageQuarterTurn.IsIdentity(Turns, Mirror, VerticalMirror);
        internal bool IsValid => Turns is >= 0 and <= 3 && IsSupportedBrightness(Brightness) && IsSupportedSaturation(Saturation) && IsSupportedContrast(Contrast) && IsSupportedMidtones(Midtones) && IsSupportedWarmth(Warmth);
    }

    /// <summary>Bounded settings-only history for one open edit preview.</summary>
    internal sealed class EditHistory
    {
        internal const int Limit = 32;
        private readonly System.Collections.Generic.List<Choice> _choices = new(Limit);
        private int _index = -1;
        internal bool CanUndo => _index > 0;
        internal bool CanRedo => _index + 1 < _choices.Count;

        internal void Record(Choice choice)
        {
            if (!choice.IsValid || (_index >= 0 && _choices[_index] == choice)) return;
            if (CanRedo) _choices.RemoveRange(_index + 1, _choices.Count - _index - 1);
            if (_choices.Count == Limit) _choices.RemoveAt(0);
            _choices.Add(choice);
            _index = _choices.Count - 1;
        }

        internal Choice? Undo() => CanUndo ? _choices[--_index] : null;
        internal Choice? Redo() => CanRedo ? _choices[++_index] : null;
    }

    /// <summary>A save can use only the last rendered settings accepted by the user.</summary>
    internal sealed class Review
    {
        private Choice? _preview;
        internal Choice? Accepted { get; private set; }

        internal bool BeginPreview()
        {
            _preview = null;
            return Accepted is null;
        }

        internal void MarkRendered(Choice choice)
        {
            if (Accepted is null && choice.IsValid) _preview = choice;
        }

        internal bool TryConfirm(Choice choice)
        {
            if (Accepted is not null || _preview != choice || choice.IsIdentity) return false;
            Accepted = choice;
            return true;
        }

        internal bool CanSave(Choice choice) => Accepted == choice && _preview == choice;
    }

    internal static (byte[] Pixels, int Width, int Height) CopyBgra(
        byte[] source, int width, int height, Choice choice, CancellationToken ct = default) =>
        CopyBgra(source, width, height, choice.Turns, ct, choice.Mirror, choice.VerticalMirror, choice.Grayscale, choice.Brightness, choice.Saturation, choice.Contrast, choice.Midtones, choice.Warmth);

    internal static (byte[] Pixels, int Width, int Height) CopyBgra(
        byte[] source, int width, int height, int clockwiseTurns, CancellationToken ct = default,
        bool mirrorHorizontally = false, bool mirrorVertically = false, bool grayscale = false,
        int brightnessPercent = NeutralBrightness, int saturationPercent = NeutralSaturation, int contrastPercent = NeutralContrast,
        int midtonesPercent = NeutralMidtones, int warmthPercent = 0) =>
        CopyOutputSample(source, width, height, new(clockwiseTurns, mirrorHorizontally, mirrorVertically,
            grayscale, brightnessPercent, saturationPercent, contrastPercent, midtonesPercent, warmthPercent), null, ct);

    // Sample the transformed output grid, not a pre-scaled source. Sampling and
    // reflection do not commute, so scaling first can show the wrong edge pixels.
    internal static (byte[] Pixels, int Width, int Height) PreviewBgra(byte[] source, int width, int height,
        Choice choice, CancellationToken ct = default) => CopyOutputSample(source, width, height, choice, 310, ct);

    private static (byte[] Pixels, int Width, int Height) CopyOutputSample(byte[] source, int width, int height,
        Choice choice, int? previewEdge, CancellationToken ct)
    {
        var (clockwiseTurns, mirrorHorizontally, mirrorVertically, grayscale,
            brightnessPercent, saturationPercent, contrastPercent, midtonesPercent, warmthPercent) = choice;
        ct.ThrowIfCancellationRequested();
        if (!ChatImageCropGeometry.IsSupportedSize(width, height)
            || source.Length != width * height * 4 || clockwiseTurns is < 0 or > 3
            || !IsSupportedBrightness(brightnessPercent) || !IsSupportedSaturation(saturationPercent)
            || !IsSupportedContrast(contrastPercent) || !IsSupportedMidtones(midtonesPercent) || !IsSupportedWarmth(warmthPercent))
            throw new ArgumentException("The image buffer or rotation is invalid.");
        int destinationWidth = (clockwiseTurns & 1) == 0 ? width : height;
        int destinationHeight = (clockwiseTurns & 1) == 0 ? height : width;
        double scale = previewEdge is { } edge ? Math.Min(1, (double)edge / Math.Max(destinationWidth, destinationHeight)) : 1;
        int outputWidth = Math.Max(1, (int)Math.Round(destinationWidth * scale));
        int outputHeight = Math.Max(1, (int)Math.Round(destinationHeight * scale));
        var rotated = new byte[outputWidth * outputHeight * 4];
        ReadOnlySpan<uint> input = MemoryMarshal.Cast<byte, uint>(source.AsSpan());
        Span<uint> output = MemoryMarshal.Cast<byte, uint>(rotated.AsSpan());
        for (int y = 0; y < outputHeight; y++)
        {
            ct.ThrowIfCancellationRequested();
            int offset = y * outputWidth;
            int fullY = outputHeight == destinationHeight ? y : y * destinationHeight / outputHeight;
            int rotatedY = mirrorVertically ? destinationHeight - 1 - fullY : fullY;
            for (int x = 0; x < outputWidth; x++)
            {
                // Mirror in the displayed frame, after applying the selected rotation.
                int fullX = outputWidth == destinationWidth ? x : x * destinationWidth / outputWidth;
                int rotatedX = mirrorHorizontally ? destinationWidth - 1 - fullX : fullX;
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
        bool warmOrCool = UsesColorWarmth(grayscale, saturationPercent, warmthPercent);
        if (grayscale || saturationPercent != NeutralSaturation || brightnessPercent != NeutralBrightness
            || contrastPercent != NeutralContrast || midtonesPercent != NeutralMidtones || warmOrCool)
        {
            // Operate on owned, premultiplied sRGB bytes. Clamp every adjusted
            // channel to the original alpha, including transparent pixels.
            byte[]? midtones = midtonesPercent == NeutralMidtones ? null : CreateMidtoneTable(midtonesPercent, ct);
            int rowBytes = outputWidth * 4;
            for (int begin = 0; begin < rotated.Length; begin += rowBytes)
            {
                ct.ThrowIfCancellationRequested();
                for (int i = begin, end = begin + rowBytes; i < end; i += 4)
                {
                    byte alpha = rotated[i + 3];
                    if (grayscale || saturationPercent != NeutralSaturation)
                    {
                        int y = PremultipliedLuma(rotated[i], rotated[i + 1], rotated[i + 2]);
                        int amount = grayscale ? 0 : saturationPercent;
                        for (int channel = i; channel < i + 3; channel++)
                            rotated[channel] = (byte)Math.Clamp((100 * y + (rotated[channel] - y) * amount + 50) / 100, 0, alpha);
                    }
                    if (warmOrCool)
                    {
                        // Bounded red/blue balance in premultiplied sRGB; green and alpha are unchanged at this step.
                        rotated[i] = (byte)Math.Min(alpha, (rotated[i] * (100 - warmthPercent) + 50) / 100);
                        rotated[i + 2] = (byte)Math.Min(alpha, (rotated[i + 2] * (100 + warmthPercent) + 50) / 100);
                    }
                    if (contrastPercent != NeutralContrast)
                    {
                        // Contrast about straight-color midgray, expressed in premultiplied bytes.
                        // Keep the pivot at alpha / 2 without rounding it to a whole byte first.
                        for (int channel = i; channel < i + 3; channel++)
                            rotated[channel] = (byte)Math.Clamp(
                                (100 * alpha + (2 * rotated[channel] - alpha) * contrastPercent + 100) / 200, 0, alpha);
                    }
                    if (midtones is not null)
                    {
                        int row = alpha << 8;
                        for (int channel = i; channel < i + 3; channel++)
                            rotated[channel] = midtones[row + Math.Min(rotated[channel], alpha)];
                    }
                    if (brightnessPercent != NeutralBrightness)
                    {
                        for (int channel = i; channel < i + 3; channel++)
                            rotated[channel] = (byte)Math.Min(alpha, (rotated[channel] * brightnessPercent + 50) / 100);
                    }
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return (rotated, outputWidth, outputHeight);
    }

    internal static byte PremultipliedLuma(byte blue, byte green, byte red) =>
        (byte)((19 * blue + 183 * green + 54 * red + 128) >> 8);

    /// <summary>Canonical straight-alpha representation for lossless PNG readback
    /// of the reviewed premultiplied transform. Transparent RGB is always zero.</summary>
    internal static void PrepareStraightPngPixels(Span<byte> pixels, CancellationToken ct)
    {
        if (pixels.Length == 0 || pixels.Length % 4 != 0)
            throw new ArgumentException("Expected complete BGRA pixels.");
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 0x3fff) == 0) ct.ThrowIfCancellationRequested();
            int alpha = pixels[i + 3];
            for (int channel = i; channel < i + 3; channel++)
            {
                int premultiplied = pixels[channel];
                if (premultiplied > alpha)
                    throw new InvalidDataException("Expected premultiplied BGRA pixels.");
                pixels[channel] = alpha == 0 ? (byte)0
                    : (byte)((premultiplied * 255 + alpha / 2) / alpha);
            }
        }
        ct.ThrowIfCancellationRequested();
    }

    internal static bool MatchesStraightPngReadback(byte[] expected, byte[] observed, CancellationToken ct)
    {
        if (expected.Length == 0 || expected.Length != observed.Length || expected.Length % 4 != 0) return false;
        for (int offset = 0; offset < expected.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int length = Math.Min(expected.Length - offset, 16 * 1024);
            if (!expected.AsSpan(offset, length).SequenceEqual(observed.AsSpan(offset, length))) return false;
            offset += length;
        }
        ct.ThrowIfCancellationRequested();
        return true;
    }

    private static byte[] CreateMidtoneTable(int percent, CancellationToken ct)
    {
        // Correct straight sRGB values, then premultiply again. Use a bounded
        // lookup table so image size does not determine the number of powers.
        var table = new byte[256 * 256];
        double exponent = 100d / percent;
        for (int alpha = 1; alpha <= 255; alpha++)
        {
            ct.ThrowIfCancellationRequested();
            int row = alpha << 8;
            for (int value = 1; value < alpha; value++)
                table[row + value] = (byte)Math.Round(alpha * Math.Pow((double)value / alpha, exponent));
            table[row + alpha] = (byte)alpha;
        }
        return table;
    }
}
