using System;

namespace PaRuX.Services;

internal static class LocalGlbPreviewDirection
{
    // Keep indexes 0–3 stable for the camera carried between original and revised views.
    internal static bool TryRead(int selection, Func<bool>? ownsPreview, out PrintableStlViewport.AxisView? axis)
    {
        axis = null;
        if (selection is < 0 or > 6 || !IsCurrent(ownsPreview)) return false;
        axis = selection switch
        {
            1 => PrintableStlViewport.AxisView.Top,
            2 => PrintableStlViewport.AxisView.Front,
            3 => PrintableStlViewport.AxisView.Side,
            4 => PrintableStlViewport.AxisView.Bottom,
            5 => PrintableStlViewport.AxisView.Rear,
            6 => PrintableStlViewport.AxisView.OppositeSide,
            _ => null // Free orbit.
        };
        return true;
    }

    internal static bool IsCurrent(Func<bool>? ownsPreview) => ownsPreview?.Invoke() != false;
}
