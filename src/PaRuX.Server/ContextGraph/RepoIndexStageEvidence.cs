using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server.ContextGraph;

/// <summary>Evidence for a supplied, bounded source snapshot only: not a filesystem scan,
/// a live graph mutation, a publish capability, or a claim that the repository is complete.</summary>
internal static class RepoIndexStageEvidence
{
    internal sealed record InputFile(string RelativePath, ReadOnlyMemory<byte> Content);
    internal sealed record CapturedFile(string Path, byte[] Bytes, string[] Lines);
    internal sealed record Result(string RepositoryRoot, string SnapshotSha256, int Files, int Symbols,
        int Containment, int TestRelations, int DependencyRelations, int CallRelations, int TopologyInputs);

    internal const int MaxFiles = 32, MaxFileBytes = 128 * 1024, MaxSymbolsPerFile = 512;
    private const int MaxTotalBytes = 2 * 1024 * 1024, MaxPath = 256, MaxFileLines = 512, MaxLineCharacters = 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Result Build(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
        CancellationToken ct, Action<string, int>? afterFileForTest = null)
    {
        ct.ThrowIfCancellationRequested();
        string root = ValidateRoot(canonicalLocalRoot);
        ArgumentNullException.ThrowIfNull(snapshot);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10)); // Cooperative; not an OS execution/sandbox bound.
        var token = deadline.Token;
        var files = Capture(snapshot, token);
        string digest = Fingerprint(root, files, token);
        EnsureLocalTempRoot();
        token.ThrowIfCancellationRequested();
        DirectoryInfo directory = Directory.CreateTempSubdirectory("parux-private-repo-stage-");
        Result evidence;
        try
        {
            if (!LocalFileProtection.RestrictToCurrentUser(directory.FullName))
                throw new IOException("The private repository stage could not be protected.");
            var stage = ContextGraphStore.CreateIsolatedRepoStage(directory, root);
            RepoIndexResult projection = RepoIndexService.ProjectSnapshotForStage(stage, root, files, token,
                afterFileForTest == null ? null : count => afterFileForTest(directory.FullName, count));
            token.ThrowIfCancellationRequested();
            evidence = ReadEvidence(stage, root, digest, files, projection, token);
        }
        finally
        {
            // Stage connections are non-pooled; no live cache or SQLite pool is touched. Delete
            // only the exact known files; never recursively delete an unexpected stage entry.
            directory.Refresh();
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The private repository stage could not be safely cleaned.");
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                File.Delete(Path.Combine(directory.FullName, "context-graph.db" + suffix));
            directory.Delete(recursive: false);
        }
        token.ThrowIfCancellationRequested();
        return evidence;
    }

    private static void EnsureLocalTempRoot()
    {
        string temp = Path.GetFullPath(Path.GetTempPath());
        if (temp.StartsWith(@"\\", StringComparison.Ordinal) || temp.StartsWith("//", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(temp)!).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new InvalidDataException("A local temporary directory is required for repository staging.");
        for (DirectoryInfo? part = new(temp); part != null; part = part.Parent)
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A non-reparse temporary directory is required for repository staging.");
    }

    private static string ValidateRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || root.Length > 512 || root.Any(char.IsControl) ||
            root.Contains("::", StringComparison.Ordinal) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
            root.StartsWith("//", StringComparison.Ordinal) || !Path.IsPathFullyQualified(root))
            throw new InvalidDataException("A canonical local repository root is required.");
        string canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!string.Equals(root, canonical, StringComparison.Ordinal) || canonical == Path.GetPathRoot(canonical))
            throw new InvalidDataException("A canonical local repository root is required.");
        return canonical;
    }

    private static List<CapturedFile> Capture(IReadOnlyList<InputFile> source, CancellationToken ct)
    {
        int count = source.Count;
        if (count is < 1 or > MaxFiles) throw new InvalidDataException("Repository staging file count is outside its limit.");
        var names = new Dictionary<string, (string Literal, bool File)>(StringComparer.OrdinalIgnoreCase);
        var captured = new List<CapturedFile>(count);
        int total = 0;
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            InputFile entry = source[i];
            string path = entry.RelativePath;
            if (string.IsNullOrEmpty(path) || path.Length > MaxPath ||
                Path.GetExtension(path).ToLowerInvariant() is not (".cs" or ".ts" or ".js" or ".py"))
                throw new InvalidDataException("Repository staging path is unsupported.");
            string[] parts = path.Split('/');
            if (parts.Length > 16 || parts.Any(part => !PortableLeafName.IsValid(part) ||
                    part.StartsWith('.') || part.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ' '))))
                throw new InvalidDataException("Repository staging path is unsupported.");
            string prefix = string.Empty;
            for (int part = 0; part < parts.Length; part++)
            {
                prefix = part == 0 ? parts[0] : prefix + "/" + parts[part];
                bool isFile = part == parts.Length - 1;
                if (!names.TryAdd(prefix, (prefix, isFile)) &&
                    (isFile || names[prefix].File || names[prefix].Literal != prefix))
                    throw new InvalidDataException("Repository staging path is ambiguous.");
            }
            if (entry.Content.Length > MaxFileBytes || entry.Content.Length > MaxTotalBytes - total)
                throw new InvalidDataException("Repository staging source exceeds its byte limit.");
            byte[] bytes = entry.Content.ToArray();
            total += bytes.Length;
            string decoded = Utf8.GetString(bytes);
            if (decoded.StartsWith('\uFEFF')) decoded = decoded[1..];
            using var reader = new StringReader(decoded);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (line.Length > MaxLineCharacters || lines.Count == MaxFileLines ||
                    line.Any(c => char.IsControl(c) && c != '\t'))
                    throw new InvalidDataException("Repository staging text exceeds its line or character limit.");
                lines.Add(line);
            }
            captured.Add(new(path, bytes, lines.ToArray()));
        }
        captured.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        return captured;
    }

    private static string Fingerprint(string root, List<CapturedFile> files, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("parux-repo-stage-v1"u8);
        Append(Utf8.GetBytes(root));
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            Append(Utf8.GetBytes(file.Path));
            Append(file.Bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(ReadOnlySpan<byte> bytes)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }
    }

    private static Result ReadEvidence(ContextGraphStore store, string root, string digest,
        List<CapturedFile> files, RepoIndexResult projection, CancellationToken ct)
    {
        string scope = RepoIndexService.RepoScope(root);
        var sources = files.Select(file => scope + file.Path).ToHashSet(StringComparer.Ordinal);
        // This is the entire bounded, private stage, not the live graph. Its export omits the
        // topology inputs, which are inspected separately below and charged to the same stage.
        var graph = store.ExportSnapshot();
        var typed = graph.Entities.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        var expectedMembership = new HashSet<ContextGraphStore.StageMembership>();
        int symbols = 0;
        foreach (var entity in graph.Entities)
        {
            ct.ThrowIfCancellationRequested();
            if (entity.Source == null || !sources.Contains(entity.Source))
                throw new InvalidDataException("Repository stage contains an unowned entity.");
            expectedMembership.Add(new(entity.EntityType, entity.Id, entity.Source));
            if (entity.EntityType == "file" && seenFiles.Add(entity.Source)) continue;
            if (entity.EntityType == "symbol") { symbols++; continue; }
            throw new InvalidDataException("Repository stage contains an unexpected entity.");
        }

        int inputCount = 0;
        var inputSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in store.EnumerateTopologyInputs(scope))
        {
            ct.ThrowIfCancellationRequested();
            if (!typed.TryGetValue(input.EntityId, out var owner) || owner.EntityType != "file" ||
                owner.Source != input.Source || !inputSources.Add(input.Source))
                throw new InvalidDataException("Repository stage contains unowned topology inputs.");
            expectedMembership.Add(new("topology", input.EntityId, input.Source));
            inputCount++;
        }

        int contains = 0, tests = 0, deps = 0, calls = 0;
        var contained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relation in graph.Relations)
        {
            ct.ThrowIfCancellationRequested();
            if (!typed.TryGetValue(relation.FromEntityId, out var from) || from.EntityType != "file" ||
                !typed.TryGetValue(relation.ToEntityId, out var to))
                throw new InvalidDataException("Repository stage contains an unowned relation.");
            switch (relation.RelationType)
            {
                case "CONTAINS" when to.EntityType == "symbol" && relation.Source == from.Source &&
                    to.Source == from.Source && contained.Add(to.Id):
                    expectedMembership.Add(new("CONTAINS", relation.Id, from.Source!));
                    contains++;
                    break;
                case "TESTS" when to.EntityType == "file" && relation.Source == scope && from.Source != to.Source:
                    expectedMembership.Add(new("TESTS", relation.Id, scope, from.Id, to.Id));
                    tests++;
                    break;
                case "DEPENDS_ON" when to.EntityType == "file" && relation.Source == scope && from.Source != to.Source:
                    expectedMembership.Add(new("DEPENDS_ON", relation.Id, scope, from.Id, to.Id));
                    deps++;
                    break;
                case "CALLS" when to.EntityType == "symbol" && relation.Source == scope && from.Source != to.Source:
                    expectedMembership.Add(new("CALLS", relation.Id, scope, from.Id, to.Id));
                    calls++;
                    break;
                default: throw new InvalidDataException("Repository stage contains an unexpected relation.");
            }
        }
        foreach (var member in store.ReadStageMembership(scope))
        {
            ct.ThrowIfCancellationRequested();
            if (!expectedMembership.Remove(member))
                throw new InvalidDataException("Repository stage contains unexpected membership.");
        }
        if (expectedMembership.Count != 0)
            throw new InvalidDataException("Repository stage membership is incomplete.");
        if (!seenFiles.SetEquals(sources) || !inputSources.SetEquals(sources) ||
            projection.FilesIndexed != sources.Count || symbols != projection.SymbolsIndexed || contains != symbols ||
            tests != projection.TestRelationsFound || deps != projection.DependencyRelationsFound || calls != projection.CallRelationsFound)
            throw new InvalidDataException("Repository stage is incomplete.");
        ct.ThrowIfCancellationRequested();
        return new(root, digest, sources.Count, symbols, contains, tests, deps, calls, inputCount);
    }
}
