using System;
using System.Collections.Generic;

namespace PaRuX.Services;

internal static class ChatImageViewerPolicy
{
    internal static int FindInitial<T>(IReadOnlyList<T> images, T requested,
        Func<T, string?> identity, Func<T, string?> path)
    {
        string? expectedId = identity(requested);
        string? expectedPath = path(requested);
        if (string.IsNullOrEmpty(expectedId) || string.IsNullOrEmpty(expectedPath)) return -1;
        int found = -1;
        for (int i = 0; i < images.Count; i++)
        {
            T candidate = images[i];
            if (!string.Equals(identity(candidate), expectedId, StringComparison.Ordinal)
                || !string.Equals(path(candidate), expectedPath, StringComparison.Ordinal)) continue;
            if (found != -1) return -1;
            found = i;
        }
        return found;
    }

    internal static (int NavigationColumns, int FileColumns, double PanelHeight, double ViewportHeight)
        Measure(double windowWidth, double windowHeight)
    {
        bool compact = !double.IsFinite(windowWidth) || windowWidth < 560;
        double height = double.IsFinite(windowHeight) ? windowHeight : 420;
        double panel = Math.Clamp(height - 110, 160, 680);
        return (compact ? 2 : 4, compact ? 2 : 3, panel, Math.Clamp(panel - 170, 100, 520));
    }
}
