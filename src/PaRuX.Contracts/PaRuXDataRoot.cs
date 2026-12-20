namespace PaRuX.Contracts;

/// <summary>
/// The one place PaRuX's per-user data directory is defined.
///
/// Everything durable lives under it: conversations, memory, the RAG index, settings, paired-device
/// credentials, downloaded models and installed runtimes. Resolving it in one place is what keeps a
/// component from inventing its own location and stranding the user's data somewhere nothing else
/// reads.
/// </summary>
public static class PaRuXDataRoot
{
    private const string FolderName = "PaRuX";
    /// <summary>Marker of the DISCONTINUED Standard Portable ZIP. It is no longer produced; it is still recognised so a
    /// package extracted earlier keeps resolving its adjacent PaRuXData (no user loses data). The product now has two
    /// distributions: the MSI and Corporate Lite (<see cref="CorporateMode.MarkerFileName"/>).</summary>
    public const string LegacyStandardPortableMarkerFileName = "parux.portable";

    /// <summary>True for an old Standard Portable copy: it carries the retired marker and is not a Corporate package.</summary>
    public static bool IsLegacyStandardPortable(string baseDirectory)
    {
        try
        {
            bool legacy = false;
            foreach (string root in PackageSearchDirectories(baseDirectory))
            {
                if (System.IO.File.Exists(System.IO.Path.Combine(root, CorporateMode.MarkerFileName))) return false;
                if (System.IO.File.Exists(System.IO.Path.Combine(root, LegacyStandardPortableMarkerFileName))) legacy = true;
            }
            return legacy;
        }
        catch (Exception) { return false; }
    }

    private static readonly object Gate = new();
    private static string? _resolved;

    /// <summary>
    /// %LOCALAPPDATA%\PaRuX by default. A process-local absolute override is supported for
    /// isolated integration/UI-test child processes; normal launches never set it.
    /// </summary>
    public static string Path
    {
        get
        {
            if (_resolved != null) return _resolved;
            lock (Gate)
            {
                _resolved ??= DefaultLocation();
                return _resolved;
            }
        }
    }

    /// <summary>Observe only a location already selected by startup. Does not
    /// trigger portable folder discovery or creation.</summary>
    internal static string? ReadResolvedPath() => Volatile.Read(ref _resolved);

    public static string Combine(params string[] parts)
    {
        string[] all = new string[parts.Length + 1];
        all[0] = Path;
        Array.Copy(parts, 0, all, 1, parts.Length);
        return System.IO.Path.Combine(all);
    }

