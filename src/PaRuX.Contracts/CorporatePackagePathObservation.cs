namespace PaRuX.Contracts;

internal enum DirectoryObservation { Missing, Ordinary, Unconfirmed }

/// <summary>Read-only observations of package metadata, never a filesystem lease.</summary>
internal static class CorporatePackagePathObservation
{
    internal const FileAttributes UnavailableLocalPath =
        FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline;

    internal static DirectoryObservation InspectDirectoryChain(string fullPath, Func<string, FileAttributes>? readAttributes = null)
    {
        readAttributes ??= File.GetAttributes;
        var chain = new Stack<string>();
        for (string? directory = Path.TrimEndingDirectorySeparator(fullPath);
            directory != null;
            directory = Path.GetDirectoryName(directory))
            chain.Push(directory);

        // Inspect ancestors before descendants so an observed redirect is never
        // traversed to inspect a package file. This is not a handle
        // lease and does not prove identity across names changing concurrently.
        while (chain.TryPop(out string? directory))
        {
            FileAttributes attributes;
            try { attributes = readAttributes(directory); }
            catch (FileNotFoundException) { return DirectoryObservation.Missing; }
            catch (DirectoryNotFoundException) { return DirectoryObservation.Missing; }
            if ((attributes & UnavailableLocalPath) != 0 ||
                (attributes & FileAttributes.Directory) == 0)
                return DirectoryObservation.Unconfirmed;
        }

        return DirectoryObservation.Ordinary;
    }

}
