using System;
using System.IO;

namespace PaRuX.Services;

internal static class StoryMissingCopyPath
{
    internal static bool IsAbsentManagedWindowsLeaf(string path, string id, string folder) =>
        OperatingSystem.IsWindows() && ChatVideoRangePolicy.IsOrdinaryWindowsMp4Path(path)
        && PositivelyAbsent(path, id, folder,
            current => StoryNarrationWav.RequireOrdinaryWindowsStagePath(current, directory: true),
            File.GetAttributes, static (directory, leaf) => Directory.EnumerateFileSystemEntries(directory, leaf,
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive }));

    internal static bool IsAbsentManagedWindowsPngLeaf(string path, string leaf, string folder) =>
        OperatingSystem.IsWindows() && leaf.EndsWith(".png", StringComparison.Ordinal)
        && PositivelyAbsent(path, leaf[..^4], folder,
            current => StoryNarrationWav.RequireOrdinaryWindowsStagePath(current, directory: true),
            File.GetAttributes, static (directory, name) => Directory.EnumerateFileSystemEntries(directory, name,
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive }),
            extension: ".png");

    // Absence is an observation, not a held directory lease.
    // This probe never opens or changes the leaf. Enumeration also rejects a named
    // entry for which metadata is unavailable (such as a dangling link).
    internal static bool PositivelyAbsent(string path, string id, string folder, Action<string> requireOrdinaryDirectory,
        Func<string, FileAttributes> attributes, Func<string, string, System.Collections.Generic.IEnumerable<string>> enumerate,
        string extension = ".mp4")
    {
        try
        {
            if (extension is not (".mp4" or ".png") || !LocalStoryboardRenderArchive.IsCanonicalId(id) || !Path.IsPathFullyQualified(path)
                || !Path.IsPathFullyQualified(folder) || Path.GetFullPath(path) != path || Path.GetFullPath(folder) != folder
                || !string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFileName(path), id + extension, StringComparison.OrdinalIgnoreCase))
                return false;
            requireOrdinaryDirectory(folder);
            try { _ = attributes(path); return false; }
            catch (FileNotFoundException) { }
            using (var entries = enumerate(folder, Path.GetFileName(path)).GetEnumerator())
                if (entries.MoveNext()) return false;
            requireOrdinaryDirectory(folder);
            try { _ = attributes(path); return false; }
            catch (FileNotFoundException) { return true; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException) { return false; }
    }
}
