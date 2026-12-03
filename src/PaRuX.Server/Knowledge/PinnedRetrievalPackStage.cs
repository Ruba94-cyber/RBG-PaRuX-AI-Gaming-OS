namespace PaRuX.Server.Knowledge;

/// <summary>A verified, private retrieval pack that has not been installed or selected.</summary>
internal sealed class PinnedRetrievalPackStage : IDisposable
{
    internal enum Engine { MiniLmEmbedding, MiniLmReranker, MultilingualE5, MultilingualMmarco }

    internal sealed class BusyException() : InvalidOperationException("Another install is preparing this retrieval engine.") { }

    private FileStream? _lease;

    private PinnedRetrievalPackStage(string directory, PinnedModelManifest manifest, FileStream lease) =>
        (DirectoryPath, Manifest, _lease) = (directory, manifest, lease);

    internal string DirectoryPath { get; }
    internal PinnedModelManifest Manifest { get; }

    internal static Task<PinnedRetrievalPackStage> PrepareAsync(string privateWorkspace, Engine engine,
        KnowledgeSettingsStore? settings, IProgress<string>? progress, CancellationToken ct) =>
        PrepareCoreAsync(privateWorkspace, engine, engine switch
        {
            Engine.MiniLmEmbedding => PinnedModelManifest.MiniLmL6V2,
            Engine.MiniLmReranker => PinnedModelManifest.RerankerMsMarcoMiniLm,
            Engine.MultilingualE5 => PinnedModelManifest.MultilingualE5SmallInt8,
            Engine.MultilingualMmarco => PinnedModelManifest.MultilingualRerankerInt8,
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        }, new PinnedModelDownloader(settings: settings), settings, progress, ct);

    // Tests substitute a tiny pinned manifest AND a local HTTP handler. No application request supplies either input.
    internal static Task<PinnedRetrievalPackStage> PrepareFixtureAsync(string privateWorkspace, Engine engine,
        PinnedModelManifest manifest, HttpMessageHandler handler, KnowledgeSettingsStore settings, CancellationToken ct) =>
        PrepareCoreAsync(privateWorkspace, engine, manifest, new PinnedModelDownloader(
            handler ?? throw new ArgumentNullException(nameof(handler)), settings), settings, null, ct);

