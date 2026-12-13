namespace PaRuX.Server;

/// <summary>A bounded, complete document inventory or no result. Callers must never reconcile deletions from a partial scan.</summary>
internal static class RagFolderScan
{
    // Observations include unsupported files and folders, so this is deliberately
    // well above a 100,000-document source. Bound retained names separately.
    internal const int MaximumObservedEntries = 1_000_000;
    internal const long MaximumRetainedPathCharacters = 64L * 1024 * 1024;
    internal const int MaximumDepth = 128;
    private const string KeepIndex = " The existing index was kept.";
    private const string SplitSource = " Add narrower folders as separate sources.";
    private const FileAttributes RecallAttributes = (FileAttributes)0x00440000; // RecallOnOpen/RecallOnDataAccess
    private const FileAttributes UnsafeAttributes =
        FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device | RecallAttributes;
    private const FileAttributes ExcludedAttributes = FileAttributes.Hidden | FileAttributes.System;
    private static readonly EnumerationOptions Shallow = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0 // Observe and count excluded entries without entering them.
    };

    internal static List<string> Scan(string folder, Action requireAdmission, Func<string, bool> canExtract) =>
        Scan(folder, requireAdmission, canExtract, path => Directory.EnumerateFileSystemEntries(path, "*", Shallow),
            File.GetAttributes);

    internal static List<string> Scan(string folder, Action requireAdmission, Func<string, bool> canExtract,
        Func<string, IEnumerable<string>> enumerate, Func<string, FileAttributes> attributes,
        int maximumEntries = MaximumObservedEntries, int maximumDepth = MaximumDepth,
        long maximumRetainedPathCharacters = MaximumRetainedPathCharacters)
    {
        requireAdmission();
        long retainedPathCharacters = 0;
        try
        {
            // Validate the configured root and every ancestor root-first. In particular
            // do not inspect a child through a known reparse/offline parent.
            var ancestors = new Stack<string>();
            for (DirectoryInfo? path = new(Path.GetFullPath(folder)); path is not null; path = path.Parent)
            {
                if (ancestors.Count > MaximumDepth)
                    throw OverBudget("depth");
                ancestors.Push(path.FullName);
            }
            foreach (string ancestor in ancestors)
                RequireOrdinaryDirectory(ReadAttributes(ancestor));

            var files = new List<string>();
            var directories = new Stack<(string Path, int Depth)>();
            RetainPath(folder);
            directories.Push((folder, 0)); // Retain original path spelling for existing index identity.
            int observed = 0;
            while (directories.TryPop(out var directory))
            {
                retainedPathCharacters -= directory.Path.Length;
                RequireOrdinaryDirectory(ReadAttributes(directory.Path));
                requireAdmission();
                var children = new List<(string Path, int Depth)>();
                using IEnumerator<string> entries = enumerate(directory.Path).GetEnumerator();
                while (true)
                {
                    requireAdmission(); // Even if there are no yielded files in this directory.
                    bool more = entries.MoveNext();
                    requireAdmission(); // A retired caller cannot use the last exhausted observation.
                    if (!more) break;
                    if (++observed > maximumEntries)
                        throw OverBudget("entry");
                    string entry = entries.Current;
                    FileAttributes flags = ReadAttributes(entry);
                    if ((flags & ExcludedAttributes) != 0) continue;
                    if ((flags & UnsafeAttributes) != 0)
                        throw UncertainEntry();
                    if ((flags & FileAttributes.Directory) != 0)
                    {
                        if (directory.Depth >= maximumDepth)
                            throw OverBudget("depth");
                        RetainPath(entry);
                        children.Add((entry, directory.Depth + 1));
                    }
                    else if (canExtract(entry))
                    {
                        RetainPath(entry);
                        files.Add(entry);
                    }
                }

                for (int i = children.Count - 1; i >= 0; i--)
                    directories.Push(children[i]);
            }
            requireAdmission();
            return files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "Could not complete the document folder scan. The existing index was kept.", ex);
        }

        void RetainPath(string path)
        {
            if (path.Length > maximumRetainedPathCharacters - retainedPathCharacters)
                throw OverBudget("retained path");
            retainedPathCharacters += path.Length;
        }

        FileAttributes ReadAttributes(string path)
        {
            requireAdmission();
            FileAttributes result = attributes(path);
            requireAdmission();
            return result;
        }
    }

    private static void RequireOrdinaryDirectory(FileAttributes attributes)
    {
        if ((attributes & UnsafeAttributes) != 0) throw UncertainEntry();
        if ((attributes & FileAttributes.Directory) == 0)
            throw new IOException("A document source path component is not an ordinary directory.");
    }

    private static InvalidOperationException OverBudget(string kind) =>
        new("The document folder scan exceeded its " + kind + " limit." + KeepIndex + SplitSource);

    private static InvalidOperationException UncertainEntry() =>
        new("A linked, offline or non-ordinary entry prevented a complete document folder scan." + KeepIndex
            + " Choose an ordinary local folder with available files.");

}
