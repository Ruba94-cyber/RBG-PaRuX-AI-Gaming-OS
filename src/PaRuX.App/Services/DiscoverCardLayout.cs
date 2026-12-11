using System;

namespace PaRuX.Services;

/// <summary>Reserve readable card text using measured local action widths in DIPs.</summary>
internal static class DiscoverCardLayout
{
    internal const double Spacing = 12;
    internal const double MinimumDetailsWidth = 210;

    internal static double? InlineActionsWidth(double availableWidth, double measuredActionsWidth)
    {
        if (!double.IsFinite(availableWidth) || !double.IsFinite(measuredActionsWidth)
            || availableWidth <= 0 || measuredActionsWidth <= 0
            || availableWidth - MinimumDetailsWidth - Spacing < measuredActionsWidth)
            return null;
        return measuredActionsWidth;
    }
}