    private static async Task<PinnedRetrievalPackStage> PrepareCoreAsync(string privateWorkspace, Engine engine,
        PinnedModelManifest manifest, PinnedModelDownloader downloader, KnowledgeSettingsStore? settings,
        IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        OfflinePolicy.ThrowIfBlocked("the model download", settings);
        string engineKey = engine switch
        {
            Engine.MiniLmEmbedding => "embedding-minilm",
            Engine.MiniLmReranker => "reranker-minilm",
            Engine.MultilingualE5 => "embedding-e5",
            Engine.MultilingualMmarco => "reranker-mmarco",
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };
        manifest = FreezeManifest(manifest);
        string root = ValidateWorkspace(privateWorkspace);
        string leasePath = Path.Combine(root, ".parux-" + engineKey + ".lock");
        if (new FileInfo(leasePath).LinkTarget != null ||
            File.Exists(leasePath) && (File.GetAttributes(leasePath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A linked retrieval pack lease is not allowed.");
        FileStream lease;
        try { lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when (IsSharingViolation(ex)) { throw new BusyException(); }

        string path = Path.Combine(root, ".parux-" + engineKey + "-" + Guid.NewGuid().ToString("N") + ".stage");
        bool created = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            OfflinePolicy.ThrowIfBlocked("the model download", settings);
            if (Directory.Exists(path) || File.Exists(path) || new DirectoryInfo(path).LinkTarget != null)
                throw new IOException("Could not allocate a fresh retrieval pack directory.");
            Directory.CreateDirectory(path);
            created = true;
            if (!LocalFileProtection.RestrictToCurrentUser(path) || !IsPrivateDirectory(path))
                throw new IOException("The retrieval pack stage could not be protected.");

            foreach (PinnedFile file in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                OfflinePolicy.ThrowIfBlocked("the model download", settings);
                // The existing pinned transport also applies offline policy before each call. Calling
                // one member at a time gives the stage a fresh policy check between members.
                await downloader.DownloadAsync(manifest with { Files = new[] { file } },
                    path, progress == null ? null : new CheckedProgress(progress, settings, ct), ct).ConfigureAwait(false);
            }
            if (!HasExactMembers(path, manifest))
                throw new InvalidDataException("The private retrieval pack contains an unexpected set of files.");
            foreach (PinnedFile file in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (!await PinnedModelDownloader.VerifyAsync(Path.Combine(path, file.LocalName), file, ct).ConfigureAwait(false))
                    throw new InvalidDataException("The private retrieval pack did not match its full manifest.");
            }
            ct.ThrowIfCancellationRequested();
            OfflinePolicy.ThrowIfBlocked("the model download", settings);
            return new(path, manifest, lease);
        }
        catch
        {
            try { if (created) DeleteOwnedStage(path, manifest); }
            finally { lease.Dispose(); }
            throw;
        }
    }

    private sealed class CheckedProgress(IProgress<string> progress, KnowledgeSettingsStore? settings, CancellationToken ct)
        : IProgress<string>
    {
        public void Report(string value)
        {
            progress.Report(value);
            ct.ThrowIfCancellationRequested();
            OfflinePolicy.ThrowIfBlocked("the model download", settings);
        }
    }

    private static PinnedModelManifest FreezeManifest(PinnedModelManifest manifest)
    {
        if (manifest.Files.Count is < 1 or > 16)
            throw new InvalidDataException("Retrieval pack file count is outside its budget.");
        PinnedFile[] files = manifest.Files.ToArray();
        long bytes = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PinnedFile file in files)
        {
            if (!PortableLeafName.IsValid(file.LocalName) || file.LocalName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
                || !names.Add(file.LocalName) || file.Size < 1 || file.Size > 512L * 1024 * 1024 - bytes
                || file.Sha256 != null && (file.GitBlobSha1 != null || !Hex(file.Sha256, 64))
                || file.Sha256 == null && !Hex(file.GitBlobSha1, 40))
                throw new InvalidDataException("Invalid bounded retrieval pack manifest.");
            bytes += file.Size;
        }
        return manifest with { Files = Array.AsReadOnly(files) };

        static bool Hex(string? value, int width) => value != null && value.Length == width && value.All(Uri.IsHexDigit);
    }

    private static string ValidateWorkspace(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Retrieval pack staging requires a private local workspace.");
        string root = Path.GetFullPath(path);
        if (LocalFileProtection.IsSharedSystemFolder(root) || !IsPrivateDirectory(root) ||
            new DriveInfo(Path.GetPathRoot(root)!).DriveType == DriveType.Network)
            throw new InvalidDataException("Retrieval pack staging requires a private local workspace.");
        for (DirectoryInfo? directory = new(root); directory != null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Retrieval pack staging does not use a linked workspace.");
        }
        return root;
    }

    private static bool IsPrivateDirectory(string path)
    {
        if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        return OperatingSystem.IsWindows() ? LocalFileProtection.IsRestricted(path) :
            (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0;
    }

    private static bool HasExactMembers(string path, PinnedModelManifest manifest)
    {
        var names = manifest.Files.Select(file => file.LocalName).ToHashSet(StringComparer.Ordinal);
        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (!names.Remove(Path.GetFileName(entry)) ||
                (File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;
        }
        return names.Count == 0;
    }

    private static bool IsSharingViolation(IOException ex) => OperatingSystem.IsWindows()
        ? (ex.HResult & 0xFFFF) is 32 or 33
        : OperatingSystem.IsLinux() && ex.HResult == 11;

    private static void DeleteOwnedStage(string path, PinnedModelManifest manifest)
    {
        if (!Directory.Exists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The retrieval pack stage could not be safely cleaned.");
        var owned = manifest.Files.SelectMany(file => new[] { file.LocalName, file.LocalName + ".partial" })
            .ToHashSet(StringComparer.Ordinal);
        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (!owned.Contains(Path.GetFileName(entry)) ||
                (File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The retrieval pack stage contains an unexpected item; it was preserved.");
        }
        foreach (string name in owned) File.Delete(Path.Combine(path, name));
        Directory.Delete(path, recursive: false);
    }

    public void Dispose()
    {
        FileStream? lease = Interlocked.Exchange(ref _lease, null);
        if (lease == null) return;
        try { DeleteOwnedStage(DirectoryPath, Manifest); }
        finally { lease.Dispose(); }
    }
}