    /// <summary>Folder for user-visible content (meeting notes, saved web pages). A normal install keeps it under
    /// Documents\PaRuX\<paramref name="leaf"/>; the Portable and Corporate packages keep it inside PaRuXData so that
    /// deleting the package folder leaves nothing behind in the host user's profile.</summary>
    public static string UserContentRoot(string leaf) => ResolveUserContentRoot(
        leaf, AppContext.BaseDirectory, Path, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

    internal static string ResolveUserContentRoot(string leaf, string baseDirectory, string dataRoot, string documents) =>
        FindPortableDataRoot(baseDirectory) is { } portable
            ? System.IO.Path.Combine(portable, "user-content", leaf)
            : System.IO.Path.Combine(documents, "PaRuX", leaf);

    /// <summary>Test seam: forces the next <see cref="Path"/> access to resolve again.</summary>
    internal static void ResetForTests() { lock (Gate) { _resolved = null; } }

    /// <summary>Test seam: points the whole process at an isolated directory. The test suite sets
    /// this before anything else runs, because several suites exercise the real stores and would
    /// otherwise create and mutate files inside the developer&apos;s own installation.</summary>
    internal static void UseForTests(string directory)
    {
        lock (Gate) { _resolved = directory; }
    }

    /// <summary>The location computed without touching the disk, so the naming rule can be
    /// asserted directly.</summary>
    internal static string DefaultLocation() => ResolveDefaultLocation(
        AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PARUX_DATA_ROOT"), PackageIdentity.FamilyName,
        IsExplicitWindowsCorporate());

    /// <summary>Portable marker wins over inherited/machine-wide environment
    /// overrides, which must not silently redirect a USB edition into some
    /// unrelated host user's profile. Pure with respect to process environment.</summary>
    internal static string ResolveDefaultLocation(string baseDirectory, string? overrideRoot, string? packageFamilyName = null,
        bool explicitWindowsCorporate = false)
    {
        string? portableRoot = FindPortableDataRoot(baseDirectory, explicitWindowsCorporate);
        if (portableRoot != null) return portableRoot;

        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            if (explicitWindowsCorporate) RequireLocalWindowsPath(overrideRoot);
            if (System.IO.Path.IsPathFullyQualified(overrideRoot))
                return System.IO.Path.GetFullPath(overrideRoot);
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Microsoft Store (MSIX) edition: use the real per-package folder so Desktop, Core and child
        // processes share one location and nothing lands in an unpackaged install's %LOCALAPPDATA%\PaRuX.
        string profileRoot = PackageIdentity.IsValidFamilyName(packageFamilyName)
            ? PackageIdentity.PackagedDataRoot(localAppData, packageFamilyName!)
            : System.IO.Path.Combine(localAppData, FolderName);
        if (explicitWindowsCorporate) RequireLocalWindowsPath(profileRoot);
        return profileRoot;
    }

    /// <summary>Folder name of the application payload inside the layered portable packages
    /// (PaRuX.exe launcher and PaRuXData sit one level above it).</summary>
    public const string PackageAppFolderName = "app";
    private const string DataFolderName = "PaRuXData";
    /// <summary>The Desktop runs from app\, the Core from app\PaRuX.Server\: the package root is
    /// at most this many levels above the running program.</summary>
    internal const int MaxPackageDepth = 3;

    /// <summary>The program folder followed by up to <see cref="MaxPackageDepth"/> ancestors, nearest first.</summary>
    internal static IEnumerable<string> PackageSearchDirectories(string baseDirectory)
    {
        string? current = System.IO.Path.GetFullPath(baseDirectory);
        for (int level = 0; level <= MaxPackageDepth && !string.IsNullOrEmpty(current); level++)
        {
            yield return current;
            string trimmed = current.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            current = System.IO.Path.GetDirectoryName(trimmed);
        }
    }

    /// <summary>Where the portable data folder sits relative to a directory that carries a marker.
    /// Legacy ZIPs and the MSI keep PaRuXData beside the marker; the layered package keeps the
    /// marker in <c>app\</c> and PaRuXData beside <c>app\</c> (the package root).</summary>
    private static IEnumerable<string> DataFolderCandidates(string markerDirectory)
    {
        yield return System.IO.Path.Combine(markerDirectory, DataFolderName);
        string trimmed = markerDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        if (string.Equals(System.IO.Path.GetFileName(trimmed), PackageAppFolderName, StringComparison.OrdinalIgnoreCase) &&
            System.IO.Path.GetDirectoryName(trimmed) is { Length: > 0 } packageRoot)
            yield return System.IO.Path.Combine(packageRoot, DataFolderName);
    }

    /// <summary>The program that startup entries, shortcuts and Jump Lists must start. In the layered portable
    /// packages the running application is <c>app\PaRuX.exe</c> but the visible entry point is the launcher at the
    /// package root (<c>PaRuX.exe</c>, beside <c>app\</c>): pointing at it keeps the Job Object, the working
    /// directory and the root layout intact. Anywhere else (MSI, MSIX, development) it is the running program itself.</summary>
    public static string? LaunchTargetFor(string? processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath)) return processPath;
        try
        {
            string full = System.IO.Path.GetFullPath(processPath);
            string? appDirectory = System.IO.Path.GetDirectoryName(full);
            if (appDirectory == null ||
                !string.Equals(System.IO.Path.GetFileName(appDirectory), PackageAppFolderName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(System.IO.Path.GetFileName(full), "PaRuX.exe", StringComparison.OrdinalIgnoreCase))
                return processPath;
            bool layered = System.IO.File.Exists(System.IO.Path.Combine(appDirectory, LegacyStandardPortableMarkerFileName)) ||
                           System.IO.File.Exists(System.IO.Path.Combine(appDirectory, CorporateMode.MarkerFileName));
            string? packageRoot = System.IO.Path.GetDirectoryName(appDirectory);
            if (!layered || packageRoot == null) return processPath;
            string launcher = System.IO.Path.Combine(packageRoot, "PaRuX.exe");
            return System.IO.File.Exists(launcher) ? launcher : processPath;
        }
        catch (Exception) { return processPath; }
    }

