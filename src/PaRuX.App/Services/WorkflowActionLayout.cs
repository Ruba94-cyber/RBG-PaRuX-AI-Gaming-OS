using System;

namespace PaRuX.Services;

/// <summary>Layout choice from genuine WinUI measured DIPs, not desktop pixel resolution or translated labels.</summary>
internal static class WorkflowActionLayout
{
    internal const double Spacing = 8;

    internal const double MinimumVersionDetailsWidth = 160;

    internal static double? InlineVersionActionsWidth(double availableWidth, double measuredActionsWidth) =>
        double.IsFinite(measuredActionsWidth) && measuredActionsWidth > 0
            && FitsOneRow(availableWidth, [MinimumVersionDetailsWidth, measuredActionsWidth])
            ? measuredActionsWidth : null;

    internal static bool FitsOneRow(double availableWidth, ReadOnlySpan<double> childWidths)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0 || childWidths.IsEmpty) return false;
        double remaining = availableWidth;
        for (int i = 0; i < childWidths.Length; i++)
        {
            double width = childWidths[i];
            if (!double.IsFinite(width) || width < 0) return false;
            remaining -= width + (i == 0 ? 0 : Spacing);
            if (remaining < 0) return false;
        }
        return true;
    }
}
