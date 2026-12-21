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
    internal sealed record CapturedFile(string Path, byte[] Bytes, string[] Lines)
    {
        public HistoryObservation? SuppliedHistory { get; init; }
    }

    // These modes describe input provenance only; none proves a Git repository's history.
    internal enum HistoryProvenance { LegacyUnspecified = 0, Neutral = 1, Authored = 2 }
    internal readonly record struct HistoryObservation(int CommitCount, long LastCommitUnix);
    internal readonly record struct HistoryEntry(string RelativePath, HistoryObservation? Observation);
    internal sealed record SuppliedHistoryPlan(HistoryProvenance Provenance, IReadOnlyList<HistoryEntry> Entries);
    // Existing stages remain lexical-only with their original fingerprint. An explicit
    // certified intent cannot resume or finalize using that weaker mode for the same bytes.
    internal enum SyntaxMode { LexicalOnly = 0, ManagedTypeScriptRequired = 1 }

    internal sealed record Result(string RepositoryRoot, string SnapshotSha256, int Files, int Symbols,
        int Containment, int TestRelations, int DependencyRelations, int CallRelations, int TopologyInputs)
    {
        public HistoryProvenance History { get; init; }
        public int FilesWithSuppliedHistory { get; init; }
        public SyntaxMode Syntax { get; init; }
        public int TypeScriptAstFiles { get; init; }
        public string? ReviewedSourceSha256 { get; init; }
    }

    internal enum EntityKind { File, Symbol }
    internal enum EdgeKind { Contains, Tests, DependsOn, Calls }
    internal sealed record SourceFile(string RelativePath, int LengthBytes, string Sha256)
    {
        public HistoryObservation? SuppliedHistory { get; init; }
    }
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
                return new SourceFile(file.Path, file.Bytes.Length, Convert.ToHexString(SHA256.HashData(file.Bytes)))
                {
                    SuppliedHistory = file.SuppliedHistory
                };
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
            return RunProof(canonicalLocalRoot, snapshot, null, expectedSnapshotSha256, ct, afterFileForTest,
                (verified, token) => new PreparedRepoProjection(verified, token));
        }

        internal static PreparedRepoProjection PrepareWithHistory(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
            SuppliedHistoryPlan history, string expectedSnapshotSha256, CancellationToken ct) =>
            PrepareHistoryCore(canonicalLocalRoot, snapshot, history, expectedSnapshotSha256, ct, null);

        internal static PreparedRepoProjection PrepareWithHistoryForTests(string canonicalLocalRoot,
            IReadOnlyList<InputFile> snapshot, SuppliedHistoryPlan history, string expectedSnapshotSha256,
            CancellationToken ct, Action<string, int> afterFileForTest) =>
            PrepareHistoryCore(canonicalLocalRoot, snapshot, history, expectedSnapshotSha256, ct, afterFileForTest);

        internal static PreparedRepoProjection PrepareWithManagedTypeScript(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
            SuppliedHistoryPlan? history, Result reviewed, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(reviewed);
            return RunProof(canonicalLocalRoot, snapshot, history, null, ct, null,
                (verified, token) => new PreparedRepoProjection(verified, token), SyntaxMode.ManagedTypeScriptRequired, reviewed: reviewed);
        }

        internal static PreparedRepoProjection PrepareWithManagedTypeScriptForTests(string canonicalLocalRoot,
            IReadOnlyList<InputFile> snapshot, Result reviewed, CancellationToken ct,
            Func<CancellationToken, ITypeScriptDeclarationSource?> parser, Action<string, int>? afterFile = null)
        {
            ArgumentNullException.ThrowIfNull(reviewed);
            return RunProof(canonicalLocalRoot, snapshot, null, null, ct, afterFile,
                (verified, token) => new PreparedRepoProjection(verified, token), SyntaxMode.ManagedTypeScriptRequired, parser, reviewed);
        }

        private static PreparedRepoProjection PrepareHistoryCore(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
            SuppliedHistoryPlan history, string expectedSnapshotSha256, CancellationToken ct,
            Action<string, int>? afterFileForTest)
        {
            ArgumentNullException.ThrowIfNull(history);
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedSnapshotSha256);
            return RunProof(canonicalLocalRoot, snapshot, history, expectedSnapshotSha256, ct, afterFileForTest,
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
        RunProof(canonicalLocalRoot, snapshot, null, null, ct, afterFileForTest, (verified, _) => verified.Counts);

    internal static Result BuildWithHistory(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
        SuppliedHistoryPlan history, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(history);
        return RunProof(canonicalLocalRoot, snapshot, history, null, ct, null, (verified, _) => verified.Counts);
    }

    internal static Result BuildWithManagedTypeScript(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
        SuppliedHistoryPlan? history, CancellationToken ct) =>
        RunProof(canonicalLocalRoot, snapshot, history, null, ct, null, (verified, _) => verified.Counts,
            SyntaxMode.ManagedTypeScriptRequired);

    internal static Result BuildWithManagedTypeScriptForTests(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
        CancellationToken ct, Func<CancellationToken, ITypeScriptDeclarationSource?> parser) =>
        RunProof(canonicalLocalRoot, snapshot, null, null, ct, null, (verified, _) => verified.Counts,
            SyntaxMode.ManagedTypeScriptRequired, parser);

    private static T RunProof<T>(string canonicalLocalRoot, IReadOnlyList<InputFile> snapshot,
        SuppliedHistoryPlan? suppliedHistory, string? expectedDigest, CancellationToken ct, Action<string, int>? afterFileForTest,
        Func<VerifiedStage, CancellationToken, T> finish, SyntaxMode syntaxMode = SyntaxMode.LexicalOnly,
        Func<CancellationToken, ITypeScriptDeclarationSource?>? parserForTests = null, Result? reviewed = null)
    {
        ct.ThrowIfCancellationRequested();
        string root = ValidateRoot(canonicalLocalRoot);
        ArgumentNullException.ThrowIfNull(snapshot);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10)); // Cooperative; not an OS execution/sandbox bound.
        var token = deadline.Token;
        var files = Capture(snapshot, token);
        HistoryProvenance history = CaptureHistory(files, suppliedHistory, token);
        string digest = Fingerprint(root, files, history, token, syntaxMode);
        if (syntaxMode == SyntaxMode.ManagedTypeScriptRequired && !files.Any(file => IsTypeScript(file.Path)))
            throw new InvalidDataException("A managed TypeScript stage requires at least one supported TypeScript source.");
        if (reviewed != null && (reviewed.Syntax != SyntaxMode.ManagedTypeScriptRequired
            || reviewed.RepositoryRoot != root || reviewed.History != history
            || !string.Equals(digest, reviewed.ReviewedSourceSha256, StringComparison.Ordinal)))
            throw new InvalidDataException("Repository syntax review does not match the admitted captured source.");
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
            using ITypeScriptDeclarationSource? parser = syntaxMode == SyntaxMode.ManagedTypeScriptRequired
                ? parserForTests is { } testFactory ? testFactory(token) : TypeScriptSyntaxProcess.TryStart(token)
                : null;
            if (syntaxMode == SyntaxMode.ManagedTypeScriptRequired && parser?.IsAvailable != true)
                throw new InvalidDataException("The reviewed managed TypeScript syntax worker is unavailable.");
            var ast = new Dictionary<string, IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>>(StringComparer.Ordinal);
            RepoIndexResult projection = RepoIndexService.ProjectSnapshotForStage(stage, root, files, token,
                afterFileForTest == null ? null : count => afterFileForTest(directory.FullName, count),
                parser, syntaxMode == SyntaxMode.ManagedTypeScriptRequired ? (path, declarations) => ast.Add(path, declarations) : null);
            token.ThrowIfCancellationRequested();
            if (syntaxMode == SyntaxMode.ManagedTypeScriptRequired && parser?.IsAvailable != true)
                throw new InvalidDataException("The reviewed managed TypeScript syntax worker retired during staging.");
            string receiptDigest = syntaxMode == SyntaxMode.ManagedTypeScriptRequired
                ? FingerprintSyntaxReceipt(digest, ast, token) : digest;
            if (reviewed != null && !string.Equals(receiptDigest, reviewed.SnapshotSha256, StringComparison.Ordinal))
                throw new InvalidDataException("Repository TypeScript declarations changed after review.");
            evidence = finish(ReadEvidence(stage, root, receiptDigest, digest, files, history, projection, syntaxMode, ast, token), token);
            if (syntaxMode == SyntaxMode.ManagedTypeScriptRequired && parser?.IsAvailable != true)
                throw new InvalidDataException("The reviewed managed TypeScript syntax worker retired during evidence verification.");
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
        ".cs" or ".csx" or ".ts" or ".js" or ".py" or ".pyi" or ".tsx" or ".jsx" or ".java" or ".kt" or ".go" or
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

    private static HistoryProvenance CaptureHistory(List<CapturedFile> files, SuppliedHistoryPlan? plan,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (plan == null) return HistoryProvenance.LegacyUnspecified;
        if (plan.Entries == null)
            throw new InvalidDataException("A bounded explicit repository history plan is required.");
        if (plan.Provenance == HistoryProvenance.Neutral && plan.Entries.Count == 0)
            return HistoryProvenance.Neutral;
        if (plan.Provenance != HistoryProvenance.Authored || plan.Entries.Count != files.Count)
            throw new InvalidDataException("Authored stage history must cover every exact admitted source.");

        var byPath = new Dictionary<string, HistoryObservation?>(files.Count, StringComparer.Ordinal);
        var admitted = files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        bool hasObservation = false;
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            HistoryEntry entry = plan.Entries[i];
            if (entry.RelativePath == null || !admitted.Contains(entry.RelativePath) ||
                !byPath.TryAdd(entry.RelativePath, entry.Observation))
                throw new InvalidDataException("Repository stage history path is unadmitted or duplicated.");
            if (entry.Observation is not { } value) continue;
            if (value.CommitCount is < 1 or > RepoIndexService.MaximumGitCommitsToInspect ||
                value.LastCommitUnix <= 0 || value.LastCommitUnix > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                throw new InvalidDataException("Repository stage history values exceed their bounds.");
            hasObservation = true;
        }
        if (!hasObservation)
            throw new InvalidDataException("Authored stage history needs an observation; use explicit neutral input otherwise.");

        // Copy value entries into the already-owned snapshots. Never retain the caller's list.
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            files[i] = files[i] with { SuppliedHistory = byPath[files[i].Path] };
        }
        return HistoryProvenance.Authored;
    }

    private static bool IsTypeScript(string path) =>
        TypeScriptSyntaxProtocol.SupportsExtension(Path.GetExtension(path).ToLowerInvariant());

    private static string Fingerprint(string root, List<CapturedFile> files, HistoryProvenance history, CancellationToken ct,
        SyntaxMode syntaxMode = SyntaxMode.LexicalOnly)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (syntaxMode == SyntaxMode.ManagedTypeScriptRequired)
        {
            hash.AppendData("parux-repo-stage-managed-syntax-v1"u8);
            Append(Utf8.GetBytes(TypeScriptSyntaxPack.ReceiptIdentity));
            Append([(byte)history]);
        }
        else if (history == HistoryProvenance.LegacyUnspecified)
            hash.AppendData("parux-repo-stage-v1"u8);
        else
        {
            hash.AppendData("parux-repo-stage-v2"u8);
            Span<byte> mode = stackalloc byte[1];
            mode[0] = (byte)history;
            Append(mode);
        }

        Append(Utf8.GetBytes(root));
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            Append(Utf8.GetBytes(file.Path));
            Append(file.Bytes);
            if (history != HistoryProvenance.LegacyUnspecified) AppendHistory(file.SuppliedHistory);
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void AppendHistory(HistoryObservation? value)
        {
            Span<byte> data = stackalloc byte[1 + sizeof(int) + sizeof(long)];
            data.Clear();
            if (value is { } present)
            {
                data[0] = 1;
                BinaryPrimitives.WriteInt32LittleEndian(data[1..], present.CommitCount);
                BinaryPrimitives.WriteInt64LittleEndian(data[(1 + sizeof(int))..], present.LastCommitUnix);
            }
            Append(data);
        }

        void Append(ReadOnlySpan<byte> bytes)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }
    }

    private static string FingerprintSyntaxReceipt(string sourceDigest,
        IReadOnlyDictionary<string, IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>> ast, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("parux-repo-stage-syntax-receipt-v1"u8);
        hash.AppendData(Convert.FromHexString(sourceDigest));
        WriteInt(ast.Count);
        foreach (var (path, declarations) in ast.OrderBy(row => row.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            WriteText(path);
            WriteInt(declarations.Count);
            foreach (var declaration in declarations.OrderBy(row => row.LineNumber).ThenBy(row => row.Column)
                .ThenBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Signature, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                WriteInt(declaration.LineNumber);
                WriteInt(declaration.Column);
                WriteText(declaration.Name);
                WriteText(declaration.Signature);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void WriteInt(int value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }

        void WriteText(string value)
        {
            byte[] bytes = Utf8.GetBytes(value);
            WriteInt(bytes.Length);
            hash.AppendData(bytes);
        }
    }

    private static bool MatchesHistory(string? metadata, HistoryObservation? expected)
    {
        if (metadata is not { Length: > 0 and <= 4096 }) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(metadata);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            int commitFields = 0, timeFields = 0;
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (field.NameEquals("gitCommitCount"))
                {
                    if (++commitFields != 1 || expected == null || field.Value.ValueKind != JsonValueKind.Number ||
                        !field.Value.TryGetInt32(out int count) || count != expected.Value.CommitCount)
                        return false;
                }
                if (field.NameEquals("gitLastCommitUnix"))
                {
                    if (++timeFields != 1 || expected == null || field.Value.ValueKind != JsonValueKind.Number ||
                        !field.Value.TryGetInt64(out long time) || time != expected.Value.LastCommitUnix)
                        return false;
                }
            }
            return expected == null ? commitFields == 0 && timeFields == 0 : commitFields == 1 && timeFields == 1;
        }
        catch (JsonException) { return false; }
    }

    private static VerifiedStage ReadEvidence(ContextGraphStore store, string root, string digest, string sourceDigest,
        List<CapturedFile> files, HistoryProvenance history, RepoIndexResult projection, SyntaxMode syntaxMode,
        IReadOnlyDictionary<string, IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>> ast, CancellationToken ct)
    {
        string scope = RepoIndexService.RepoScope(root);
        var sources = files.ToDictionary(file => scope + file.Path, StringComparer.Ordinal);
        if (syntaxMode == SyntaxMode.ManagedTypeScriptRequired &&
            !ast.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(files.Where(file => IsTypeScript(file.Path)).Select(file => file.Path)))
            throw new InvalidDataException("The repository stage does not have a managed syntax result for every TypeScript source.");
        var expectedAst = ast.ToDictionary(pair => pair.Key,
            pair => pair.Value.Select(row => (row.Name, row.Signature, row.LineNumber)).ToHashSet(), StringComparer.Ordinal);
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
            if (entity.Source == null || !sources.TryGetValue(entity.Source, out var file))
                throw new InvalidDataException("Repository stage contains an unowned entity.");
            if ((history != HistoryProvenance.LegacyUnspecified || (syntaxMode == SyntaxMode.ManagedTypeScriptRequired
                    && IsTypeScript(file.Path))) && !MatchesHistory(entity.MetadataJson, file.SuppliedHistory))
                throw new InvalidDataException("Repository stage entity history disagrees with its admitted source.");
            expectedMembership.Add(new(entity.EntityType, entity.Id, entity.Source));
            if (entity.EntityType == "file" && seenFiles.Add(entity.Source)) continue;
            if (entity.EntityType == "symbol")
            {
                if (IsTypeScript(file.Path))
                    VerifyTypeScriptSymbol(entity, file.Path, expectedAst.GetValueOrDefault(file.Path));
                symbols++;
                continue;
            }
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
        if (expectedMembership.Count != 0 || expectedAst.Values.Any(remaining => remaining.Count != 0))
            throw new InvalidDataException("Repository stage membership is incomplete.");
        if (!seenFiles.SetEquals(sources.Keys) || !inputSources.SetEquals(sources.Keys) ||
            projection.FilesIndexed != sources.Count || symbols != projection.SymbolsIndexed || contains != symbols ||
            tests != projection.TestRelationsFound || deps != projection.DependencyRelationsFound || calls != projection.CallRelationsFound)
            throw new InvalidDataException("Repository stage is incomplete.");
        ct.ThrowIfCancellationRequested();
        return new(new Result(root, digest, sources.Count, symbols, contains, tests, deps, calls, topology.Count)
        {
            History = history,
            FilesWithSuppliedHistory = files.Count(file => file.SuppliedHistory != null),
            Syntax = syntaxMode, TypeScriptAstFiles = ast.Count,
            ReviewedSourceSha256 = syntaxMode == SyntaxMode.ManagedTypeScriptRequired ? sourceDigest : null
        }, files, graph.Entities, graph.Relations, topology);
    }
    private static void VerifyTypeScriptSymbol(ContextEntityDto row, string path,
        HashSet<(string Name, string Signature, int LineNumber)>? expected)
    {
        if (row.MetadataJson is not { Length: > 0 and <= 4096 } metadata)
            throw InvalidTypeScriptStage();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(metadata,
                new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidTypeScriptStage();
            bool hasProvider = root.TryGetProperty("syntaxProvider", out var provider);
            if (expected == null)
            {
                if (hasProvider) throw InvalidTypeScriptStage();
                return;
            }
            if (root.EnumerateObject().Any(field => field.Name is not
                ("relativePath" or "signature" or "line" or "syntaxProvider" or "gitCommitCount" or "gitLastCommitUnix"))
                || !hasProvider || provider.ValueKind != JsonValueKind.String || provider.GetString() != TypeScriptSyntaxProtocol.ProviderIdentity
                || !root.TryGetProperty("relativePath", out var relativePath) || relativePath.ValueKind != JsonValueKind.String
                || relativePath.GetString() != path
                || !root.TryGetProperty("signature", out var signature) || signature.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("line", out var ordinal) || ordinal.ValueKind != JsonValueKind.Number
                || !ordinal.TryGetInt32(out int line) || !expected.Remove((row.Name, signature.GetString()!, line)))
                throw InvalidTypeScriptStage();
        }
        catch (JsonException) { throw InvalidTypeScriptStage(); }

        static InvalidDataException InvalidTypeScriptStage() =>
            new("Repository stage TypeScript rows do not match the reviewed syntax evidence.");
    }

}