    /// <summary>Pure directory boundary for tests and normal executable/server startup.
    /// The marker must sit adjacent to a real PaRuXData directory (or, in the layered package,
    /// in <c>app\</c> with PaRuXData beside <c>app\</c>). Environment-only
    /// corporate UI tests do not accidentally inherit a sibling directory.</summary>
    /// <summary>Recognizes a physically extracted Standard/Corporate ZIP, from
    /// the Desktop exe folder or the nested PaRuX.Server Core directory, searching up to three
    /// levels (Core in app\PaRuX.Server\ reaches the package root). A marker
    /// alone is insufficient: PaRuXData must also exist (Corporate creates it, see below).</summary>
    public static string? FindPortableDataRoot(string baseDirectory) =>
        FindPortableDataRoot(baseDirectory, IsExplicitWindowsCorporate());

    private static string? FindPortableDataRoot(string baseDirectory, bool explicitWindowsCorporate)
    {
        // With launcher identity we can reject a nonlocal package location without any marker lookup.
        if (explicitWindowsCorporate) RequireLocalWindowsPath(baseDirectory);
        try
        {
            // Look for the edition-specific marker before honoring any retired
            // Standard marker. Otherwise a stale marker beside nested Core can
            // attach only Core to a different PaRuXData from the Desktop.
            string[] roots = PackageSearchDirectories(baseDirectory).ToArray();
            string? corporateRoot = FindCorporateMarkerDirectory(roots);
            if (corporateRoot is not null)
            {
                string[] candidates = DataFolderCandidates(corporateRoot).ToArray();
                if (OperatingSystem.IsWindows())
                {
                    if (!explicitWindowsCorporate) RequireLocalWindowsPath(baseDirectory);
                    foreach (string data in candidates) RequireLocalWindowsPath(data);
                }
                if (ChooseExistingCorporateDataFolder(candidates) is { } existing) return existing;
                // No profile fallback when the Corporate package cannot create its own data folder.
                string corporateData = candidates[^1];
                try { System.IO.Directory.CreateDirectory(corporateData); }
                catch (Exception ex) { throw new CorporateDataRootUnavailableException(corporateData, ex); }
                // A failed post-create observation is not permission to load
                // settings from another workspace or to retry on a host profile.
                if (ObserveCorporateDataFolder(corporateData) != DirectoryObservation.Ordinary)
                    throw CorporateDataObservationFailure();
                return corporateData;
            }

            foreach (string root in roots)
            {
                if (!System.IO.File.Exists(System.IO.Path.Combine(root, LegacyStandardPortableMarkerFileName)))
                    continue;
                string[] candidates = DataFolderCandidates(root).ToArray();
                if (explicitWindowsCorporate)
                    foreach (string data in candidates) RequireLocalWindowsPath(data);
                foreach (string data in candidates)
                    if (System.IO.Directory.Exists(data)) return data;
            }
        }
        catch (CorporateStorageLocationRefusedException) { throw; }
        catch (CorporateDataRootUnavailableException) { throw; }
        catch (Exception) { /* standard MSI/profile fallback */ }
        return null;
    }

    private static bool IsExplicitWindowsCorporate() =>
        OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable(CorporateMode.EnvironmentVariable)?.Trim() is { } mode &&
        (mode == "1" || mode.Equals("true", StringComparison.OrdinalIgnoreCase));

    private static void RequireLocalWindowsPath(string path)
    {
        if (!IsLocalWindowsPath(path, driveRoot => new DriveInfo(driveRoot).DriveType))
            throw new CorporateStorageLocationRefusedException();
    }

