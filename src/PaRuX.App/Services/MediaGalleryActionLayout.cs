using System;

namespace PaRuX.Services;

/// <summary>Chooses a gallery action row from actual measured widths in DIPs.</summary>
internal static class MediaGalleryActionLayout
{
    internal const double Gap = 8;

    internal static bool FitsSingleRow(double availableWidth, ReadOnlySpan<double> widths)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0 || widths.IsEmpty) return false;
        foreach (double width in widths)
            if (!double.IsFinite(width) || width < 0) return false;

        double required = Gap * (widths.Length - 1);
        foreach (double width in widths) required += width;
        return required <= availableWidth;
    }
}
