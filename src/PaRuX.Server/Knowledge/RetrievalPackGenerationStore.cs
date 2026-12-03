using System.Text.Json;

namespace PaRuX.Server.Knowledge;

/// <summary>Write-once managed retrieval pack generations. No network, runtime loading, or automatic cleanup of published packs.</summary>
internal sealed class RetrievalPackGenerationStore
{
    internal sealed record Selection(string? Revision, string? Active, string? Previous);
    internal sealed record VerifiedSelection(Selection Selection, string? GenerationDirectory);
    private sealed record Pointer(int Version, string Revision, string? Active, string? Previous);
    private const int PointerLimit = 1024;
    private readonly string _root;
    private readonly string _key;
    private readonly PinnedModelManifest _manifest;

    internal RetrievalPackGenerationStore(string privateWorkspace, PinnedRetrievalPackStage.Engine engine)
        : this(privateWorkspace, engine, engine switch
        {
            PinnedRetrievalPackStage.Engine.MiniLmEmbedding => PinnedModelManifest.MiniLmL6V2,
            PinnedRetrievalPackStage.Engine.MiniLmReranker => PinnedModelManifest.RerankerMsMarcoMiniLm,
            PinnedRetrievalPackStage.Engine.MultilingualE5 => PinnedModelManifest.MultilingualE5SmallInt8,
            PinnedRetrievalPackStage.Engine.MultilingualMmarco => PinnedModelManifest.MultilingualRerankerInt8,
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        }) { }

    internal static RetrievalPackGenerationStore ForFixture(string privateWorkspace,
        PinnedRetrievalPackStage.Engine engine, PinnedModelManifest syntheticManifest) =>
        new(privateWorkspace, engine, syntheticManifest);

    private RetrievalPackGenerationStore(string privateWorkspace, PinnedRetrievalPackStage.Engine engine,
        PinnedModelManifest manifest)
    {
        if (!Path.IsPathFullyQualified(privateWorkspace) || privateWorkspace.StartsWith("//", StringComparison.Ordinal) ||
            privateWorkspace.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("A private local retrieval generation workspace is required.");
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateWorkspace));
        _key = engine switch
        {
            PinnedRetrievalPackStage.Engine.MiniLmEmbedding => "embedding-minilm",
            PinnedRetrievalPackStage.Engine.MiniLmReranker => "reranker-minilm",
            PinnedRetrievalPackStage.Engine.MultilingualE5 => "embedding-e5",
            PinnedRetrievalPackStage.Engine.MultilingualMmarco => "reranker-mmarco",
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };
        PinnedFile[] files = manifest.Files.ToArray();
        if (files.Length is < 1 or > 16 || files.Any(file => !PortableLeafName.IsValid(file.LocalName) || file.Size < 1) ||
            files.Select(file => file.LocalName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
            files.Any(file => file.Size > 512L * 1024 * 1024) || files.Sum(file => file.Size) > 512L * 1024 * 1024)
            throw new InvalidDataException("Invalid bounded retrieval manifest.");
        _manifest = manifest with { Files = Array.AsReadOnly(files) };
        RequireWorkspace();
    }

    private string PointerPath => Path.Combine(_root, ".parux-" + _key + ".active.json");
    private string GenerationPath(string id) => Path.Combine(_root, ".parux-" + _key + "-gen-" + id);