    // Lexical gate plus drive classification, not a proof about descendants, reparse points or races.
    // Never send the whole path (or non-drive namespace syntax) to the volume probe.
    internal static bool IsLocalWindowsPath(string path, Func<string, DriveType> getDriveType)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] is not ('\\' or '/'))
            return false;

        foreach (char ch in path.AsSpan(3))
            if (char.IsControl(ch) || ch is ':' or '"' or '<' or '>' or '|' or '?' or '*')
                return false;

        try { return getDriveType(char.ToUpperInvariant(path[0]) + ":\\") is DriveType.Fixed or DriveType.Removable; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        { return false; }
    }

    internal static string? FindCorporatePortableDataRoot(string baseDirectory)
    {
        try
        {
            string? root = FindCorporateMarkerDirectory(PackageSearchDirectories(baseDirectory));
            if (root is null) return null;
            string[] candidates = DataFolderCandidates(root).ToArray();
            if (OperatingSystem.IsWindows())
                foreach (string data in candidates) RequireLocalWindowsPath(data);
            return ChooseExistingCorporateDataFolder(candidates);
        }
        catch (CorporateStorageLocationRefusedException) { throw; }
        catch (Exception) { /* ordinary local profile fallback */ }
        return null;
    }
    private static string? FindCorporateMarkerDirectory(IEnumerable<string> roots) =>
        roots.FirstOrDefault(root => System.IO.File.Exists(System.IO.Path.Combine(root, CorporateMode.MarkerFileName)));

    internal static string? ChooseExistingCorporateDataFolder(IEnumerable<string> candidates,
        Func<string, FileAttributes>? readAttributes = null)
    {
        string? found = null;
        foreach (string data in candidates)
        {
            DirectoryObservation observed = ObserveCorporateDataFolder(data, readAttributes);
            if (observed == DirectoryObservation.Missing) continue;
            if (observed != DirectoryObservation.Ordinary) throw CorporateDataObservationFailure();

            // Do not open an arbitrary workspace, combine data, or switch to
            // the host profile when two positive package locations disagree.
            if (found is not null)
                throw new CorporateStorageLocationRefusedException(
                    "Two PaRuXData folders were found in this Corporate package, one beside app and one inside it. " +
                    "PaRuX did not choose or merge them. Keep both backups and ask your administrator which workspace to keep before restarting.");
            found = data;
        }
        return found;
    }

    private static DirectoryObservation ObserveCorporateDataFolder(string data,
        Func<string, FileAttributes>? readAttributes = null)
    {
        try
        {
            return CorporatePackagePathObservation.InspectDirectoryChain(data, readAttributes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            // Access denied or uncertain media are not proof that the folder
            // is missing. Do not copy location/exception text into diagnostics.
            throw CorporateDataObservationFailure();
        }
    }

    private static CorporateStorageLocationRefusedException CorporateDataObservationFailure() =>
        new("PaRuX could not verify a local PaRuXData folder for this Corporate package. " +
            "It did not choose a different workspace. Check the complete package was extracted into a " +
            "local folder writable by your account, with no redirects or online-only folders.");

}

/// <summary>Corporate package whose own PaRuXData folder cannot be created: startup is refused rather
/// than silently storing data in the user profile.</summary>
public sealed class CorporateDataRootUnavailableException(string folder, Exception inner)
    : IOException("The Corporate data folder \"" + folder + "\" cannot be created: " + inner.Message
        + " Corporate data must stay beside PaRuX; move the folder to a location you can write to.", inner)
{
    public string Folder { get; } = folder;
}

/// <summary>Corporate storage could not be admitted as one unambiguous local workspace.</summary>
public sealed class CorporateStorageLocationRefusedException : IOException
{
    public CorporateStorageLocationRefusedException() :
        this("Corporate data must be on a local Windows volume. Move the extracted PaRuX folder " +
             "to a local NTFS directory owned by your Windows account and try again.") { }

    internal CorporateStorageLocationRefusedException(string guidance) : base(guidance) { }
}
