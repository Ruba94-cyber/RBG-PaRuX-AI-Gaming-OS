using System;
using System.Numerics;

namespace PaRuX.Services;

internal readonly record struct LocalGlbPreviewCamera(double Yaw, double Pitch, double Zoom, int Direction, Vector2 Pan)
{
    internal bool KeepModelPositions { get; init; }

    internal static LocalGlbPreviewCamera Default => new(35, 55, 1, 0, default);
    internal LocalGlbPreviewCamera? FitFrame(bool isAttached, bool isDragging, Func<bool>? ownsPreview)
    {
        if (!isAttached || isDragging || !LocalGlbPreviewDirection.TryRead(Direction, ownsPreview, out _))
            return null;
        return this with { Zoom = Default.Zoom, Pan = Default.Pan };
    }
}