    internal async Task<string> PublishAsync(PinnedRetrievalPackStage stage, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireWorkspace();
        string origin = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stage.DirectoryPath));
        if (!string.Equals(Path.GetDirectoryName(origin), _root, StringComparison.Ordinal) ||
            stage.Manifest.Repository != _manifest.Repository || stage.Manifest.Revision != _manifest.Revision ||
            !stage.Manifest.Files.SequenceEqual(_manifest.Files))
            throw new InvalidDataException("The private stage does not match this retrieval engine.");
        VerifyFileSet(origin, ct);

        string id = Guid.NewGuid().ToString("N");
        string scratch = Path.Combine(_root, ".parux-" + _key + "-build-" + id);
        EnsureMissing(scratch);
        Directory.CreateDirectory(scratch);
        try
        {
            if (!LocalFileProtection.RestrictToCurrentUser(scratch))
                throw new IOException("The retrieval generation could not be protected.");
            RequirePrivateDirectory(scratch);

            foreach (PinnedFile file in _manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                string source = Path.Combine(origin, file.LocalName);
                RequireOrdinaryFile(source);
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                    65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (input.Length != file.Size) throw new InvalidDataException("A staged retrieval file changed.");
                await using var target = new FileStream(Path.Combine(scratch, file.LocalName),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                byte[] buffer = new byte[65536];
                long remaining = file.Size;
                while (remaining > 0)
                {
                    int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                        .ConfigureAwait(false);
                    if (read == 0) throw new InvalidDataException("A staged retrieval file changed.");
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    remaining -= read;
                }
                if (input.ReadByte() != -1) throw new InvalidDataException("A staged retrieval file changed.");
                target.Flush(flushToDisk: true);
            }
            await VerifyPackAsync(scratch, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Directory.Move(scratch, GenerationPath(id));
            // No cancellation after the same-volume rename; this is a staged generation, not an activation.
            return id;
        }
        catch
        {
            DeleteOwnBuild(scratch);
            throw;
        }
    }

    internal async Task<VerifiedSelection> ResolveAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireWorkspace();
        // Keep the observed pointer consistent with the metadata returned to the caller.
        using FileStream lease = OpenPointerLease();
        Selection selected = ReadPointer();
        string? path = await VerifyGenerationAsync(selected.Active, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new(selected, path);
    }

    // Presence observation used by per-request capability admission. Never authorizes native
    // loading: ResolveAsync and activation still reverify the selected generation's full pins.
    internal string? ObserveInstalledDirectory()
    {
        RequireWorkspace();
        using FileStream lease = OpenPointerLease();
        string? active = ReadPointer().Active;
        if (active == null) return null;
        string folder = GenerationPath(active);
        VerifyFileSet(folder, CancellationToken.None);
        return folder;
    }

    internal async Task<string> ResolveCandidateAsync(string candidate, CancellationToken ct)
    {
        if (!ValidId(candidate)) throw new InvalidDataException("Invalid retrieval generation identifier.");
        RequireWorkspace();
        return (await VerifyGenerationAsync(candidate, ct).ConfigureAwait(false))!;
    }

    // The optional owner boundary encloses only the final pointer rename and resident assignment.
    // All byte verification and flushed temporary-file preparation already finished.
    internal Task<VerifiedSelection> ActivateAsync(string candidate, Selection observed, CancellationToken ct,
        Action<Action>? commitUnderOwnerGate = null)
    {
        if (!ValidId(candidate)) throw new InvalidDataException("Invalid retrieval generation identifier.");
        return SwitchAsync(candidate, observed, requirePrevious: false, ct, commitUnderOwnerGate);
    }

    internal Task<VerifiedSelection> RollbackAsync(Selection observed, CancellationToken ct)
    {
        if (observed.Revision == null || observed.Active == observed.Previous)
            throw new InvalidOperationException("There is no previous retrieval generation to restore.");
        return SwitchAsync(observed.Previous, observed, requirePrevious: true, ct);
    }

    private async Task<VerifiedSelection> SwitchAsync(string? next, Selection observed, bool requirePrevious, CancellationToken ct,
        Action<Action>? commitUnderOwnerGate = null)
    {
        ct.ThrowIfCancellationRequested();
        RequireWorkspace();
        using FileStream lease = OpenPointerLease();
        Selection current = ReadPointer();
        if (current != observed || requirePrevious && current.Previous != next)
            throw new InvalidOperationException("The active retrieval generation changed; refresh before retrying.");
        string? path = await VerifyGenerationAsync(next, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (current.Active == next) return new(current, path);
        string revision = Guid.NewGuid().ToString("N");
        var pointer = new Pointer(1, revision, next, current.Active);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(pointer);
        string temporary = Path.Combine(_root, ".parux-" + _key + "-pointer-" + revision + ".tmp");
        bool ownedTemporary = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownedTemporary = true;
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            void Commit()
            {
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, PointerPath, overwrite: true);
                ownedTemporary = false;
            }
            if (commitUnderOwnerGate == null) Commit();
            else commitUnderOwnerGate(Commit);
            if (ownedTemporary) throw new InvalidOperationException("The retrieval generation commit was not admitted.");
            return new(new Selection(revision, next, current.Active), path);
        }
        finally { if (ownedTemporary) File.Delete(temporary); }
    }

    private Selection ReadPointer()
    {
        string path = PointerPath;
        if (!ExistsOrdinaryFile(path)) return new(null, null, null);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long bytes = stream.Length;
        if (bytes is < 1 or > PointerLimit) throw new InvalidDataException("Invalid retrieval generation pointer.");
        var payload = new byte[(int)bytes];
        stream.ReadExactly(payload);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Invalid retrieval generation pointer.");
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid retrieval generation pointer.");
            var names = new HashSet<string>(StringComparer.Ordinal) { "Version", "Revision", "Active", "Previous" };
            foreach (var field in root.EnumerateObject())
                if (!names.Remove(field.Name)) throw new InvalidDataException("Invalid retrieval generation pointer.");
            if (names.Count != 0 || !root.GetProperty("Version").TryGetInt32(out int version) || version != 1)
                throw new InvalidDataException("Invalid retrieval generation pointer.");
            var revision = ReadId(root.GetProperty("Revision"));
            var active = ReadId(root.GetProperty("Active"));
            var previous = ReadId(root.GetProperty("Previous"));
            if (revision == null || active == previous)
                throw new InvalidDataException("Invalid retrieval generation pointer.");
            return new(revision, active, previous);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid retrieval generation pointer.", ex);
        }

        static string? ReadId(JsonElement field) => field.ValueKind == JsonValueKind.Null ? null :
            field.ValueKind == JsonValueKind.String && field.GetString() is { } id && ValidId(id)
                ? id : throw new InvalidDataException("Invalid retrieval generation pointer.");
    }

    private async Task<string?> VerifyGenerationAsync(string? id, CancellationToken ct)
    {
        if (id == null) return null; // Existing flat bundle remains untouched; the future caller owns its validation.
        if (!ValidId(id)) throw new InvalidDataException("Invalid retrieval generation identifier.");
        string path = GenerationPath(id);
        await VerifyPackAsync(path, ct).ConfigureAwait(false);
        return path;
    }

    private async Task VerifyPackAsync(string path, CancellationToken ct)
    {
        VerifyFileSet(path, ct);
        foreach (PinnedFile file in _manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!await PinnedModelDownloader.VerifyAsync(Path.Combine(path, file.LocalName), file, ct).ConfigureAwait(false))
                throw new InvalidDataException("The retrieval generation byte identity could not be verified.");
        }
    }

    private void VerifyFileSet(string path, CancellationToken ct)
    {
        RequirePrivateDirectory(path);
        var expected = _manifest.Files.Select(file => file.LocalName).ToHashSet(StringComparer.Ordinal);
        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            ct.ThrowIfCancellationRequested();
            if (!expected.Remove(Path.GetFileName(entry)))
                throw new InvalidDataException("The retrieval generation file set differs from its manifest.");
            RequireOrdinaryFile(entry);
        }
        if (expected.Count != 0) throw new InvalidDataException("The retrieval generation is incomplete.");
    }

    private FileStream OpenPointerLease()
    {
        string path = Path.Combine(_root, ".parux-" + _key + ".pointer.lock");
        _ = ExistsOrdinaryFile(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private void RequireWorkspace()
    {
        if (LocalFileProtection.IsSharedSystemFolder(_root) || new DriveInfo(Path.GetPathRoot(_root)!).DriveType == DriveType.Network)
            throw new InvalidDataException("A private local retrieval generation workspace is required.");
        for (DirectoryInfo? directory = new(_root); directory != null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A linked retrieval workspace is not allowed.");
        RequirePrivateDirectory(_root);
    }

    private static void RequirePrivateDirectory(string path)
    {
        if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            !(OperatingSystem.IsWindows() ? LocalFileProtection.IsRestricted(path) :
                (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0))
            throw new InvalidDataException("A private retrieval directory is missing or not protected.");
    }

    private static bool ValidId(string id) =>
        id.Length == 32 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool ExistsOrdinaryFile(string path)
    {
        if (new FileInfo(path).LinkTarget != null)
            throw new InvalidDataException("Linked retrieval generation data is not allowed.");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("A retrieval generation entry is not an ordinary file.");
        return true;
    }

    private static void RequireOrdinaryFile(string path)
    {
        if (!ExistsOrdinaryFile(path)) throw new InvalidDataException("A retrieval generation file is missing.");
    }

    private static void EnsureMissing(string path)
    {
        if (Directory.Exists(path) || File.Exists(path) || new DirectoryInfo(path).LinkTarget != null)
            throw new IOException("A fresh retrieval generation location is unavailable.");
    }

    private void DeleteOwnBuild(string path)
    {
        RequirePrivateDirectory(path);
        var expected = _manifest.Files.Select(file => file.LocalName).ToHashSet(StringComparer.Ordinal);
        var entries = Directory.EnumerateFileSystemEntries(path).Take(expected.Count + 1).ToArray();
        foreach (string entry in entries)
        {
            if (!expected.Remove(Path.GetFileName(entry)))
                throw new IOException("Unexpected retrieval build data was preserved.");
            RequireOrdinaryFile(entry);
        }
        foreach (string entry in entries) File.Delete(entry);
        Directory.Delete(path, recursive: false);
    }
}
