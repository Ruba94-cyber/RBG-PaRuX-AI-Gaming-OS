using System;
using System.IO;
using System.Linq;

namespace PaRuX.Services;

internal static class GameModDropInReviewPolicy
{
    internal static bool CanRemove(string? state, string? archiveState) =>
        archiveState == "none" && state is "installed" or "missing";

    internal static bool CanStageBackup(string? state, string? archiveState, string? hash) =>
        state == "installed" && archiveState is "none" or "pending" &&
        hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    internal static bool Matches(string? expectedHash, string? expectedFolder, string? expectedAsset,
        string? actualHash, string? actualFolder, string? actualAsset)
    {
        if (expectedHash is not { Length: 64 } || !expectedHash.All(Uri.IsHexDigit) ||
            !string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(expectedAsset) || string.IsNullOrWhiteSpace(actualAsset) ||
            !string.Equals(expectedAsset.Replace('\\', '/'), actualAsset.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            if (string.IsNullOrWhiteSpace(expectedFolder) || string.IsNullOrWhiteSpace(actualFolder) ||
                !Path.IsPathFullyQualified(expectedFolder) || !Path.IsPathFullyQualified(actualFolder))
                return false;
            StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedFolder)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(actualFolder)), pathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
