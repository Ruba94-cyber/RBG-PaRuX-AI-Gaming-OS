using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

    internal enum EntityKind { File, Symbol }
    internal enum EdgeKind { Contains, Tests, DependsOn, Calls }
    internal sealed record SourceFile(string RelativePath, int LengthBytes, string Sha256);
    internal sealed record PreparedEntity(EntityKind Kind, string StageId, string Source, string Name, string? MetadataJson);
    internal sealed record PreparedEdge(EdgeKind Kind, string StageId, string Source,
        string FromStageId, string ToStageId, string? MetadataJson);
    internal sealed record PreparedTopology(string Source, string FileStageId, string ImportsJson, string CallsJson);

    // Nonconstructible by consumers. The stage IDs are only references within this payload,
    // not live graph IDs or evidence of ownership of any existing live row.
    internal sealed class PreparedRepoProjection
    {
        private PreparedRepoProjection(VerifiedStage verified, CancellationToken ct)
        {
            Evidence = verified.Counts;
            Sources = Array.AsReadOnly(verified.Files.Select(file =>
            {
                ct.ThrowIfCancellationRequested();
                return new SourceFile(file.Path, file.Bytes.Length, Convert.ToHexString(SHA256.HashData(file.Bytes)));
            }).ToArray());

            long bytes = 0;
            void Charge(params string?[] fields)
            {
                ct.ThrowIfCancellationRequested();
                foreach (string? field in fields)
                {
                    if (field == null) continue;
                    bytes += Utf8.GetByteCount(field);
                    if (bytes > 16L * 1024 * 1024)
                        throw new InvalidDataException("Repository projection payload exceeds its byte limit.");
                }
            }

            string scope = RepoIndexService.RepoScope(Evidence.RepositoryRoot);
            var sources = Sources.ToDictionary(file => scope + file.RelativePath, StringComparer.Ordinal);
            Entities = Array.AsReadOnly(verified.Entities.Select(row =>
            {
                Charge(row.Id, row.Source, row.Name, row.MetadataJson);
                if (row.EntityType == "file" &&
                    (!sources.TryGetValue(row.Source!, out var file) || !MatchesSource(row, file)))
                    throw new InvalidDataException("Repository projection file does not match the admitted source.");
                return new PreparedEntity(row.EntityType switch
                {
                    "file" => EntityKind.File,
                    "symbol" => EntityKind.Symbol,
                    _ => throw new InvalidDataException("Unexpected repository entity kind.")
                }, row.Id, row.Source!, row.Name, row.MetadataJson);
            }).ToArray());
            Edges = Array.AsReadOnly(verified.Edges.Select(row =>
            {
                Charge(row.Id, row.Source, row.FromEntityId, row.ToEntityId, row.MetadataJson);
                return new PreparedEdge(row.RelationType switch
                {
                    "CONTAINS" => EdgeKind.Contains,
                    "TESTS" => EdgeKind.Tests,
                    "DEPENDS_ON" => EdgeKind.DependsOn,
                    "CALLS" => EdgeKind.Calls,
                    _ => throw new InvalidDataException("Unexpected repository edge kind.")
                }, row.Id, row.Source!, row.FromEntityId, row.ToEntityId, row.MetadataJson);
            }).ToArray());
            Topology = Array.AsReadOnly(verified.Topology.Select(row =>
            {
                Charge(row.Source, row.EntityId, row.ImportsJson, row.CallsJson);
                return new PreparedTopology(row.Source, row.EntityId, row.ImportsJson, row.CallsJson);
            }).ToArray());
        }

        private static bool MatchesSource(ContextEntityDto row, SourceFile file)
        {
            if (row.Name != file.RelativePath || row.MetadataJson is not { Length: > 0 and <= 4096 } metadata)
                return false;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(metadata);
                var root = doc.RootElement;
                return root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("relativePath", out var path) && path.ValueKind == JsonValueKind.String &&
                    path.GetString() == file.RelativePath &&
                    root.TryGetProperty("contentHash", out var hash) && hash.ValueKind == JsonValueKind.String &&
                    string.Equals(hash.GetString(), file.Sha256, StringComparison.Ordinal);
            }
            catch (JsonException) { return false; }
        }

        internal Result Evidence { get; }
        internal IReadOnlyList<SourceFile> Sources { get; }
        internal IReadOnlyList<PreparedEntity> Entities { get; }
        internal IReadOnlyList<PreparedEdge> Edges { get; }
        internal IReadOnlyList<PreparedTopology> Topology { get; }

        internal static PreparedRepoProjection Prepare(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
            string expectedSnapshotSha256, CancellationToken ct) =>
            PrepareCore(canonicalLocalRoot, snapshot, expectedSnapshotSha256, ct, null);

        internal static PreparedRepoProjection PrepareForTests(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
            string expectedSnapshotSha256, CancellationToken ct, Action<string, int> afterFileForTest) =>
            PrepareCore(canonicalLocalRoot, snapshot, expectedSnapshotSha256, ct, afterFileForTest);

        private static PreparedRepoProjection PrepareCore(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
            string expectedSnapshotSha256, CancellationToken ct, Action<string, int>? afterFileForTest)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedSnapshotSha256);
            return RunProof(canonicalLocalRoot, snapshot, expectedSnapshotSha256, ct, afterFileForTest,
                (verified, token) => new PreparedRepoProjection(verified, token));
        }
    }

    private sealed record VerifiedStage(Result Counts, List<CapturedFile> Files, List<ContextEntityDto> Entities,
        List<ContextRelationDto> Edges, List<ContextGraphStore.TopologyInputRow> Topology);

    internal const int MaxFiles = 32, MaxFileBytes = 128 * 1024, MaxSymbolsPerFile = 512;
    private const int MaxTotalBytes = 2 * 1024 * 1024, MaxPath = 256, MaxFileLines = 512, MaxLineCharacters = 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Result Build(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
        CancellationToken ct, Action<string, int>? afterFileForTest = null) =>
        RunProof(canonicalLocalRoot, snapshot, null, ct, afterFileForTest, (verified, _) => verified.Counts);

    private static T RunProof<T>(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
        string? expectedDigest, CancellationToken ct, Action<string, int>? afterFileForTest,
        Func<VerifiedStage, CancellationToken, T> finish)
    {
        ct.ThrowIfCancellationRequested();
        string root = ValidateRoot(canonicalLocalRoot);
        ArgumentNullException.ThrowIfNull(snapshot);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10)); // Cooperative; not an OS execution/sandbox bound.
        var token = deadline.Token;
        var files = Capture(snapshot, token);
        string digest = Fingerprint(root, files, token);
        if (expectedDigest != null && !string.Equals(digest, expectedDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Repository projection snapshot does not match its admitted identity.");
        EnsureLocalTempRoot();
        token.ThrowIfCancellationRequested();
        DirectoryInfo directory = Directory.CreateTempSubdirectory("parux-private-repo-stage-");
        T evidence;
        try
        {
            if (!LocalFileProtection.RestrictToCurrentUser(directory.FullName))
                throw new IOException("The private repository stage could not be protected.");
            var stage = ContextGraphStore.CreateIsolatedRepoStage(directory, root);
            RepoIndexResult projection = RepoIndexService.ProjectSnapshotForStage(stage, root, files, token,
                afterFileForTest == null ? null : count => afterFileForTest(directory.FullName, count));
            token.ThrowIfCancellationRequested();
            evidence = finish(ReadEvidence(stage, root, digest, files, projection, token), token);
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

    // This bounded allowlist is narrower than discovery. Keep additions tied to
    // stage-vs-live parser and topology parity tests, not mere filename support.
    private static bool HasVerifiedStageProjection(string extension) => extension.ToLowerInvariant() is
        ".cs" or ".ts" or ".js" or ".py" or ".tsx" or ".jsx" or ".java" or ".kt" or ".go" or
        ".rs" or ".c" or ".h" or ".cpp" or ".hpp" or
        ".mjs" or ".cjs" or ".mts" or ".cts" or ".rb" or ".cc" or ".cxx" or ".hh" or ".hxx";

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
                !HasVerifiedStageProjection(Path.GetExtension(path)))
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

    private static VerifiedStage ReadEvidence(ContextGraphStore store, string root, string digest,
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

        var topology = new List<ContextGraphStore.TopologyInputRow>();
        var inputSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in store.EnumerateTopologyInputs(scope))
        {
            ct.ThrowIfCancellationRequested();
            if (!typed.TryGetValue(input.EntityId, out var owner) || owner.EntityType != "file" ||
                owner.Source != input.Source || !inputSources.Add(input.Source))
                throw new InvalidDataException("Repository stage contains unowned topology inputs.");
            expectedMembership.Add(new("topology", input.EntityId, input.Source));
            topology.Add(input);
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
        return new(new(root, digest, sources.Count, symbols, contains, tests, deps, calls, topology.Count),
            files, graph.Entities, graph.Relations, topology);
    }
}
