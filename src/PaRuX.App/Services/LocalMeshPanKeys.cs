using System.Numerics;
using Windows.System;

namespace PaRuX.Services;

internal static class LocalMeshPanKeys
{
    internal static bool TryDelta(VirtualKey key, out Vector2 delta)
    {
        const float step = 12;
        delta = key switch
        {
            VirtualKey.Left => new(-step, 0),
            VirtualKey.Right => new(step, 0),
            VirtualKey.Up => new(0, -step),
            VirtualKey.Down => new(0, step),
            _ => Vector2.Zero
        };
        return delta != Vector2.Zero;
    }
}
