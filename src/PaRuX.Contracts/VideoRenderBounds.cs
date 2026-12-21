namespace PaRuX.Contracts;

internal static class VideoRenderBounds
{
    internal const int MaximumClips = 128;

    // Reserve room for every legal continuation while keeping clip one exact.
    internal const long MaximumFirstClipSeed = long.MaxValue - (MaximumClips - 1);
}
