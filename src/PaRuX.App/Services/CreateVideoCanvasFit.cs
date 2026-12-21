using System;
using System.Globalization;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class CreateVideoCanvasFit
{
    internal static ChatImageCanvasFit.Layout? Plan(VideoStartImageHeader.ImageInfo source, double width, double height)
    {
        if (source.Format != "png" || !IsDimension(width) || !IsDimension(height)
            || VideoStartImageUpload.MatchesAspectRatio(source.Width, source.Height, (int)width, (int)height))
            return null;

        return ChatImageCanvasFit.PlanExact(source.Width, source.Height, ((int)width).ToString(CultureInfo.InvariantCulture),
            ((int)height).ToString(CultureInfo.InvariantCulture), ChatImageCanvasFit.Background.Transparent,
            ChatImageCanvasFit.Placement.Center);

        static bool IsDimension(double value) => double.IsFinite(value) && value is >= 256 and <= 3840
            && value == Math.Truncate(value);
    }

    internal sealed class Prepared(
        long visit, long selection, long model, long canvasRevision, VideoStartImageUpload.ReviewedBytes original,
        ChatImageCanvasFit.Layout layout, byte[] png)
    {
        private readonly byte[] _png = png;
        private readonly VideoStartImageUpload.ReviewedBytes _derived = new(png);
        internal int Width => layout.Width;
        internal int Height => layout.Height;

        internal bool Owns(long currentVisit, long currentSelection, long? currentModel, long currentCanvasRevision,
            VideoStartImageUpload.ReviewedBytes? currentOriginal, double width, double height) =>
            visit == currentVisit && selection == currentSelection && model == currentModel
            && canvasRevision == currentCanvasRevision
            && ReferenceEquals(original, currentOriginal) && width == Width && height == Height;

        internal byte[] ForUpload(byte[] currentSource)
        {
            if (!original.Matches(currentSource) || !_derived.Matches(_png)
                || VideoStartImageHeader.Inspect(_png) is not { Format: "png" } header
                || header.Width != Width || header.Height != Height)
                throw new System.IO.InvalidDataException("The selected video canvas or its original PNG changed.");
            return (byte[])_png.Clone();
        }
    }
}
