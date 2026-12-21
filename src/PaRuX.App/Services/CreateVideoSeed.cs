using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class CreateVideoSeed
{
    // Use the existing exact positive Int64 parser; a blank remains the random seed sentinel.
    internal static bool TryRead(string? text, out long seed)
    {
        if (CreateImageSeed.TryRead(text, out seed) && seed <= VideoRenderBounds.MaximumFirstClipSeed)
            return true;
        seed = -1;
        return false;
    }
}
