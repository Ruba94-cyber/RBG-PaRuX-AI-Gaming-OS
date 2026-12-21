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

    // Absence is an observation, not a held directory lease. Never open,
    // delete, rename or write the old path. Enumeration also rejects a named
    // entry for which metadata is unavailable (such as a dangling link).
    internal static bool PositivelyAbsent(string path, string id, string folder, Action<string> requireOrdinaryDirectory,
        Func<string, FileAttributes> attributes, Func<string, string, System.Collections.Generic.IEnumerable<string>> enumerate)
    {
        try
        {
            if (!LocalStoryboardRenderArchive.IsCanonicalId(id) || !Path.IsPathFullyQualified(path)
                || !Path.IsPathFullyQualified(folder) || Path.GetFullPath(path) != path || Path.GetFullPath(folder) != folder
                || !string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFileName(path), id + ".mp4", StringComparison.OrdinalIgnoreCase))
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
