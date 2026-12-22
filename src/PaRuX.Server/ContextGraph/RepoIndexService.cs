using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

/// <summary>
/// Persistent repository intelligence over ContextGraphStore. Files and declarations become graph
/// entities; TESTS, DEPENDS_ON and CALLS relations add bounded repository topology; retrieval blends
/// camel/path-aware lexical overlap with local embeddings when available and bounded Git-history
/// evidence as a relevance boost. Topology is intentionally heuristic navigation evidence rather
/// than a claimed AST/LSP replacement: dependency edges require a resolvable repository-local
/// target, and call edges require exactly one symbol with that name in another indexed file.
/// </summary>
public sealed class RepoIndexService
{
    private const string EntityTypeFile = "file";
    private const string EntityTypeSymbol = "symbol";
    private const string RelationTests = "TESTS";
    private const string RelationDependsOn = "DEPENDS_ON";
    private const string RelationCalls = "CALLS";
    private const int MaximumCallRelationsPerFile = 96;
    private const int MaximumDependencyRelationsPerFile = 96;
    internal const int MaximumGitCommitsToInspect = 512;
    private static readonly TimeSpan GitProbeTimeout = TimeSpan.FromSeconds(10);

    private static readonly string[] ExcludedDirectoryNames =
    {
        ".git", "bin", "obj", "node_modules", ".parux-agents", ".vs", "packages", "dist", "build"
    };

    private static readonly HashSet<string> IndexableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".mts", ".cts", ".py", ".java", ".kt", ".go", ".rb",
        ".c", ".h", ".cc", ".cpp", ".cxx", ".hh", ".hpp", ".hxx", ".rs"
    };

    private sealed record FileHistoryEvidence(int CommitCount, long LastCommitUnix);
    private sealed record IndexedFile(string RelativePath, string FullPath, string EntityId,
        string? ContentHash = null, JvmDirectImportEvidence.Observation? CapturedJvm = null);

    /// <summary>Files above this size are never projected (data dumps, bundles): bounded read cost per file.</summary>
    internal const long MaximumIndexedFileBytes = 4L * 1024 * 1024;

    /// <summary>Optional phase observer (name, elapsed) for benchmarks; null in production.</summary>
    internal static Action<string, TimeSpan>? PhaseObserver { get; set; }

    /// <summary>Number of distinct indexed file paths materialized by the most recent incremental reindex.</summary>
    internal int IndexedFileRecordsLoadedForTest
    {
        get { lock (_indexedFileLoadCounterGate) return _indexedFilePathsLoadedForTest.Count; }
    }

    /// <summary>Number of per-file topology input rows materialized by the most recent incremental reindex.</summary>
    internal int TopologyInputRowsLoadedForTest => Volatile.Read(ref _topologyInputRowsLoadedForTest);

    private static T Timed<T>(string phase, Func<T> work)
    {
        Action<string, TimeSpan>? observer = PhaseObserver;
        if (observer == null) return work();
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return work(); }
        finally { observer(phase, System.Diagnostics.Stopwatch.GetElapsedTime(start)); }
    }

    /// <summary>Test seam: invoked after each file projection is committed during an incremental reindex.</summary>
    internal Action<string>? AfterFileProjectedForTest { get; set; }

    /// <summary>Test-only count of Git-history probe attempts made by this index service instance.</summary>
    internal int GitHistoryProbeCountForTest => Volatile.Read(ref _gitHistoryProbeCountForTest);

    /// <summary>Optional deterministic history evidence for tests; the production Git probe remains unchanged.</summary>
    internal Func<string, IReadOnlyDictionary<string, (int CommitCount, long LastCommitUnix)>>? GitHistoryEvidenceProviderForTest { get; set; }

    private readonly ContextGraphStore _graph;
    private readonly EmbeddingService? _embeddings;
    private int _gitHistoryProbeCountForTest;
    private readonly object _indexedFileLoadCounterGate = new();
    private readonly HashSet<string> _indexedFilePathsLoadedForTest = new(StringComparer.OrdinalIgnoreCase);
    private int _topologyInputRowsLoadedForTest;

    public RepoIndexService(ContextGraphStore graph, EmbeddingService? embeddings = null)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _embeddings = embeddings;
    }

    private static string RepoKey(string repoRoot)
    {
        string path = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // Preserve established Windows cache keys without folding real, case-sensitive filesystem paths.
        return OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path;
    }

    internal static string RepoScope(string repoRoot) => "repo-index:" + RepoKey(repoRoot) + "::";
    private static string FileSource(string repoRoot, string relativePath) =>
        RepoScope(repoRoot) + relativePath.Replace('\\', '/');
    private static string SymbolSource(string repoRoot, string relativePath) => FileSource(repoRoot, relativePath);

    // Build only the caller-supplied snapshot on a private store. No discovery, Git, embeddings or prune.
    internal static RepoIndexResult ProjectSnapshotForStage(ContextGraphStore stage, string root,
        IReadOnlyList<RepoIndexStageEvidence.CapturedFile> files, CancellationToken ct, Action<int>? afterFile = null,
        ITypeScriptDeclarationSource? certifiedTypeScript = null,
        Action<string, IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>>? observeTypeScript = null)
    {
        stage.RequireIsolatedRepoStageScope(RepoScope(root));
        var projector = new RepoIndexService(stage);
        var indexed = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        int symbols = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));
            FileHistoryEvidence? history = file.SuppliedHistory is { } supplied
                ? new(supplied.CommitCount, supplied.LastCommitUnix) : null;
            var projection = projector.ProjectFileContent(root, file.Path, path, file.Bytes,
                file.Lines, history, out int count, ct, RepoIndexStageEvidence.MaxSymbolsPerFile,
                typeScript: certifiedTypeScript, observeCertifiedTypeScript: observeTypeScript);
            symbols += count;
            indexed.Add(file.Path, projection);
            afterFile?.Invoke(indexed.Count);
        }
        ct.ThrowIfCancellationRequested();
        var (tests, dependencies, calls) = projector.LinkTopology(root, root, indexed, replaceExisting: false,
            cancellationToken: ct, requireCompleteInputs: true);
        return new()
        {
            FilesIndexed = indexed.Count,
            SymbolsIndexed = symbols,
            TestRelationsFound = tests,
            DependencyRelationsFound = dependencies,
            CallRelationsFound = calls
        };
    }

    public RepoIndexResult IndexRepository(string repoRoot)
    {
        string root = Path.GetFullPath(repoRoot);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        // Not seeing an entry is removal evidence only after every included directory
        // has been listed successfully. Do not remove the serving graph during discovery.
        string[] inventory;
        try { inventory = EnumerateIndexableFiles(root).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { throw new IncompleteLegacyRepoInventoryException(ex); }

        MarkUsed(repoRoot, observedDirectory: true);
        SchedulePrune(root);
        RemoveRepositoryIndex(repoRoot);

        Dictionary<string, FileHistoryEvidence> history = ProbeGitHistory(root);
        int filesIndexed = 0;
        int symbolsIndexed = 0;
        int filesWithGitHistory = 0;
        var indexedFiles = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in inventory)
        {
            string relativePath = Path.GetRelativePath(root, file).Replace('\\', '/');
            history.TryGetValue(relativePath, out FileHistoryEvidence? fileHistory);
            IndexedFile? indexed = IndexFileInternal(repoRoot, root, relativePath, fileHistory, out int symbolCount);
            if (indexed == null) continue;
            filesIndexed++;
            symbolsIndexed += symbolCount;
            if (fileHistory != null) filesWithGitHistory++;
            indexedFiles[relativePath] = indexed;
        }

        (int tests, int dependencies, int calls) = Timed("topology", () => LinkTopology(repoRoot, root, indexedFiles, replaceExisting: false));
        return new RepoIndexResult
        {
            FilesIndexed = filesIndexed,
            SymbolsIndexed = symbolsIndexed,
            TestRelationsFound = tests,
            DependencyRelationsFound = dependencies,
            CallRelationsFound = calls,
            FilesWithGitHistory = filesWithGitHistory
        };
    }

    private const int KeptAgentWorktreeScopes = 6;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(10);
    private DateTime _lastPruneUtc = DateTime.UtcNow; // first background prune 10 min after start

    /// <summary>
    /// The repository index is a cache. Every coding task indexes a fresh agent worktree, and those
    /// scopes were never removed: the live graph reached 1.4 GB. Scopes whose folder no longer exists
    /// are dropped, and agent worktrees (".parux-agents") beyond the most recently used few are
    /// dropped too; they are re-indexed on demand if a task resumes. User repositories are kept.
    /// </summary>
    private int _pruneRunning;
    private static readonly TimeSpan RecentlyUsedProtection = TimeSpan.FromHours(2);
    private readonly record struct RepoUsage(DateTime LastUsedUtc, bool ObservedDirectory);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RepoUsage> _usage = new(StringComparer.Ordinal);

    private void MarkUsed(string repoRoot, bool observedDirectory = false)
    {
        var now = DateTime.UtcNow;
        _usage.AddOrUpdate(RepoKey(repoRoot), new RepoUsage(now, observedDirectory),
            (_, previous) => new RepoUsage(now > previous.LastUsedUtc ? now : previous.LastUsedUtc,
                observedDirectory || previous.ObservedDirectory));
    }

    /// <summary>Pruning runs off the request path: a first pass over a large legacy graph must not
    /// delay the coding task that triggered it. Each scope is deleted in its own short transaction.</summary>
    private void SchedulePrune(string currentRoot)
    {
        if (DateTime.UtcNow - _lastPruneUtc < PruneInterval) return;
        if (Interlocked.CompareExchange(ref _pruneRunning, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { PruneStaleAgentWorktreeScopes(currentRoot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or Microsoft.Data.Sqlite.SqliteException)
            {
                // Best effort: the index is a cache and pruning is retried after the interval.
            }
            finally { Interlocked.Exchange(ref _pruneRunning, 0); }
        });
    }

    internal int PruneStaleAgentWorktreeScopes(string currentRoot, DateTime? utcNow = null)
    {
        DateTime now = utcNow ?? DateTime.UtcNow;
        if (now - _lastPruneUtc < PruneInterval) return 0;
        _lastPruneUtc = now;
        string currentKey = RepoKey(currentRoot);
        var agentScopes = new List<(string Scope, string Root, DateTime LastUsedUtc)>();
        int removed = 0;
        foreach (string scope in _graph.ListSourceScopes("repo-index:", "::"))
        {
            string key = scope["repo-index:".Length..^2];
            if (string.Equals(key, currentKey, StringComparison.Ordinal)) continue;
            bool exists;
            try { exists = Directory.Exists(key); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { exists = true; }
            if (!exists)
            {
                // Old non-Windows caches recorded folded keys without preserving the original path.
                // A search of the old key is not proof it ever existed with that exact spelling.
                if (!OperatingSystem.IsWindows() &&
                    (!_usage.TryGetValue(key, out RepoUsage observed) || !observed.ObservedDirectory))
                    continue;
                if (_graph.DeleteSourcePrefix(scope) == ContextGraphStore.PrefixDeletionOutcome.Removed)
                    removed++;
                continue;
            }
            if (key.Contains(@"\.parux-agents\", StringComparison.OrdinalIgnoreCase)
                || key.Contains("/.parux-agents/", StringComparison.OrdinalIgnoreCase))
            {
                // Review: a long task that only edits subfolders leaves the worktree folder's write time
                // old. Index/search use in this process is the stronger signal, and a recently used scope
                // (a task that may still be running) is never pruned.
                bool recentlyUsed = _usage.TryGetValue(key, out RepoUsage usage) && now - usage.LastUsedUtc < RecentlyUsedProtection;
                if (recentlyUsed) continue;
                DateTime lastUsed;
                try { lastUsed = Directory.GetLastWriteTimeUtc(key); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { lastUsed = DateTime.MinValue; }
                if (_usage.TryGetValue(key, out RepoUsage known) && known.LastUsedUtc > lastUsed) lastUsed = known.LastUsedUtc;
                agentScopes.Add((scope, key, lastUsed));
            }
        }
        foreach ((string scope, _, _) in agentScopes.OrderByDescending(item => item.LastUsedUtc).Skip(KeptAgentWorktreeScopes))
        {
            if (_graph.DeleteSourcePrefix(scope) == ContextGraphStore.PrefixDeletionOutcome.Removed)
                removed++;
        }
        return removed;
    }

    public void ReindexFile(string repoRoot, string relativePath) =>
        ReindexFiles(repoRoot, new[] { relativePath });

    /// <summary>
    /// Re-index several changed files with one Git-history probe and a topology reconciliation
    /// limited to the changed paths and their direct neighbors.
    /// </summary>
    public void ReindexFiles(
        string repoRoot,
        IEnumerable<string> relativePaths,
        IEnumerable<string>? removedRelativePaths = null,
        CancellationToken cancellationToken = default)
        => ReindexFilesCore(repoRoot, relativePaths, removedRelativePaths, cancellationToken, null);

    internal void ReindexVerifiedFiles(string repoRoot, IEnumerable<string> relativePaths,
        IEnumerable<string> removedRelativePaths, CancellationToken cancellationToken,
        Func<string, string?> expectedHash, ITypeScriptDeclarationSource? typeScript = null, IPythonDeclarationSource? python = null)
        => ReindexFilesCore(repoRoot, relativePaths, removedRelativePaths, cancellationToken, expectedHash, typeScript, python);

    // Parser-only refresh of unchanged bytes. No legacy replacement or topology
    // reconciliation: those paths may delete relations created by the graph owner.
    internal void AppendVerifiedDeclarations(string repoRoot, IEnumerable<string> relativePaths,
        CancellationToken ct, Func<string, string?> expectedHash, ITypeScriptDeclarationSource? typeScript = null, IPythonDeclarationSource? python = null)
    {
        string root = Path.GetFullPath(repoRoot);
        foreach (string relative in relativePaths)
        {
            ct.ThrowIfCancellationRequested();
            string hash = expectedHash(relative) ?? throw SnapshotChanged();
            if (IndexFileInternal(repoRoot, root, relative, null, out _, ct, hash, appendDeclarationsOnly: true, typeScript: typeScript, python: python) is null)
                throw SnapshotChanged();
            AfterFileProjectedForTest?.Invoke(relative);
        }
    }

    internal void RefreshVerifiedImports(string repoRoot, IEnumerable<string> relativePaths,
        CancellationToken ct, Func<string, string?> expectedHash)
    {
        string root = Path.GetFullPath(repoRoot);
        string scope = RepoScope(repoRoot);
        var observations = new JvmObservationPass(_graph, repoRoot, ct);
        foreach (string relative in relativePaths)
        {
            ct.ThrowIfCancellationRequested();
            string sha256 = expectedHash(relative) ?? throw SnapshotChanged();
            string source = FileSource(repoRoot, relative);
            ContextEntityDto? file = _graph.GetEntityBySource(EntityTypeFile, source);
            if (file == null || !string.Equals(ParseContentHash(file.MetadataJson), sha256, StringComparison.OrdinalIgnoreCase))
                throw SnapshotChanged();
            string fullPath = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (JvmQualifiedDeclarationIndex.SupportsExtension(Path.GetExtension(relative).ToLowerInvariant())
                && !IsOrdinaryRepositoryPath(root, relative, ct))
                throw new IOException("Verified JVM import refresh requires an ordinary local source file.");
            byte[] content = ReadIndexableContent(fullPath, relative, ct, sha256) ?? throw SnapshotChanged();
            string[] lines = DecodeLines(content);
            ContextGraphStore.TopologyInputs inputs = BuildTopologyInputsForSnapshot(relative, lines, content.Length, ct, out var witness);
            string[] specs = ParseStringArray(inputs.ImportsJson);
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var direct = witness?.Imports;
            if (witness is not null) observations.Remember(file.Id, witness);
            var limitedJvm = new HashSet<(string, string)>();
            AddImportResolutionCandidates(root, relative, specs, scope, candidates, direct, limitedJvm);
            var files = LoadIndexedFiles(repoRoot, root, candidates, expectedHash);
            JvmDirectImportEvidence.TargetLookup? jvmTargets = null;
            var targets = ResolveImportSpecs(root, relative, specs, files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                    jvmDirectImports: direct,
                    scopedJvmExactLookup: (extension, spec) => (jvmTargets ??= ReadJvmTargets(files, observations, ct, limitedJvm)).Find(extension, spec))
                .Where(path => !string.Equals(path, relative, StringComparison.OrdinalIgnoreCase))
                .Select(path => files[path].EntityId).ToHashSet(StringComparer.Ordinal);

            _graph.RefreshVerifiedImportTopology(new(scope, source, relative, file.Id, sha256, inputs, targets), ct);
        }
    }

    private void ReindexFilesCore(string repoRoot, IEnumerable<string> relativePaths,
        IEnumerable<string>? removedRelativePaths, CancellationToken cancellationToken,
        Func<string, string?>? expectedHash, ITypeScriptDeclarationSource? typeScript = null, IPythonDeclarationSource? python = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_indexedFileLoadCounterGate) _indexedFilePathsLoadedForTest.Clear();
        Interlocked.Exchange(ref _topologyInputRowsLoadedForTest, 0);
        string root = Path.GetFullPath(repoRoot);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var requested = relativePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Replace('\\', '/').Trim('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = (removedRelativePaths ?? Array.Empty<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Replace('\\', '/').Trim('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        removed.ExceptWith(requested);
        if (requested.Count == 0 && removed.Count == 0) return;
        MarkUsed(repoRoot, observedDirectory: true);

        string scope = RepoScope(repoRoot);
        var seedPaths = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
        seedPaths.UnionWith(removed);
        bool fullTopologyFallback = _graph.CountFilesMissingTopologyInputs(scope) > 0;
        var affectedSources = new HashSet<string>(seedPaths, StringComparer.OrdinalIgnoreCase);
        var priorEntityIds = new HashSet<string>(StringComparer.Ordinal);
        var priorSymbolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seedFileEntities = new Dictionary<string, ContextEntityDto>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in seedPaths)
        {
            ContextEntityDto? oldFile = _graph.GetEntityBySource(EntityTypeFile, FileSource(repoRoot, path));
            if (oldFile == null) continue;
            seedFileEntities[path] = oldFile;
            RecordIndexedFilePathLoadedForTest(path);
        }
        if (!fullTopologyFallback)
        {
            foreach (string path in seedPaths)
            {
                if (seedFileEntities.TryGetValue(path, out ContextEntityDto? oldFile))
                    priorEntityIds.Add(oldFile.Id);
                List<ContextEntityDto> oldSymbols = _graph.ListEntitiesBySource(EntityTypeSymbol, FileSource(repoRoot, path));
                priorEntityIds.UnionWith(oldSymbols.Select(entity => entity.Id));
                if (!IsNavigationOnlySourceExtension(Path.GetExtension(path)))
                    priorSymbolNames.UnionWith(oldSymbols.Where(entity => !ContextGraphStore.IsJavaScriptNavigationBinding(entity))
                        .Select(entity => entity.Name));
            }

            AddSourcePaths(affectedSources, scope, _graph.ListTopologyNeighborSources(scope, priorEntityIds, TopologyRelationTypes));
            AddSourcePaths(affectedSources, scope, _graph.FindTopologyCallReferrers(scope, _graph.FilterNamesStillResolvable(scope, priorSymbolNames, SeedSources(repoRoot, seedPaths))));
            AddImportReferrerPaths(affectedSources, root, scope, seedPaths);
            foreach (string seed in seedPaths)
                affectedSources.UnionWith(BuildTestCounterpartPaths(seed));
        }

        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relativePath in requested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            seedFileEntities.TryGetValue(relativePath, out ContextEntityDto? fileEntity);
            string? storedContentHash = fileEntity == null ? null : ParseContentHash(fileEntity.MetadataJson);
            if (storedContentHash == null)
            {
                changed.Add(relativePath);
                continue;
            }

            string? currentContentHash = expectedHash == null
                ? ComputeContentHash(root, relativePath)
                : expectedHash(relativePath) ?? throw SnapshotChanged();
            if (currentContentHash == null || !string.Equals(storedContentHash, currentContentHash,
                expectedHash == null ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                changed.Add(relativePath);
        }
        cancellationToken.ThrowIfCancellationRequested();

        // A retry can reach this point after file projections committed but topology reconciliation
        // did not. Matching content hashes skip Git history and projections, while the final topology
        // pass remains necessary to complete that pending incremental update.

        Dictionary<string, FileHistoryEvidence> history = changed.Count == 0
            ? new Dictionary<string, FileHistoryEvidence>(StringComparer.OrdinalIgnoreCase)
            : GitHistoryEvidenceProviderForTest is { } historyProvider
                ? historyProvider(root).ToDictionary(
                    pair => pair.Key,
                    pair => new FileHistoryEvidence(Math.Max(0, pair.Value.CommitCount), Math.Max(0L, pair.Value.LastCommitUnix)),
                    StringComparer.OrdinalIgnoreCase)
                : Timed("history", () => ProbeGitHistory(root));

        // Git-history ranking evidence is stored per file/symbol. New commits can move it for files whose
        // content hash did not change (touched and reverted, mode/merge-only), which would leave ranking
        // different from a full rebuild. The probe above already has current history for every path, so
        // files whose stored evidence drifted are re-projected with the changed set. Skipped when git
        // produced no history at all (no repository / probe failure) so a failed probe never rewrites everything.
        if (history.Count > 0)
        {
            List<ContextEntityDto> historyFiles = _graph.ListFilesWithHistoryMismatch(
                scope,
                history.Select(pair => (pair.Key, pair.Value.CommitCount, pair.Value.LastCommitUnix)));
            foreach (ContextEntityDto fileEntity in historyFiles)
            {
                string path = fileEntity.Name.Replace('\\', '/');
                if (changed.Contains(path) || removed.Contains(path)
                    || (expectedHash != null && expectedHash(path) == null)) continue;
                RecordIndexedFilePathLoadedForTest(path);
                changed.Add(path);
                seedFileEntities[path] = fileEntity;
            }
        }
        if (!fullTopologyFallback)
        {
            string[] historyChangedPaths = changed.Where(path => !seedPaths.Contains(path)).ToArray();
            foreach (string path in historyChangedPaths)
            {
                seedPaths.Add(path);
                if (seedFileEntities.TryGetValue(path, out ContextEntityDto? oldFile)) priorEntityIds.Add(oldFile.Id);
                List<ContextEntityDto> oldSymbols = _graph.ListEntitiesBySource(EntityTypeSymbol, FileSource(repoRoot, path));
                priorEntityIds.UnionWith(oldSymbols.Select(entity => entity.Id));
                if (!IsNavigationOnlySourceExtension(Path.GetExtension(path)))
                    priorSymbolNames.UnionWith(oldSymbols.Where(entity => !ContextGraphStore.IsJavaScriptNavigationBinding(entity))
                        .Select(entity => entity.Name));
            }
            AddSourcePaths(affectedSources, scope, _graph.ListTopologyNeighborSources(scope, priorEntityIds, TopologyRelationTypes));
            AddSourcePaths(affectedSources, scope, _graph.FindTopologyCallReferrers(scope, _graph.FilterNamesStillResolvable(scope, priorSymbolNames, SeedSources(repoRoot, seedPaths))));
            AddImportReferrerPaths(affectedSources, root, scope, historyChangedPaths);
            foreach (string path in historyChangedPaths) affectedSources.UnionWith(BuildTestCounterpartPaths(path));
        }
        long projectStart = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (string relativePath in changed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            history.TryGetValue(relativePath, out FileHistoryEvidence? fileHistory);
            string? expected = expectedHash == null ? null : expectedHash(relativePath) ?? throw SnapshotChanged();
            if (IndexFileInternal(repoRoot, root, relativePath, fileHistory, out _, cancellationToken, expected, typeScript: typeScript, python: python) == null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (expected != null) throw SnapshotChanged();
                RemoveFileIndex(repoRoot, relativePath);
            }
            AfterFileProjectedForTest?.Invoke(relativePath);
        }
        PhaseObserver?.Invoke("project", System.Diagnostics.Stopwatch.GetElapsedTime(projectStart));
        foreach (string relativePath in removed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RemoveFileIndex(repoRoot, relativePath, expectedHash is null ? default : cancellationToken);
        }

        if (!fullTopologyFallback)
        {
            var changedSymbolNames = new HashSet<string>(priorSymbolNames, StringComparer.OrdinalIgnoreCase);
            foreach (string relativePath in changed.Where(path => !IsNavigationOnlySourceExtension(Path.GetExtension(path))))
                changedSymbolNames.UnionWith(_graph.ListEntitiesBySource(EntityTypeSymbol, FileSource(repoRoot, relativePath))
                    .Where(entity => !ContextGraphStore.IsJavaScriptNavigationBinding(entity)).Select(entity => entity.Name));
            AddSourcePaths(affectedSources, scope, _graph.FindTopologyCallReferrers(scope, _graph.FilterNamesStillResolvable(scope, changedSymbolNames, SeedSources(repoRoot, seedPaths))));
            AddImportReferrerPaths(affectedSources, root, scope, seedPaths);
        }

        _ = Timed("topology", () =>
        {
            if (fullTopologyFallback)
            {
                Dictionary<string, IndexedFile> allFiles = LoadIndexedFiles(repoRoot, root, expectedHash: expectedHash);
                return LinkTopology(repoRoot, root, allFiles, replaceExisting: true, cancellationToken, expectedHash: expectedHash);
            }
            return LinkTopologyIncremental(repoRoot, root, affectedSources, seedPaths, cancellationToken, expectedHash);
        });
    }

    private static IReadOnlySet<string> SeedSources(string repoRoot, IEnumerable<string> seedPaths) =>
        seedPaths.Select(path => FileSource(repoRoot, path)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public void RemoveFileIndex(string repoRoot, string relativePath) =>
        RemoveFileIndex(repoRoot, relativePath, default);

    private void RemoveFileIndex(string repoRoot, string relativePath, CancellationToken ct)
    {
        string source = SymbolSource(repoRoot, relativePath.Replace('\\', '/'));
        _graph.DeleteSourceEntities(source, ct);
    }

    public void RemoveRepositoryIndex(string repoRoot)
    {
        string prefix = RepoScope(repoRoot);
        if (_graph.DeleteSourcePrefix(prefix) == ContextGraphStore.PrefixDeletionOutcome.Protected)
            throw new ProtectedRepoProjectionException();
    }

    internal sealed class ProtectedRepoProjectionException()
        : IOException("Legacy repository deletion cannot remove a reserved repository projection.");

    internal sealed class IncompleteLegacyRepoInventoryException(Exception cause)
        : IOException("Repository scan was incomplete. Its previous index was kept.", cause);

    private IndexedFile? IndexFileInternal(
        string repoRoot,
        string root,
        string relativePath,
        FileHistoryEvidence? history,
        out int symbolCount,
        CancellationToken ct = default, string? expectedHash = null, bool appendDeclarationsOnly = false,
        ITypeScriptDeclarationSource? typeScript = null, IPythonDeclarationSource? python = null)
    {
        ct.ThrowIfCancellationRequested();
        symbolCount = 0;
        string fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        byte[]? content = ReadIndexableContent(fullPath, relativePath, ct, expectedHash);
        if (content == null) return null;
        return ProjectFileContent(repoRoot, relativePath, fullPath, content, DecodeLines(content), history, out symbolCount, ct,
            appendDeclarationsOnly: appendDeclarationsOnly, typeScript: typeScript, python: python,
            verifiedContentHash: expectedHash?.ToUpperInvariant());
    }

    private static byte[]? ReadIndexableContent(string fullPath, string relativePath,
        CancellationToken ct, string? expectedHash, long maximumBytes = MaximumIndexedFileBytes)
    {
        byte[] content;
        try
        {
            if (expectedHash == null)
            {
                if (new FileInfo(fullPath).Length > maximumBytes) return null;
                content = File.ReadAllBytes(fullPath);
                ct.ThrowIfCancellationRequested();
                if (content.LongLength > maximumBytes) return null;
            }
            else
            {
                using FileStream stream = new(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
                long length = stream.Length;
                if (length > maximumBytes) return null;
                content = new byte[(int)length];
                int offset = 0;
                while (offset < content.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = stream.Read(content.AsSpan(offset, Math.Min(64 * 1024, content.Length - offset)));
                    if (read == 0) return null;
                    offset += read;
                }
                ct.ThrowIfCancellationRequested();
                if (stream.ReadByte() != -1) return null;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new IOException("Could not read repository file for indexing: " + relativePath, ex);
        }

        if (expectedHash != null &&
            !string.Equals(expectedHash, Convert.ToHexString(SHA256.HashData(content)), StringComparison.OrdinalIgnoreCase))
            throw SnapshotChanged();
        ct.ThrowIfCancellationRequested();
        return content;
    }

    private static IOException SnapshotChanged() =>
        new("A repository file changed during indexing. Run synchronization again to refresh the snapshot.");

    private static InvalidDataException MissingCertifiedTypeScript() =>
        new("The reviewed repository stage requires a complete managed TypeScript syntax result.");

    private IndexedFile ProjectFileContent(string repoRoot, string relativePath, string fullPath, byte[] content,
        string[] lines, FileHistoryEvidence? history, out int symbolCount, CancellationToken ct = default,
        int maxSymbols = int.MaxValue, bool appendDeclarationsOnly = false,
        ITypeScriptDeclarationSource? typeScript = null, IPythonDeclarationSource? python = null,
        string? verifiedContentHash = null,
        Action<string, IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>>? observeCertifiedTypeScript = null)
    {
        ct.ThrowIfCancellationRequested();
        symbolCount = 0;
        // ReadIndexableContent already compared these in-memory bytes to this digest.
        string contentHash = verifiedContentHash ?? Convert.ToHexString(SHA256.HashData(content));
        string historyMetadata = HistoryMetadata(history);
        long parseStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var requests = new List<CreateContextEntityRequest>
        {
            new()
            {
                EntityType = EntityTypeFile,
                Name = relativePath,
                MetadataJson = "{\"relativePath\":" + JsonQuote(relativePath)
                    + ",\"contentHash\":" + JsonQuote(contentHash) + historyMetadata + "}",
                Source = FileSource(repoRoot, relativePath)
            }
        };

        string extension = Path.GetExtension(relativePath).ToLowerInvariant();
        bool isTypeScript = TypeScriptSyntaxProtocol.SupportsExtension(extension);
        bool requireCertifiedSyntax = isTypeScript && observeCertifiedTypeScript != null;
        bool useTypeScript = typeScript != null && isTypeScript;
        // Detached certification never lends the original captured array to the worker seam.
        byte[] syntaxBytes = requireCertifiedSyntax ? (byte[])content.Clone() : content;
        if (requireCertifiedSyntax && typeScript?.IsAvailable != true) throw MissingCertifiedTypeScript();
        IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>? syntax = useTypeScript
            ? typeScript!.TryRead(extension, syntaxBytes, ct) : null;
        if (requireCertifiedSyntax)
        {
            ct.ThrowIfCancellationRequested();
            if (syntax == null || typeScript?.IsAvailable != true || !syntaxBytes.AsSpan().SequenceEqual(content))
                throw MissingCertifiedTypeScript();
            observeCertifiedTypeScript!(relativePath, syntax.ToArray());
        }
        bool usePython = python != null && IsPythonDeclarationExtension(extension);
        var pythonSyntax = usePython ? python!.TryRead(content, ct) : null;
        if (appendDeclarationsOnly && ((useTypeScript && syntax is null) || (usePython && pythonSyntax is null)))
        {
            // A refusal cannot replace or re-witness an existing AST projection.
            ContextEntityDto? existing = _graph.GetEntityBySource(EntityTypeFile, FileSource(repoRoot, relativePath));
            if (existing == null || !string.Equals(ParseContentHash(existing.MetadataJson), contentHash,
                StringComparison.OrdinalIgnoreCase)) throw SnapshotChanged();
            return new IndexedFile(relativePath, fullPath, existing.Id);
        }
        var jsSyntax = !appendDeclarationsOnly && JavaScriptDeclarationIndex.SupportsStaticRelativeImports(extension)
            ? new JavaScriptDeclarationIndex.FileSyntax(extension, lines, ct) : null;
        var declarations = syntax != null ? syntax.Select(x => (x.Name, x.Signature, x.LineNumber)).Distinct().ToList()
            : pythonSyntax != null ? ProjectPythonDeclarations(pythonSyntax, lines, maxSymbols, ct)
            : ExtractSymbols(relativePath, lines, ct, jsSyntax, maxSymbols, includeNavigationBindings: true);
        JvmQualifiedDeclarationIndex.Declaration? qualifiedJvm = JvmQualifiedDeclarationIndex.TryRead(relativePath, extension, lines, ct);
        bool hasJvmAlias = qualifiedJvm is not null && declarations.Count < maxSymbols;
        if (hasJvmAlias)
            declarations.Add((qualifiedJvm!.QualifiedName, qualifiedJvm.Signature, qualifiedJvm.PhysicalLine));
        if (declarations.Count > maxSymbols) throw new InvalidDataException("Repository staging symbol limit exceeded.");
        foreach ((string name, string signature, int lineNumber) in declarations)
        {
            ct.ThrowIfCancellationRequested();
            bool navigationBinding = JavaScriptDeclarationIndex.SupportsExtension(extension)
                && signature == JavaScriptDeclarationIndex.NavigationBindingKind + " " + name;
            string? embeddingBase64 = !navigationBinding && !IsCSharpScriptExtension(extension) && _embeddings != null
                ? EncodeBase64OrNull(_embeddings.TryEmbed(signature))
                : null;
            string metadata = "{\"relativePath\":" + JsonQuote(relativePath)
                + ",\"signature\":" + JsonQuote(signature)
                + ",\"line\":" + lineNumber
                + (syntax != null ? ",\"syntaxProvider\":" + JsonQuote(TypeScriptSyntaxProtocol.ProviderIdentity)
                    : pythonSyntax != null ? ",\"syntaxProvider\":\"python-3.15.1\"" : string.Empty)
                + (hasJvmAlias && qualifiedJvm!.QualifiedName == name
                    ? ",\"jvmQualifiedDeclarationVersion\":" + JvmQualifiedDeclarationIndex.Version
                    : string.Empty)
                + (navigationBinding ? "," + ContextGraphStore.JavaScriptNavigationBindingMarker : string.Empty)
                + historyMetadata
                + (embeddingBase64 == null ? string.Empty : ",\"embeddingBase64\":" + JsonQuote(embeddingBase64))
                + "}";

            requests.Add(new CreateContextEntityRequest
            {
                EntityType = EntityTypeSymbol,
                Name = name,
                MetadataJson = metadata,
                Source = SymbolSource(repoRoot, relativePath)
            });
            symbolCount++;
        }

        if (appendDeclarationsOnly)
        {
            var priorDeclarations = useTypeScript || usePython || JavaScriptDeclarationIndex.SupportsExtension(extension)
                ? ExtractTextualSymbols(extension, lines, ct) : null;
            string fileId = _graph.AppendUnchangedSourceDeclarations(FileSource(repoRoot, relativePath), requests,
                contentHash, ct, priorDeclarations);
            return new IndexedFile(relativePath, fullPath, fileId);
        }

        ContextGraphStore.TopologyInputs topologyInputs = BuildTopologyInputsForSnapshot(relativePath, lines, content.Length, ct,
            out var jvmWitness, jsSyntax, qualifiedJvm, declarationAlreadyObserved: true);
        ct.ThrowIfCancellationRequested();
        if (!_graph.IsIsolatedRepoStage)
            PhaseObserver?.Invoke("parse", System.Diagnostics.Stopwatch.GetElapsedTime(parseStart));
        IReadOnlyList<ContextEntityDto> Replace() => _graph.ReplaceSourceEntitiesWithContainment(
            FileSource(repoRoot, relativePath), requests, topologyInputs, ct);
        IReadOnlyList<ContextEntityDto> entities = _graph.IsIsolatedRepoStage ? Replace() : Timed("graph-write", Replace);
        ContextEntityDto fileEntity = entities[0];
        return new IndexedFile(relativePath, fullPath, fileEntity.Id, contentHash, jvmWitness);
    }

    internal static List<(string Name, string Signature, int LineNumber)> ProjectPythonDeclarations(
        IReadOnlyList<PythonSyntaxProtocol.Declaration> syntax, string[] lines, int maxSymbols, CancellationToken ct)
    {
        var declarations = syntax.Where(row => row.Kind is "class" or "function" or "async-function").ToList();
        var original = declarations.Select(row => (row.Name, PythonDeclarationSignature(row), row.Line)).Distinct().ToList();
        if (original.Count >= maxSymbols) return original;

        // Saved symbol exact-name matching ignores case. Reject colliding qualified
        // aliases (including ancestors), while leaving original names untouched.
        var keys = new Dictionary<string, PythonSyntaxProtocol.Declaration?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in declarations)
        {
            ct.ThrowIfCancellationRequested();
            string key = QualifiedName(row);
            if (!keys.TryAdd(key, row)) keys[key] = null;
        }

        foreach (var row in declarations)
        {
            ct.ThrowIfCancellationRequested();
            if (original.Count >= maxSymbols) break;
            if (row.Scope.Length == 0 || row.Kind == "class") continue;

            string key = QualifiedName(row);
            if (key.Length > 240 || !ReferenceEquals(keys[key], row) || !PhysicalDeclaration(row, lines)) continue;

            bool exactOwners = true;
            var inner = row;
            while (inner.Scope.Length != 0)
            {
                if (!keys.TryGetValue(inner.Scope, out var owner) || owner is not { Kind: "class" }
                    || QualifiedName(owner) != inner.Scope || owner.Line >= inner.Line || owner.EndLine < inner.EndLine
                    || !PhysicalDeclaration(owner, lines))
                {
                    exactOwners = false;
                    break;
                }
                inner = owner;
            }

            if (exactOwners) original.Add((key, PythonDeclarationSignature(row), row.Line));
        }
        return original;

        static string QualifiedName(PythonSyntaxProtocol.Declaration row) =>
            row.Scope.Length == 0 ? row.Name : row.Scope + "." + row.Name;
    }

    // Only attest a straightforward physical name on the AST's reported line.
    // Unicode-normalized and continued names keep their original projections.
    private static bool PhysicalDeclaration(PythonSyntaxProtocol.Declaration row, string[] lines)
    {
        if (row.Line <= 0 || row.Line > lines.Length || row.EndLine < row.Line || row.EndLine > lines.Length
            || row.Name.Length == 0 || !(char.IsAsciiLetter(row.Name[0]) || row.Name[0] == '_')
            || row.Name.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '_')) return false;
        ReadOnlySpan<char> line = lines[row.Line - 1].AsSpan().TrimStart(" \t");
        if (row.Kind == "async-function" && !TakeKeyword(ref line, "async")) return false;
        if (!TakeKeyword(ref line, row.Kind == "class" ? "class" : "def")) return false;
        if (!line.StartsWith(row.Name, StringComparison.Ordinal)) return false;
        line = line[row.Name.Length..].TrimStart(" \t");
        return !line.IsEmpty && (line[0] is '(' or '[' || (row.Kind == "class" && line[0] == ':'));

        static bool TakeKeyword(ref ReadOnlySpan<char> line, string keyword)
        {
            if (!line.StartsWith(keyword, StringComparison.Ordinal) || line.Length == keyword.Length
                || line[keyword.Length] is not (' ' or '\t')) return false;
            line = line[keyword.Length..].TrimStart(" \t");
            return true;
        }
    }

    private static string PythonDeclarationSignature(PythonSyntaxProtocol.Declaration row)
    {
        string kind = row.Kind switch { "class" => "class", "async-function" => "async def", _ => "def" };
        return kind + " " + (row.Scope.Length == 0 ? "" : row.Scope + ".") + row.Name;
    }

    private static string HistoryMetadata(FileHistoryEvidence? history) => history == null
        ? string.Empty
        : ",\"gitCommitCount\":" + history.CommitCount
          + ",\"gitLastCommitUnix\":" + history.LastCommitUnix;

    private static string[] DecodeLines(byte[] content)
    {
        using var stream = new MemoryStream(content, writable: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines.ToArray();
    }

    private static string? ParseContentHash(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(metadataJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("contentHash", out JsonElement hash)
                   && hash.ValueKind == JsonValueKind.String
                ? hash.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ComputeContentHash(string root, string relativePath)
    {
        string fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            if (new FileInfo(fullPath).Length > MaximumIndexedFileBytes) return null;
            using FileStream stream = File.OpenRead(fullPath);
            if (stream.Length > MaximumIndexedFileBytes) return null;
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new IOException("Could not read repository file for indexing: " + relativePath, ex);
        }
    }

    private Dictionary<string, IndexedFile> LoadIndexedFiles(string repoRoot, string root,
        IEnumerable<string>? relativePaths = null, Func<string, string?>? expectedHash = null)
    {
        string prefix = RepoScope(repoRoot);
        var result = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        List<ContextEntityDto> records = relativePaths == null
            ? _graph.ListEntitiesBySourcePrefix(EntityTypeFile, prefix)
            : _graph.ListFileEntitiesByRelativePaths(prefix, relativePaths);
        foreach (ContextEntityDto entity in records)
        {
            string relative = entity.Name.Replace('\\', '/');
            RecordIndexedFilePathLoadedForTest(relative);
            string full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                // A verified pass uses membership in its captured manifest.
                // A later missing file must not silently remove pending topology input.
                string? expected = expectedHash?.Invoke(relative);
                if (expectedHash is null ? File.Exists(full) : expected is not null)
                {
                    string? contentHash = JvmQualifiedDeclarationIndex.SupportsExtension(Path.GetExtension(relative).ToLowerInvariant())
                        && entity.Source == FileSource(repoRoot, relative) ? ParseJvmFileHash(entity.MetadataJson, relative) : null;
                    if (expected is not null && !string.Equals(expected, contentHash, StringComparison.OrdinalIgnoreCase))
                        contentHash = null;
                    result[relative] = new IndexedFile(relative, full, entity.Id, contentHash);
                }
            }
            catch { }
        }
        return result;
    }

    private static readonly string[] TestSuffixes = { "tests", "test", ".test", ".spec", "_test", "_tests" };

    private static readonly string[] TopologyRelationTypes = { RelationTests, RelationDependsOn, RelationCalls };

    /// <summary>
    /// Derives the complete TESTS / DEPENDS_ON / CALLS edge set from the persisted per-file topology
    /// inputs (raw import specifiers and call identifiers, written atomically with each file projection)
    /// and the current path/symbol universe, then applies only the difference to the stored edges.
    /// Resolution depends on global facts (path existence, unique symbol names, per-file edge budgets), so
    /// an add/remove elsewhere can create or invalidate edges of files whose own content is unchanged;
    /// recomputing against the whole universe keeps incremental state identical to a full rebuild. Only
    /// files with no valid stored inputs (pre-existing graphs, or an entity id that no longer matches) are
    /// re-read for general topology backfill. JVM direct imports also reconstruct bounded,
    /// exact-byte evidence for relevant sources and candidate targets in the current pass only.
    /// </summary>
    private (int Tests, int Dependencies, int Calls) LinkTopology(
        string repoRoot,
        string root,
        Dictionary<string, IndexedFile> files,
        bool replaceExisting,
        CancellationToken cancellationToken = default, bool requireCompleteInputs = false,
        Func<string, string?>? expectedHash = null)
    {
        int tests = 0, dependencies = 0, calls = 0;
        HashSet<string> allPaths = files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string scope = RepoScope(repoRoot);

        long topoStart = System.Diagnostics.Stopwatch.GetTimestamp();
        Dictionary<string, ContextEntityDto> uniqueSymbols = _graph.ListCallCandidatesBySourcePrefix(scope)
            .GroupBy(symbol => symbol.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
        var symbolPath = uniqueSymbols.ToDictionary(
            pair => pair.Key,
            pair => ParsePathAndSignature(pair.Value.MetadataJson).RelativePath ?? string.Empty,
            StringComparer.OrdinalIgnoreCase);

        if (!requireCompleteInputs) PhaseObserver?.Invoke("topology-symbols", System.Diagnostics.Stopwatch.GetElapsedTime(topoStart));
        topoStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var desired = new Dictionary<(string From, string Type, string To), string>();
        foreach ((string sourcePath, IndexedFile source) in files)
        {
            string? codePath = TryResolveCodeFileForTest(sourcePath, allPaths);
            if (codePath != null && files.TryGetValue(codePath, out IndexedFile? code)
                && desired.TryAdd((source.EntityId, RelationTests, code.EntityId),
                    "{\"heuristic\":\"test-name-convention\"}"))
                tests++;
        }

        // The full topology pass owns one immutable path snapshot. Build a
        // JVM leaf view only on its first explicit import, not once per import.
        JvmModuleLeafLookup? jvmModules = null;
        string? ResolveJvmLeaf(string extension, string leaf) =>
            (jvmModules ??= new JvmModuleLeafLookup(allPaths, cancellationToken)).Find(extension, leaf);

        var observations = new JvmObservationPass(_graph, repoRoot, cancellationToken);
        JvmDirectImportEvidence.TargetLookup? jvmTargets = null;
        string? ResolveJvmExact(string extension, string spec) =>
            (jvmTargets ??= ReadJvmTargets(files, observations, cancellationToken)).Find(extension, spec);

        void Process(string sourcePath, IndexedFile source, IReadOnlyList<string> specs, IReadOnlyList<string> callNames)
        {
            int dependencyBudget = MaximumDependencyRelationsPerFile;
            JvmDirectImportEvidence.Source? direct = specs.Count > 0
                && JvmQualifiedDeclarationIndex.SupportsExtension(Path.GetExtension(sourcePath).ToLowerInvariant())
                ? observations.Observe(source).Imports : null;
            foreach (string targetPath in ResolveImportSpecs(root, sourcePath, specs, allPaths, ResolveJvmLeaf, direct, ResolveJvmExact))
            {
                if (dependencyBudget-- <= 0) break;
                if (string.Equals(targetPath, sourcePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!files.TryGetValue(targetPath, out IndexedFile? target)) continue;
                if (desired.TryAdd((source.EntityId, RelationDependsOn, target.EntityId),
                        "{\"heuristic\":\"resolved-local-import\"}"))
                    dependencies++;
            }

            int callBudget = MaximumCallRelationsPerFile;
            foreach (string callName in callNames)
            {
                if (callBudget <= 0) break;
                if (!uniqueSymbols.TryGetValue(callName, out ContextEntityDto? targetSymbol)) continue;
                string targetPath = symbolPath[callName];
                if (string.IsNullOrWhiteSpace(targetPath)
                    || string.Equals(targetPath, sourcePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (desired.TryAdd((source.EntityId, RelationCalls, targetSymbol.Id),
                        "{\"heuristic\":\"unique-call-identifier\",\"name\":" + JsonQuote(callName) + "}"))
                {
                    callBudget--;
                    calls++;
                }
            }
        }

        if (!requireCompleteInputs) PhaseObserver?.Invoke("topology-tests", System.Diagnostics.Stopwatch.GetElapsedTime(topoStart));
        topoStart = System.Diagnostics.Stopwatch.GetTimestamp();
        // Pass 1: stored inputs, streamed. A row is only trusted when it belongs to the current file entity.
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ContextGraphStore.TopologyInputRow row in _graph.EnumerateTopologyInputs(scope))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = row.Source.Substring(scope.Length);
            if (!files.TryGetValue(path, out IndexedFile? file) || !string.Equals(file.EntityId, row.EntityId, StringComparison.Ordinal))
                continue;
            covered.Add(path);
            Process(path, file, ParseStringArray(row.ImportsJson), ParseStringArray(row.CallsJson));
        }

        if (!requireCompleteInputs) PhaseObserver?.Invoke("topology-pass1", System.Diagnostics.Stopwatch.GetElapsedTime(topoStart));
        // Pass 2: files without valid stored inputs are read once and backfilled.
        var backfill = new List<(string Source, string EntityId, ContextGraphStore.TopologyInputs Inputs)>();
        foreach ((string sourcePath, IndexedFile source) in files)
        {
            if (covered.Contains(sourcePath)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (requireCompleteInputs) throw new InvalidDataException("The private repository topology inputs are incomplete.");
            string[]? lines = ReadTopologyBackfillLines(source, cancellationToken, expectedHash);
            if (lines is null) continue;
            ContextGraphStore.TopologyInputs inputs = BuildTopologyInputs(sourcePath, lines, cancellationToken);
            backfill.Add((FileSource(repoRoot, sourcePath), source.EntityId, inputs));
            Process(sourcePath, source, ParseStringArray(inputs.ImportsJson), ParseStringArray(inputs.CallsJson));
        }
        if (backfill.Count > 0) _graph.UpsertTopologyInputs(backfill);

        cancellationToken.ThrowIfCancellationRequested();
        (int Tests, int Dependencies, int Calls) Apply()
        {
            var staleIds = new List<string>();
            if (replaceExisting)
            {
                foreach (ContextGraphStore.ScopedRelation existing in _graph.ListFileRelationsByScope(scope, TopologyRelationTypes, ownSourceOnly: expectedHash is not null))
                {
                    if (!desired.Remove((existing.FromEntityId, existing.RelationType, existing.ToEntityId)))
                        staleIds.Add(existing.Id);
                }
            }

            var creates = desired.Select(pair => new CreateContextRelationRequest
            {
                FromEntityId = pair.Key.From,
                RelationType = pair.Key.Type,
                ToEntityId = pair.Key.To,
                Source = scope,
                MetadataJson = pair.Value
            }).ToList();
            _graph.ApplyRelationDelta(staleIds, creates);
            return (tests, dependencies, calls);
        }
        return requireCompleteInputs ? Apply() : Timed("topology-apply", Apply);
    }

    private (int Tests, int Dependencies, int Calls) LinkTopologyIncremental(
        string repoRoot,
        string root,
        IReadOnlyCollection<string> affectedSourcePaths,
        IReadOnlyCollection<string> changedPaths,
        CancellationToken cancellationToken, Func<string, string?>? expectedHash)
    {
        string scope = RepoScope(repoRoot);
        var sourcePaths = affectedSourcePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidatePaths = new HashSet<string>(sourcePaths, StringComparer.OrdinalIgnoreCase);
        candidatePaths.UnionWith(changedPaths);

        List<ContextGraphStore.TopologyInputRow> inputRows = _graph.ListTopologyInputsByRelativePaths(scope, sourcePaths);
        Interlocked.Add(ref _topologyInputRowsLoadedForTest, inputRows.Count);
        var inputsByPath = new Dictionary<string, ContextGraphStore.TopologyInputs>(StringComparer.OrdinalIgnoreCase);
        foreach (ContextGraphStore.TopologyInputRow row in inputRows)
        {
            if (!row.Source.StartsWith(scope, StringComparison.Ordinal)) continue;
            inputsByPath[row.Source[scope.Length..]] = new ContextGraphStore.TopologyInputs(row.ImportsJson, row.CallsJson);
        }

        var limitedJvm = new HashSet<(string, string)>();
        var observations = new JvmObservationPass(_graph, repoRoot, cancellationToken);
        var jvmSources = LoadIndexedFiles(repoRoot, root, inputsByPath.Keys.Where(path =>
            JvmQualifiedDeclarationIndex.SupportsExtension(Path.GetExtension(path).ToLowerInvariant())
            && ParseStringArray(inputsByPath[path].ImportsJson).Length > 0), expectedHash);
        foreach ((string sourcePath, ContextGraphStore.TopologyInputs inputs) in inputsByPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var direct = jvmSources.TryGetValue(sourcePath, out var source) ? observations.Observe(source).Imports : null;
            AddImportResolutionCandidates(root, sourcePath, ParseStringArray(inputs.ImportsJson), scope, candidatePaths, direct, limitedJvm);
            candidatePaths.UnionWith(GetTestCodeCandidatePaths(sourcePath));
        }

        Dictionary<string, IndexedFile> files = LoadIndexedFiles(repoRoot, root, candidatePaths, expectedHash);
        var allPaths = files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourceFiles = sourcePaths
            .Where(path => files.ContainsKey(path))
            .ToDictionary(path => path, path => files[path], StringComparer.OrdinalIgnoreCase);

        var backfill = new List<(string Source, string EntityId, ContextGraphStore.TopologyInputs Inputs)>();
        // Indexed once: a linear scan of the rows per source file made this loop quadratic in repository size.
        var rowBySource = new Dictionary<string, ContextGraphStore.TopologyInputRow>(StringComparer.Ordinal);
        foreach (ContextGraphStore.TopologyInputRow item in inputRows) rowBySource.TryAdd(item.Source, item);
        foreach ((string sourcePath, IndexedFile source) in sourceFiles)
        {
            if (inputsByPath.TryGetValue(sourcePath, out ContextGraphStore.TopologyInputs? stored))
            {
                rowBySource.TryGetValue(FileSource(repoRoot, sourcePath), out ContextGraphStore.TopologyInputRow? row);
                if (row != null && string.Equals(row.EntityId, source.EntityId, StringComparison.Ordinal)) continue;
                inputsByPath.Remove(sourcePath);
            }

            cancellationToken.ThrowIfCancellationRequested();
            string[]? lines = ReadTopologyBackfillLines(source, cancellationToken, expectedHash);
            if (lines is null) continue;
            ContextGraphStore.TopologyInputs rebuilt = BuildTopologyInputs(sourcePath, lines, cancellationToken);
            inputsByPath[sourcePath] = rebuilt;
            backfill.Add((FileSource(repoRoot, sourcePath), source.EntityId, rebuilt));
        }
        if (backfill.Count > 0) _graph.UpsertTopologyInputs(backfill);

        int tests = 0, dependencies = 0, calls = 0;
        var desired = new Dictionary<(string From, string Type, string To), string>();
        var uniqueSymbolCache = new Dictionary<string, ContextEntityDto?>(StringComparer.OrdinalIgnoreCase);
        JvmDirectImportEvidence.TargetLookup? jvmTargets = null;
        string? ResolveJvmExact(string extension, string spec) =>
            (jvmTargets ??= ReadJvmTargets(files, observations, cancellationToken, limitedJvm)).Find(extension, spec);
        foreach ((string sourcePath, IndexedFile source) in sourceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!inputsByPath.TryGetValue(sourcePath, out ContextGraphStore.TopologyInputs? inputs)) continue;

            string? codePath = TryResolveCodeFileForTest(sourcePath, allPaths);
            if (codePath != null && files.TryGetValue(codePath, out IndexedFile? code)
                && desired.TryAdd((source.EntityId, RelationTests, code.EntityId),
                    "{\"heuristic\":\"test-name-convention\"}"))
                tests++;

            int dependencyBudget = MaximumDependencyRelationsPerFile;
            string[] specs = ParseStringArray(inputs.ImportsJson);
            JvmDirectImportEvidence.Source? direct = specs.Length > 0
                && JvmQualifiedDeclarationIndex.SupportsExtension(Path.GetExtension(sourcePath).ToLowerInvariant())
                ? observations.Observe(source).Imports : null;
            foreach (string targetPath in ResolveImportSpecs(root, sourcePath, specs, allPaths,
                jvmDirectImports: direct, scopedJvmExactLookup: ResolveJvmExact))
            {
                if (dependencyBudget-- <= 0) break;
                if (string.Equals(targetPath, sourcePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!files.TryGetValue(targetPath, out IndexedFile? target)) continue;
                if (desired.TryAdd((source.EntityId, RelationDependsOn, target.EntityId),
                        "{\"heuristic\":\"resolved-local-import\"}"))
                    dependencies++;
            }

            int callBudget = MaximumCallRelationsPerFile;
            foreach (string callName in ParseStringArray(inputs.CallsJson))
            {
                if (callBudget <= 0) break;
                if (!uniqueSymbolCache.TryGetValue(callName, out ContextEntityDto? targetSymbol))
                {
                    List<ContextEntityDto> candidates = _graph.ListSymbolCandidatesByName(scope, callName);
                    targetSymbol = candidates.Count == 1 ? candidates[0] : null;
                    uniqueSymbolCache[callName] = targetSymbol;
                }
                if (targetSymbol == null) continue;
                string targetPath = ParsePathAndSignature(targetSymbol.MetadataJson).RelativePath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(targetPath)
                    || string.Equals(targetPath, sourcePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (desired.TryAdd((source.EntityId, RelationCalls, targetSymbol.Id),
                        "{\"heuristic\":\"unique-call-identifier\",\"name\":" + JsonQuote(callName) + "}"))
                {
                    callBudget--;
                    calls++;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Timed("topology-apply", () =>
        {
            string[] sourceIds = sourceFiles.Values.Select(file => file.EntityId).ToArray();
            var staleIds = new List<string>();
            foreach (ContextGraphStore.ScopedRelation existing in _graph.ListFileRelationsByFromEntityIds(scope, sourceIds, TopologyRelationTypes))
                if (!desired.Remove((existing.FromEntityId, existing.RelationType, existing.ToEntityId)))
                    staleIds.Add(existing.Id);

            var creates = desired.Select(pair => new CreateContextRelationRequest
            {
                FromEntityId = pair.Key.From,
                RelationType = pair.Key.Type,
                ToEntityId = pair.Key.To,
                Source = scope,
                MetadataJson = pair.Value
            }).ToList();
            _graph.ApplyRelationDelta(staleIds, creates);
            return (tests, dependencies, calls);
        });
    }

    private static string[]? ReadTopologyBackfillLines(IndexedFile file, CancellationToken ct,
        Func<string, string?>? expectedHash)
    {
        if (expectedHash is not null)
        {
            string digest = expectedHash(file.RelativePath) ?? throw SnapshotChanged();
            byte[] content = ReadIndexableContent(file.FullPath, file.RelativePath, ct, digest) ?? throw SnapshotChanged();
            return DecodeLines(content);
        }
        try { return File.ReadAllLines(file.FullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void AddSourcePaths(HashSet<string> destination, string scope, IEnumerable<string> sources)
    {
        foreach (string source in sources)
            if (source.StartsWith(scope, StringComparison.Ordinal))
                destination.Add(source[scope.Length..].Replace('\\', '/'));
    }

    private void AddImportReferrerPaths(HashSet<string> destination, string root, string scope, IEnumerable<string> changedPaths)
    {
        HashSet<string> targets = changedPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Replace('\\', '/').Trim('/'))
            .Where(path => !IsNavigationOnlySourceExtension(Path.GetExtension(path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return;

        // Build the leaf set only for a JVM referrer. A large change set can
        // share it across every Java/Kotlin row without repeatedly walking paths.
        HashSet<string>? targetFileNames = null;
        foreach (ContextGraphStore.TopologyImportReferrer reference in
                 _graph.FindTopologyImportReferrers(scope, BuildImportPathTokens(targets)))
        {
            if (!reference.Source.StartsWith(scope, StringComparison.Ordinal)) continue;
            string importerPath = reference.Source[scope.Length..].Replace('\\', '/');
            if (ImportSpecTargetsAnyPath(root, scope, importerPath, reference.ImportSpec, targets, ref targetFileNames))
                destination.Add(importerPath);
        }
    }

    private bool ImportSpecTargetsAnyPath(string root, string scope, string sourcePath, string spec, HashSet<string> targetPaths, ref HashSet<string>? targetFileNames)
    {
        string sourceExtension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (sourceExtension is ".java" or ".kt")
        {
            // A new same-language leaf can invalidate a previously unique edge
            // without itself resolving. A removed leaf can restore that edge.
            string leaf = spec[(spec.LastIndexOf('.') + 1)..];
            if (leaf.Length == 0 || leaf == "*") return false;
            string fileName = leaf + sourceExtension;
            targetFileNames ??= targetPaths.Select(path => Path.GetFileName(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return targetFileNames.Contains(fileName);
        }

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddImportResolutionCandidates(root, sourcePath, new[] { spec }, scope, candidates);
        if (!candidates.Overlaps(targetPaths)) return false;
        // An added source candidate can make a previously unique alias ambiguous.
        // Rechecking only the winning target would leave the prior edge alive.
        // A Python module and a package initializer at the same stem also make
        // the dependency ambiguous. Rust's two module layouts are likewise
        // competing candidates, even when the changed file was not the prior winner.
        if (sourceExtension is ".py" or ".rs" || TypeScriptAliasExtensions(spec, sourceExtension).Length > 0
            || IsTypeScriptExtensionlessImport(spec, sourceExtension)) return true;

        List<string> existingPaths = _graph.ListFilePathsByRelativePaths(scope, candidates);
        foreach (string path in existingPaths) RecordIndexedFilePathLoadedForTest(path);
        var existingSet = existingPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ResolveImportSpecs(root, sourcePath, new[] { spec }, existingSet)
            .Any(targetPaths.Contains);
    }

    private void RecordIndexedFilePathLoadedForTest(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return;
        lock (_indexedFileLoadCounterGate)
            _indexedFilePathsLoadedForTest.Add(relativePath.Replace('\\', '/'));
    }

    private static IReadOnlyList<string> BuildImportPathTokens(IEnumerable<string> relativePaths)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in relativePaths)
        {
            string normalized = path.Replace('\\', '/').Trim('/');
            string fileName = Path.GetFileName(normalized);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            if (fileName.Length >= 2) tokens.Add(fileName);
            if (stem.Length >= 1) tokens.Add(stem);
            string parentName = Path.GetFileName(Path.GetDirectoryName(normalized)) ?? string.Empty;
            if (fileName.Equals("__init__.py", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("index", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("mod.rs", StringComparison.OrdinalIgnoreCase))
            {
                if (parentName.Length >= 1) tokens.Add(parentName);
                if (fileName.Equals("__init__.py", StringComparison.OrdinalIgnoreCase)) tokens.Add(".");
            }
        }
        return tokens.ToArray();
    }

    private static IReadOnlyCollection<string> BuildTestCounterpartPaths(string relativePath)
    {
        var candidates = new HashSet<string>(GetTestCodeCandidatePaths(relativePath), StringComparer.OrdinalIgnoreCase);
        string fileName = Path.GetFileNameWithoutExtension(relativePath);
        string extension = Path.GetExtension(relativePath);
        if (IsCppInlineImplementationExtension(extension) || IsNavigationOnlySourceExtension(extension)) return Array.Empty<string>();
        string directory = Path.GetDirectoryName(relativePath)?.Replace('\\', '/') ?? string.Empty;
        string[] directories = new[] { directory }.Concat(GetMirroredTestDirectories(directory)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] extensions = IsCppExtension(extension)
            ? new[] { ".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx" }
            : new[] { extension };

        foreach (string dir in directories)
        foreach (string ext in extensions)
        foreach (string suffix in TestSuffixes)
        {
            string testPrefix = suffix.TrimStart('.', '_') + "_";
            candidates.Add(CombineRelative(dir, fileName + suffix + ext));
            candidates.Add(CombineRelative(dir, testPrefix + fileName + ext));
        }

        foreach (string testDirectory in new[] { "tests", "test", "__tests__", "Tests" })
        foreach (string ext in extensions)
        foreach (string suffix in TestSuffixes)
            candidates.Add(CombineRelative(testDirectory, fileName + suffix + ext));

        return candidates.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
    }

    private static IReadOnlyCollection<string> GetMirroredTestDirectories(string directory)
    {
        if (string.IsNullOrEmpty(directory)) return Array.Empty<string>();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string testDir in new[] { "tests", "test", "__tests__", "Tests" })
            if (Regex.IsMatch(directory, "(^|/)src(/|$)", RegexOptions.IgnoreCase))
                result.Add(Regex.Replace(directory, "(^|/)src(?=/|$)", "$1" + testDir, RegexOptions.IgnoreCase));
        return result;
    }

    private static IReadOnlyCollection<string> GetTestCodeCandidatePaths(string testRelativePath)
    {
        string fileName = Path.GetFileNameWithoutExtension(testRelativePath);
        string extension = Path.GetExtension(testRelativePath);
        if (IsCppInlineImplementationExtension(extension) || IsNavigationOnlySourceExtension(extension)) return Array.Empty<string>();
        string directory = Path.GetDirectoryName(testRelativePath)?.Replace('\\', '/') ?? string.Empty;
        string? candidateBaseName = null;
        foreach (string suffix in TestSuffixes.OrderByDescending(value => value.Length))
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && fileName.Length > suffix.Length)
            {
                candidateBaseName = fileName[..^suffix.Length];
                break;
            }
            string prefix = suffix.TrimStart('.', '_') + "_";
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && fileName.Length > prefix.Length)
            {
                candidateBaseName = fileName[prefix.Length..];
                break;
            }
        }
        candidateBaseName = candidateBaseName?.TrimEnd('.', '_');
        if (string.IsNullOrWhiteSpace(candidateBaseName)) return Array.Empty<string>();

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] extensions = IsCppExtension(extension)
            ? new[] { ".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx" }
            : new[] { extension };
        string[] directories = new[] { directory }.Concat(GetMirroredSourceDirectories(directory)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string dir in directories)
        foreach (string ext in extensions)
            candidates.Add(CombineRelative(dir, candidateBaseName + ext));
        return candidates;
    }

    private static IReadOnlyCollection<string> GetMirroredSourceDirectories(string directory)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string testDir in new[] { "tests", "test", "__tests__", "Tests" })
            if (directory.Contains(testDir, StringComparison.OrdinalIgnoreCase))
                result.Add(Regex.Replace(directory, Regex.Escape(testDir), "src", RegexOptions.IgnoreCase));
        return result;
    }

    internal static bool IsCppExtension(string extension) => extension is ".c" or ".cc" or ".cpp" or ".cxx" or ".h" or ".hh" or ".hpp" or ".hxx";

    // Template and inline implementation files are commonly included textually.
    // Keep them out of the extensionless-module and test-counterpart guesses.
    internal static bool IsCppInlineImplementationExtension(string extension) =>
        extension.Equals(".ipp", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".tpp", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".inl", StringComparison.OrdinalIgnoreCase);

    internal static bool UsesCppImportSyntax(string extension) =>
        IsCppExtension(extension) || IsCppInlineImplementationExtension(extension);

    // Type stubs and syntax-only C# scripts are navigable source files, but
    // are not passed to runtime import, test-counterpart or call inference.
    internal static bool IsPythonStubExtension(string extension) =>
        extension.Equals(".pyi", StringComparison.OrdinalIgnoreCase);

    internal static bool IsCSharpScriptExtension(string extension) =>
        extension.Equals(".csx", StringComparison.OrdinalIgnoreCase);

    private static bool IsNavigationOnlySourceExtension(string extension) =>
        IsPythonStubExtension(extension) || IsCSharpScriptExtension(extension);

    internal static bool IsPythonDeclarationExtension(string extension) =>
        extension.Equals(".py", StringComparison.OrdinalIgnoreCase) || IsPythonStubExtension(extension);

    private static bool IsIndexableSourceExtension(string extension) =>
        IndexableExtensions.Contains(extension) || IsCppInlineImplementationExtension(extension)
        || IsNavigationOnlySourceExtension(extension);

    private void AddImportResolutionCandidates(
        string root,
        string sourcePath,
        IEnumerable<string> specs,
        string scope,
        HashSet<string> candidates, JvmDirectImportEvidence.Source? jvmImports = null,
        HashSet<(string Extension, string Leaf)>? limitedJvm = null)
    {
        string extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        bool moduleName = extension is ".rs" or ".java" or ".kt";
        string sourceDirectory = Path.GetDirectoryName(sourcePath)?.Replace('\\', '/') ?? string.Empty;
        foreach (string spec in specs)
        {
            if (moduleName && extension == ".rs")
            {
                string stem = spec.Replace("::", "/").Replace('.', '/');
                candidates.Add(CombineRelative(sourceDirectory, stem + ".rs"));
                candidates.Add(CombineRelative(sourceDirectory, stem + "/mod.rs"));
                candidates.Add(stem + ".rs");
                candidates.Add(stem + "/mod.rs");
                continue;
            }
            if (moduleName)
            {
                if (jvmImports?.UnconfirmedImports.Contains(spec) == true) continue;
                string simpleName = spec.Split('.').LastOrDefault() ?? string.Empty;
                string expectedExtension = extension == ".kt" ? ".kt" : ".java";
                if (simpleName.Length > 0 && simpleName != "*")
                {
                    bool direct = jvmImports?.DirectImports.Contains(spec) == true;
                    List<string> namedPaths = direct
                        ? _graph.ListJvmFilePathsByLeaf(scope, simpleName, expectedExtension)
                        : _graph.ListFilePathsByName(scope, simpleName + expectedExtension);
                    if (direct && namedPaths.Count > JvmDirectImportEvidence.MaximumLeafCandidates)
                    {
                        limitedJvm?.Add((expectedExtension, simpleName));
                        continue;
                    }
                    foreach (string path in namedPaths) RecordIndexedFilePathLoadedForTest(path);
                    candidates.UnionWith(namedPaths);
                }
                continue;
            }

            if (extension == ".py")
            {
                candidates.UnionWith(PythonRelativeCandidates(root, sourceDirectory, spec));
                continue;
            }

            if (extension == ".rb")
            {
                if (RubyRelativeCandidate(root, sourceDirectory, spec) is { } ruby) candidates.Add(ruby);
                continue;
            }

            if (TypeScriptSyntaxProtocol.SupportsExtension(extension) && !IsTypeScriptRelativeModuleSpec(spec)) continue;

            string normalizedSpec = CombineRelative(sourceDirectory, spec.Replace('\\', '/'));

            string? canonical = NormalizeWithinRoot(root, normalizedSpec);
            if (canonical != null && !IsNavigationOnlySourceExtension(Path.GetExtension(canonical)))
            {
                if (IsTypeScriptExtensionlessImport(spec, extension))
                {
                    candidates.UnionWith(TypeScriptExtensionlessCandidates(canonical, spec));
                    continue;
                }
                candidates.Add(canonical);
                foreach (string aliasExtension in TypeScriptAliasExtensions(spec, extension))
                    candidates.Add(Path.ChangeExtension(canonical, aliasExtension));
                if (string.IsNullOrEmpty(Path.GetExtension(canonical)))
                {
                    if (!string.IsNullOrEmpty(extension)) candidates.Add(canonical + extension);
                    foreach (string ext in IndexableExtensions) candidates.Add(canonical + ext);
                    foreach (string ext in IndexableExtensions) candidates.Add(canonical.TrimEnd('/') + "/index" + ext);
                }
            }

            if (UsesCppImportSyntax(extension))
            {
                string? rootRelative = NormalizeWithinRoot(root, spec.Replace('\\', '/'));
                if (rootRelative != null && !IsNavigationOnlySourceExtension(Path.GetExtension(rootRelative))) candidates.Add(rootRelative);
            }
        }
    }

    private static readonly Regex CppInclude = new(
        "^\\s*#\\s*include\\s*\"([^\"]+)\"", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex JsRelativeImport = new(
        "(?:\\bfrom\\s*|\\bimport\\s*\\(\\s*|\\brequire\\s*\\(\\s*)['\"](\\.[^'\"]+)['\"]",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex PythonRelativeImport = new(
        @"^\s*from\s+(\.+[A-Za-z0-9_.]*)\s+import\s+", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    // Permit parentheses only as a matched wrapper around the same lone literal.
    private static readonly Regex RubyRelativeRequire = new(
        """^\s*require_relative(?:[ \t]*(?<paren>\()[ \t]*|[ \t]+)(?<quote>['"])(?<path>[A-Za-z0-9_./-]+)\k<quote>[ \t]*(?(paren)\)[ \t]*);?[ \t]*(?:#.*)?$""",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex RustModule = new(
        @"^\s*(?:pub\s+)?mod\s+([A-Za-z_]\w*)\s*;", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    // A package or type wildcard cannot establish a leaf-file dependency.
    // Admit only an entire simple explicit import, not a matching prefix.
    private const string JvmExplicitImportPrefix = @"^\s*import\s+([A-Za-z_]\w*(?:[ \t]*\.[ \t]*[A-Za-z_]\w*)+)";
    private static readonly Regex JavaExplicitImport = new(
        JvmExplicitImportPrefix + @"\s*;\s*(?://.*)?$", RegexOptions.Compiled | RegexOptions.NonBacktracking);
    // A Java static import names an owner type, whether it selects one
    // member or all static members. Ordinary package wildcards stay out.
    private static readonly Regex JavaExplicitStaticImportOwner = new(
        @"^\s*import\s+static\s+([A-Za-z_]\w*(?:[ \t]*\.[ \t]*[A-Za-z_]\w*)+)[ \t]*\.[ \t]*(?:[A-Za-z_]\w*|\*)\s*;\s*(?://.*)?$",
        RegexOptions.Compiled | RegexOptions.NonBacktracking);
    private static readonly Regex KotlinDirectImport = new(
        JvmExplicitImportPrefix + @"\s*;?\s*(?://.*)?$", RegexOptions.Compiled | RegexOptions.NonBacktracking);
    private static readonly Regex KotlinExplicitImport = new(
        JvmExplicitImportPrefix + @"(?:\s+as\s+[A-Za-z_]\w*)?\s*;?\s*(?://.*)?$",
        RegexOptions.Compiled | RegexOptions.NonBacktracking);
    // The existing JVM recognizer supports one-line explicit imports. Ignore
    // lookalike lines inside block comments or multi-line string literals before
    // giving them a file edge; this is lexical masking, not a JVM parser.
    private sealed class JvmImportLexicalState(bool kotlin, bool trackScriptScope = false)
    {
        private int _commentDepth;
        private bool _tripleQuoted;
        private Stack<char>? _scriptDelimiters;
        private bool _scriptScopeUnconfirmed;
        internal bool CanReadImport => _commentDepth == 0 && !_tripleQuoted;
        internal bool StartsAtScriptTopLevel => CanReadImport && !_scriptScopeUnconfirmed
            && (_scriptDelimiters?.Count ?? 0) == 0;

        internal void Observe(ReadOnlySpan<char> line)
        {
            for (int i = 0; i < line.Length; i++)
            {
                char current = line[i];
                char next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (_commentDepth > 0)
                {
                    if (current == '*' && next == '/')
                    {
                        _commentDepth--;
                        i++;
                    }
                    else if (kotlin && current == '/' && next == '*')
                    {
                        _commentDepth++;
                        i++;
                    }
                    continue;
                }

                if (_tripleQuoted)
                {
                    if (trackScriptScope && current == '$' && next == '{') _scriptScopeUnconfirmed = true;
                    // Kotlin raw string quotes are not backslash-escaped; Java text block quotes can be.
                    if (!kotlin && current == '\\') i++;
                    else if (current == '"' && next == '"' && i + 2 < line.Length && line[i + 2] == '"')
                    {
                        _tripleQuoted = false;
                        i += 2;
                    }
                    continue;
                }

                if (current == '/' && next == '/') return;
                if (current == '/' && next == '*')
                {
                    _commentDepth = 1;
                    i++;
                }
                else if (current == '"' && next == '"' && i + 2 < line.Length && line[i + 2] == '"')
                {
                    _tripleQuoted = true;
                    i += 2;
                }
                else if (current is '\'' or '"' || kotlin && current == '`')
                {
                    char quote = line[i++];
                    for (; i < line.Length; i++)
                    {
                        if (line[i] == quote) break;
                        if (trackScriptScope && quote == '"' && line[i] == '$' && i + 1 < line.Length && line[i + 1] == '{')
                            _scriptScopeUnconfirmed = true;
                        if (line[i] == '\\' && quote != '`') i++;
                    }
                    if (trackScriptScope && i >= line.Length) _scriptScopeUnconfirmed = true;
                }
                else if (trackScriptScope && !_scriptScopeUnconfirmed)
                {
                    char expectedEnd = current switch { '{' => '}', '(' => ')', '[' => ']', _ => '\0' };
                    if (expectedEnd != '\0')
                    {
                        if ((_scriptDelimiters?.Count ?? 0) >= 1024) _scriptScopeUnconfirmed = true;
                        else (_scriptDelimiters ??= new()).Push(expectedEnd);
                    }
                    else if (current is '}' or ')' or ']')
                    {
                        if (_scriptDelimiters is not { Count: > 0 } || _scriptDelimiters.Pop() != current)
                            _scriptScopeUnconfirmed = true;
                    }
                }
            }
        }
    }

    // Restrict the one-line Rust import and declaration heuristics to source,
    // not examples in nested comments, cooked strings or hash-delimited raw strings.
    private sealed class RustLexicalState(bool trackDelimiters = false)
    {
        private int _commentDepth;
        private int _rawHashes = -1;
        private bool _quoted;
        private Stack<char>? _delimiterEnds;
        private bool _unexpectedDelimiter;
        internal bool StartsInCode => _commentDepth == 0 && _rawHashes < 0 && !_quoted;
        internal bool StartsAtTopLevel => StartsInCode && !_unexpectedDelimiter && (_delimiterEnds?.Count ?? 0) == 0;

        internal void Observe(ReadOnlySpan<char> line, CancellationToken ct)
        {
            int nextCancellationCheck = 0;
            for (int i = 0; i < line.Length; i++)
            {
                if (i >= nextCancellationCheck)
                {
                    ct.ThrowIfCancellationRequested();
                    nextCancellationCheck = i + 1024;
                }
                char current = line[i];
                char next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (_commentDepth > 0)
                {
                    if (current == '*' && next == '/') { _commentDepth--; i++; }
                    else if (current == '/' && next == '*') { _commentDepth++; i++; }
                    continue;
                }

                if (_rawHashes >= 0)
                {
                    if (current != '"') continue;
                    int close = i + 1;
                    while (close < line.Length && close - i <= _rawHashes && line[close] == '#') close++;
                    if (close - i - 1 == _rawHashes) { _rawHashes = -1; i = close - 1; }
                    continue;
                }

                if (_quoted)
                {
                    if (current == '\\') i++;
                    else if (current == '"') _quoted = false;
                    continue;
                }

                if (current == '/' && next == '/') return;
                if (current == '/' && next == '*') { _commentDepth = 1; i++; }
                else if (current == 'r' && (i == 0 || !IdentifierChar(line[i - 1])
                    || (line[i - 1] is 'b' or 'c' && (i == 1 || !IdentifierChar(line[i - 2])))))
                {
                    int open = i + 1;
                    // Rust allows at most 255 hashes. r#name is an identifier.
                    while (open < line.Length && open - i <= 255 && line[open] == '#') open++;
                    if (open < line.Length && line[open] == '"') { _rawHashes = open - i - 1; i = open; }
                }
                else if (current == '"') _quoted = true;
                else if (current == '\'' && i + 2 < line.Length && line[i + 2] == '\'' && next != '\\') i += 2;
                else if (current == '\'' && next == '\\' && i + 3 < line.Length && line[i + 3] == '\'') i += 3;
                else if (trackDelimiters && !_unexpectedDelimiter)
                {
                    char expectedEnd = current switch { '(' => ')', '[' => ']', '{' => '}', _ => '\0' };
                    if (expectedEnd != '\0') (_delimiterEnds ??= new()).Push(expectedEnd);
                    else if (current is ')' or ']' or '}')
                        _unexpectedDelimiter = _delimiterEnds is null
                            || !_delimiterEnds.TryPop(out char expected) || expected != current;
                }
                // Unmatched apostrophes are lifetimes, not multiline literals.
            }
        }

        private static bool IdentifierChar(char value) => value == '_' || char.IsLetterOrDigit(value);
    }

    private static readonly Regex CallIdentifier = new(
        @"\b([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>\r\n]{0,120}>)?\s*\(",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private const int MaximumImportSpecsPerFile = 2048;

    /// <summary>Raw local-import specifiers, retaining the existing heuristic order and appending syntax-only imports.</summary>
    internal static IReadOnlyList<string> ExtractImportSpecs(string sourcePath, string[] lines,
        CancellationToken cancellationToken = default, JavaScriptDeclarationIndex.FileSyntax? jsSyntax = null,
        HashSet<string>? directJvm = null, HashSet<string>? refusedJvm = null)
    {
        string extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (JavaScriptDeclarationIndex.RequiresOwnedModuleSyntax(extension))
            return JavaScriptDeclarationIndex.ReadStaticRelativeImports(extension, lines, cancellationToken, jsSyntax)
                .Distinct(StringComparer.Ordinal).Take(MaximumImportSpecsPerFile).ToArray();
        var specs = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        CppIncludeLexicalState? cpp = UsesCppImportSyntax(extension) ? new() : null;
        JvmImportLexicalState? jvm = extension is ".java" or ".kt" ? new(extension == ".kt") : null;
        RustLexicalState? rust = extension == ".rs" ? new() : null;
        PythonImportLexicalState? python = extension == ".py" ? new() : null;
        bool directJvmHeader = directJvm is not null;
        foreach (string line in lines.Take(20_000))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cpp is not null && !cpp.Observe(line, cancellationToken)) continue;
            if (jvm is not null)
            {
                bool canReadImport = jvm.CanReadImport;
                if (directJvmHeader && extension == ".java" && line.Contains(@"\u", StringComparison.Ordinal))
                {
                    refusedJvm!.UnionWith(directJvm!);
                    directJvm!.Clear();
                    directJvmHeader = false;
                }
                jvm.Observe(line);
                if (!canReadImport)
                {
                    if (directJvmHeader && jvm.CanReadImport && !JvmCommentClosesAtEnd(line))
                        directJvmHeader = false;
                    continue;
                }
                if (directJvmHeader && !IsJvmHeaderLine(line)) directJvmHeader = false;
            }
            if (rust is not null)
            {
                bool canReadModule = rust.StartsInCode;
                rust.Observe(line, cancellationToken);
                if (!canReadModule) continue;
            }
            if (python is not null)
            {
                bool canReadImport = python.StartsInCode;
                python.Observe(line, cancellationToken);
                if (!canReadImport) continue;
            }
            Match match = Match.Empty;
            try
            {
                if (cpp is not null)
                    match = CppInclude.Match(line);
                else if (extension is ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs" or ".mts" or ".cts")
                    match = JsRelativeImport.Match(line);
                else if (extension == ".py")
                    match = PythonRelativeImport.Match(line);
                else if (extension == ".rb")
                    match = RubyRelativeRequire.Match(line);
                else if (extension == ".rs")
                    match = RustModule.Match(line);
                else if (extension == ".java")
                {
                    match = JavaExplicitImport.Match(line);
                    if (!match.Success) match = JavaExplicitStaticImportOwner.Match(line);
                }
                else if (extension == ".kt")
                    match = KotlinExplicitImport.Match(line);
            }
            catch (RegexMatchTimeoutException) { continue; }
            if (!match.Success || match.Groups.Count < 2) continue;
            string spec = (extension == ".rb" ? match.Groups["path"] : match.Groups[1]).Value.Trim();
            if ((extension is ".java" or ".kt") && spec.AsSpan().IndexOfAny(' ', '\t') >= 0)
                spec = spec.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("\t", string.Empty, StringComparison.Ordinal);
            if (directJvm is not null && (extension == ".kt" ? KotlinDirectImport : JavaExplicitImport).IsMatch(line))
            {
                if (directJvmHeader && JvmDirectImportEvidence.IsQualifiedName(spec)) directJvm.Add(spec);
                else refusedJvm!.Add(spec);
            }
            if (seen.Add(spec)) specs.Add(spec);
            if (specs.Count >= MaximumImportSpecsPerFile) break;
        }
        if (specs.Count < MaximumImportSpecsPerFile)
            foreach (string spec in JavaScriptDeclarationIndex.ReadStaticRelativeImports(extension, lines, cancellationToken, jsSyntax))
            {
                if (seen.Add(spec)) specs.Add(spec);
                if (specs.Count >= MaximumImportSpecsPerFile) break;
            }
        return specs;
    }

    private static bool JvmCommentClosesAtEnd(string line)
    {
        int end = line.LastIndexOf("*/", StringComparison.Ordinal);
        return end >= 0 && line.AsSpan(end + 2).Trim().IsEmpty;
    }

    private static bool IsJvmHeaderLine(string line)
    {
        ReadOnlySpan<char> text = line.AsSpan().TrimStart();
        if (text.IsEmpty || text.StartsWith("//", StringComparison.Ordinal)) return true;
        if (text.StartsWith("/*", StringComparison.Ordinal))
        {
            int end = text.IndexOf("*/", StringComparison.Ordinal);
            return end < 0 || text[(end + 2)..].Trim().IsEmpty;
        }
        return text.StartsWith("package ", StringComparison.Ordinal) || text.StartsWith("package\t", StringComparison.Ordinal)
            || text.StartsWith("import ", StringComparison.Ordinal) || text.StartsWith("import\t", StringComparison.Ordinal);
    }

    /// <summary>Resolves stored specifiers against the current path universe (the part that depends on other files).</summary>
    internal static IReadOnlyList<string> ResolveImportSpecs(
        string root,
        string sourcePath,
        IEnumerable<string> specs,
        IReadOnlySet<string> allPaths,
        Func<string, string, string?>? scopedJvmLeafLookup = null,
        JvmDirectImportEvidence.Source? jvmDirectImports = null, Func<string, string, string?>? scopedJvmExactLookup = null)
    {
        string extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (jvmDirectImports?.Invalid == true) return Array.Empty<string>();
        bool moduleName = extension is ".rs" or ".java" or ".kt";
        var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string spec in specs)
        {
            if (jvmDirectImports?.UnconfirmedImports.Contains(spec) == true) continue;
            string? target = scopedJvmExactLookup is not null && jvmDirectImports?.DirectImports.Contains(spec) == true
                ? scopedJvmExactLookup(extension, spec)
                : moduleName ? ResolveModuleName(sourcePath, spec, extension, allPaths, scopedJvmLeafLookup)
                : ResolvePathImport(root, sourcePath, spec, extension, allPaths);
            if (target != null) resolved.Add(target);
            if (resolved.Count >= MaximumDependencyRelationsPerFile) break;
        }
        return resolved.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static IReadOnlyList<string> ExtractLocalDependencies(
        string root,
        string sourcePath,
        string[] lines,
        IReadOnlySet<string> allPaths) =>
        ResolveImportSpecs(root, sourcePath, ExtractImportSpecs(sourcePath, lines), allPaths);

    private static ContextGraphStore.TopologyInputs BuildTopologyInputsForSnapshot(string relative, string[] lines,
        int contentBytes, CancellationToken ct, out JvmDirectImportEvidence.Observation? jvm,
        JavaScriptDeclarationIndex.FileSyntax? jsSyntax = null, JvmQualifiedDeclarationIndex.Declaration? declared = null,
        bool declarationAlreadyObserved = false)
    {
        jvm = null;
        string extension = Path.GetExtension(relative).ToLowerInvariant();
        if (!JvmQualifiedDeclarationIndex.SupportsExtension(extension)) return BuildTopologyInputs(relative, lines, ct, jsSyntax);
        if (contentBytes > JvmDirectImportEvidence.MaximumWitnessBytes)
        {
            jvm = JvmDirectImportEvidence.UnconfirmedFile;
            return BuildTopologyInputs(relative, lines, ct);
        }
        var direct = new HashSet<string>(StringComparer.Ordinal);
        var refused = new HashSet<string>(StringComparer.Ordinal);
        ContextGraphStore.TopologyInputs inputs = BuildTopologyInputs(relative, lines, ct, directJvm: direct, refusedJvm: refused);
        if (!declarationAlreadyObserved) declared = JvmQualifiedDeclarationIndex.TryRead(relative, extension, lines, ct);
        jvm = new(declared?.QualifiedName, JvmDirectImportEvidence.PrepareSource(direct, refused));
        return inputs;
    }

    private static JvmDirectImportEvidence.TargetLookup ReadJvmTargets(IReadOnlyDictionary<string, IndexedFile> files,
        JvmObservationPass observations, CancellationToken ct, IReadOnlySet<(string Extension, string Leaf)>? limited = null)
    {
        var byId = files.Values.Where(file => JvmQualifiedDeclarationIndex.SupportsExtension(
            Path.GetExtension(file.RelativePath).ToLowerInvariant())).ToDictionary(file => file.EntityId, StringComparer.Ordinal);
        return new(byId.Values.Select(file => (file.RelativePath, file.EntityId)), id => observations.Observe(byId[id]), ct, limited);
    }

    private sealed class JvmObservationPass(ContextGraphStore graph, string repoRoot, CancellationToken ct)
    {
        private readonly Dictionary<string, JvmDirectImportEvidence.Observation> _observed = new(StringComparer.Ordinal);

        internal JvmDirectImportEvidence.Observation Observe(IndexedFile file)
        {
            ct.ThrowIfCancellationRequested();
            if (file.CapturedJvm is { } captured) return captured; // Immutable private stage bytes; never re-open the workspace.
            if (!_observed.TryGetValue(file.EntityId, out var value)) _observed.Add(file.EntityId, value = Read(file));
            return value;
        }

        internal void Remember(string fileId, JvmDirectImportEvidence.Observation proof) => _observed.TryAdd(fileId, proof);

        private JvmDirectImportEvidence.Observation Read(IndexedFile file)
        {
            if (file.ContentHash is null || !graph.IsCurrentTopologyFile(FileSource(repoRoot, file.RelativePath), file.EntityId)
                || !IsOrdinaryRepositoryPath(repoRoot, file.RelativePath, ct))
                return JvmDirectImportEvidence.UnconfirmedFile;
            byte[]? bytes = ReadIndexableContent(file.FullPath, file.RelativePath, ct, file.ContentHash,
                JvmDirectImportEvidence.MaximumWitnessBytes);
            if (bytes is null) return JvmDirectImportEvidence.UnconfirmedFile;
            BuildTopologyInputsForSnapshot(file.RelativePath, DecodeLines(bytes), bytes.Length, ct, out var observation);
            return observation ?? JvmDirectImportEvidence.UnconfirmedFile;
        }
    }

    internal static bool IsOrdinaryRepositoryPath(string root, string relative, CancellationToken ct,
        Func<string, FileAttributes>? readAttributes = null)
    {
        if (!SavedRepoSymbolSearchPolicy.IsSafeRelativePath(relative)) return false;
        readAttributes ??= File.GetAttributes;
        try
        {
            ct.ThrowIfCancellationRequested();
            string fullRoot = Path.GetFullPath(root);
            if (OperatingSystem.IsWindows())
            {
                string? volume = Path.GetPathRoot(fullRoot);
                if (volume is not { Length: 3 } || !char.IsAsciiLetter(volume[0])
                    || volume[1] != ':' || volume[2] != Path.DirectorySeparatorChar
                    || new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                    return false;
            }

            string path = Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            string? parent = Path.GetDirectoryName(path);
            if (parent is null || CorporatePackagePathObservation.InspectDirectoryChain(parent, Read)
                != DirectoryObservation.Ordinary)
                return false;
            const FileAttributes blocked = FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath;
            return (Read(path) & blocked) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException)
        { return false; }

        // Ancestors are observed before their descendants, and before content is
        // opened. This is a point-in-time observation, not an atomic path lease.
        FileAttributes Read(string path)
        {
            ct.ThrowIfCancellationRequested();
            return readAttributes(path);
        }
    }

    private static string? ParseJvmFileHash(string? metadata, string path)
    {
        if (metadata is not { Length: > 0 and <= 4096 }) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(metadata);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            string? hash = null;
            bool matchedPath = false;
            foreach (JsonProperty property in doc.RootElement.EnumerateObject())
            {
                if (property.NameEquals("relativePath"))
                {
                    if (matchedPath || property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() != path) return null;
                    matchedPath = true;
                }
                else if (property.NameEquals("contentHash"))
                {
                    if (hash is not null || property.Value.ValueKind != JsonValueKind.String
                        || property.Value.GetString() is not { Length: 64 } exact || !exact.All(Uri.IsHexDigit)) return null;
                    hash = exact;
                }
            }
            return matchedPath ? hash : null;
        }
        catch (JsonException) { return null; }
    }

    private static ContextGraphStore.TopologyInputs BuildTopologyInputs(string relativePath, string[] lines,
        CancellationToken ct, JavaScriptDeclarationIndex.FileSyntax? jsSyntax = null, HashSet<string>? directJvm = null,
        HashSet<string>? refusedJvm = null) =>
        IsNavigationOnlySourceExtension(Path.GetExtension(relativePath)) ? new("[]", "[]")
            : new(JsonSerializer.Serialize(ExtractImportSpecs(relativePath, lines, ct, jsSyntax, directJvm, refusedJvm)),
                JsonSerializer.Serialize(ExtractCallIdentifiers(lines)));

    private static string[] ParseStringArray(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>(); }
        catch (JsonException) { return Array.Empty<string>(); }
    }

    private static string? ResolveModuleName(
        string sourcePath,
        string spec,
        string extension,
        IReadOnlySet<string> allPaths,
        Func<string, string, string?>? scopedJvmLeafLookup)
    {
        string sourceDirectory = Path.GetDirectoryName(sourcePath)?.Replace('\\', '/') ?? string.Empty;
        if (extension == ".rs")
        {
            string stem = spec.Replace("::", "/").Replace('.', '/');
            foreach (string directory in sourceDirectory.Length == 0 ? new[] { string.Empty } : new[] { sourceDirectory, string.Empty })
            {
                string flat = CombineRelative(directory, stem + ".rs");
                string nested = CombineRelative(directory, stem + "/mod.rs");
                bool hasFlat = allPaths.Contains(flat), hasNested = allPaths.Contains(nested);
                // Keep the existing local-before-root heuristic, but Rust
                // forbids both representations of the same outlined module.
                // A competing local pair must not fall through to a root match.
                if (hasFlat && hasNested) return null;
                if (hasFlat || hasNested) return hasFlat ? flat : nested;
            }
            return null;
        }

        string simpleName = spec.Split('.').LastOrDefault() ?? string.Empty;
        if (simpleName.Length == 0 || simpleName == "*") return null;
        string expectedExtension = extension == ".kt" ? ".kt" : ".java";
        if (scopedJvmLeafLookup is not null) return scopedJvmLeafLookup(expectedExtension, simpleName);
        List<string> matches = allPaths.Where(path =>
                string.Equals(Path.GetExtension(path), expectedExtension, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileNameWithoutExtension(path), simpleName, StringComparison.Ordinal))
            .Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    // Only the full-pass caller supplies this view. The scoped incremental
    // path continues to load and resolve only the relevant candidates.
    internal sealed class JvmModuleLeafLookup
    {
        private readonly Dictionary<(bool Kotlin, string Leaf), string?> _unique = new();

        internal JvmModuleLeafLookup(IEnumerable<string> paths, CancellationToken ct)
        {
            foreach (string path in paths)
            {
                ct.ThrowIfCancellationRequested();
                string extension = Path.GetExtension(path);
                bool kotlin = extension.Equals(".kt", StringComparison.OrdinalIgnoreCase);
                if (!kotlin && !extension.Equals(".java", StringComparison.OrdinalIgnoreCase)) continue;
                // The tuple's string key is ordinal, like ResolveModuleName.
                // Keep ambiguity even when a third matching path is present.
                var key = (kotlin, Path.GetFileNameWithoutExtension(path));
                if (!_unique.TryAdd(key, path)) _unique[key] = null;
            }
        }

        internal string? Find(string extension, string leaf) =>
            _unique.GetValueOrDefault((extension == ".kt", leaf));
    }

    private static string? ResolvePathImport(
        string root,
        string sourcePath,
        string spec,
        string sourceExtension,
        IReadOnlySet<string> allPaths)
    {
        string sourceDirectory = Path.GetDirectoryName(sourcePath)?.Replace('\\', '/') ?? string.Empty;
        if (sourceExtension == ".py")
        {
            string[] exact = PythonRelativeCandidates(root, sourceDirectory, spec).Where(allPaths.Contains).ToArray();
            return exact.Length == 1 ? exact[0] : null;
        }

        if (sourceExtension == ".rb")
            return RubyRelativeCandidate(root, sourceDirectory, spec) is { } ruby && allPaths.Contains(ruby) ? ruby : null;

        if (TypeScriptSyntaxProtocol.SupportsExtension(sourceExtension) && !IsTypeScriptRelativeModuleSpec(spec))
            return null;

        string normalizedSpec = CombineRelative(sourceDirectory, spec.Replace('\\', '/'));

        string? canonicalRelative = NormalizeWithinRoot(root, normalizedSpec);
        if (canonicalRelative == null || IsNavigationOnlySourceExtension(Path.GetExtension(canonicalRelative))) return null;
        if (IsTypeScriptExtensionlessImport(spec, sourceExtension))
        {
            // Without a project resolver, do not invent module precedence or
            // turn an unrelated indexed source language into a JS dependency.
            var modules = TypeScriptExtensionlessCandidates(canonicalRelative, spec)
                .Where(allPaths.Contains).Take(2).ToArray();
            return modules.Length == 1 ? modules[0] : null;
        }

        var candidates = new List<string> { canonicalRelative };
        if (string.IsNullOrEmpty(Path.GetExtension(canonicalRelative)))
        {
            if (!string.IsNullOrEmpty(sourceExtension)) candidates.Add(canonicalRelative + sourceExtension);
            foreach (string ext in IndexableExtensions) candidates.Add(canonicalRelative + ext);
            foreach (string ext in IndexableExtensions) candidates.Add(canonicalRelative.TrimEnd('/') + "/index" + ext);
        }
        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            if (allPaths.Contains(candidate)) return candidate;

        // Preserve the exact emitted file's priority. In source-only snapshots,
        // resolve a single known alias without reading config or running an LSP.
        string? typedTarget = null;
        foreach (string aliasExtension in TypeScriptAliasExtensions(spec, sourceExtension))
        {
            string candidate = Path.ChangeExtension(canonicalRelative, aliasExtension);
            if (!allPaths.Contains(candidate)) continue;
            if (typedTarget != null) return null;
            typedTarget = candidate;
        }
        if (typedTarget != null) return typedTarget;

        // Quoted C/C++ includes are often repository-root relative rather than source-file relative.
        if (UsesCppImportSyntax(sourceExtension))
        {
            string? rootRelative = NormalizeWithinRoot(root, spec.Replace('\\', '/'));
            if (rootRelative != null && !IsNavigationOnlySourceExtension(Path.GetExtension(rootRelative)) && allPaths.Contains(rootRelative)) return rootRelative;
        }
        return null;
    }

    private static readonly string[] ScriptModuleExtensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs"];

    private static bool IsTypeScriptRelativeModuleSpec(string spec) =>
        (spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
        && !spec.Contains('?') && !spec.Contains('#') && !spec.Contains('\\')
        && Path.GetFileName(spec.TrimEnd('/')) is { Length: > 0 } name && name is not ("." or "..");

    private static bool IsTypeScriptExtensionlessImport(string spec, string sourceExtension) =>
        TypeScriptSyntaxProtocol.SupportsExtension(sourceExtension) && IsTypeScriptRelativeModuleSpec(spec)
        && string.IsNullOrEmpty(Path.GetExtension(spec));

    private static IEnumerable<string> TypeScriptExtensionlessCandidates(string canonical, string spec)
    {
        if (!spec.EndsWith('/'))
            foreach (string extension in ScriptModuleExtensions)
                yield return canonical + extension;
        foreach (string extension in ScriptModuleExtensions)
            yield return canonical.TrimEnd('/') + "/index" + extension;
    }

    private static readonly string[] TsModuleSource = [".mts"];
    private static readonly string[] TsCommonSource = [".cts"];
    private static readonly string[] TsScriptSources = [".ts", ".tsx"];
    private static readonly string[] TsJsxSource = [".tsx"];

    private static string[] TypeScriptAliasExtensions(string spec, string sourceExtension)
    {
        if (!TypeScriptSyntaxProtocol.SupportsExtension(sourceExtension)
            || !(spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
            || spec.Contains('?') || spec.Contains('#')) return Array.Empty<string>();
        return Path.GetExtension(spec).ToLowerInvariant() switch
        {
            ".mjs" => TsModuleSource,
            ".cjs" => TsCommonSource,
            ".js" => TsScriptSources,
            ".jsx" => TsJsxSource,
            _ => Array.Empty<string>()
        };
    }

    private static string? NormalizeWithinRoot(string root, string relative)
    {
        try
        {
            string canonicalRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(canonicalRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            string prefix = canonicalRoot + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetRelativePath(canonicalRoot, full).Replace('\\', '/');
        }
        catch { return null; }
    }

    private static string? RubyRelativeCandidate(string root, string sourceDirectory, string spec)
    {
        // Only local Ruby source evidence. Never infer another language or an
        // index file, load-path target, native extension, escaped literal or an
        // interpolated argument from an ordinary require_relative specifier.
        if (spec.Length == 0 || spec[0] == '/' || spec[^1] == '/'
            || spec.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('/' or '-' or '_' or '.')))
            return null;
        string leaf = Path.GetFileName(spec);
        if (leaf is "." or "..") return null;
        string extension = Path.GetExtension(spec);
        if (extension.Length == 0) spec += ".rb";
        else if (!string.Equals(extension, ".rb", StringComparison.Ordinal)) return null;
        return NormalizeWithinRoot(root, CombineRelative(sourceDirectory, spec));
    }

    private static IReadOnlyList<string> PythonRelativeCandidates(string root, string sourceDirectory, string spec)
    {
        int dots = 0;
        while (dots < spec.Length && spec[dots] == '.') dots++;
        if (dots == 0) return [];

        string directory = sourceDirectory;
        for (int i = 1; i < dots; i++)
        {
            if (directory.Length == 0) return []; // The package ascent would leave the indexed root.
            directory = ParentRelative(directory);
        }

        string remainder = spec[dots..];
        if (remainder.Length == 0)
        {
            string? initializer = NormalizeWithinRoot(root, CombineRelative(directory, "__init__.py"));
            return initializer is null ? [] : [initializer];
        }

        foreach (string segment in remainder.Split('.'))
            if (segment.Length == 0 || !char.IsAsciiLetter(segment[0]) && segment[0] != '_'
                || segment.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '_'))
                return [];

        string stem = CombineRelative(directory, remainder.Replace('.', '/'));
        string? module = NormalizeWithinRoot(root, stem + ".py");
        string? package = NormalizeWithinRoot(root, stem + "/__init__.py");
        return module is null || package is null ? [] : [module, package];
    }

    private static string ParentRelative(string value)
    {
        string normalized = value.Replace('\\', '/').TrimEnd('/');
        int slash = normalized.LastIndexOf('/');
        return slash < 0 ? string.Empty : normalized[..slash];
    }

    private static string CombineRelative(string left, string right)
    {
        string l = left.Replace('\\', '/').Trim('/');
        string r = right.Replace('\\', '/').TrimStart('/');
        return l.Length == 0 ? r : r.Length == 0 ? l : l + "/" + r;
    }

    internal static IReadOnlyList<string> ExtractCallIdentifiers(string[] lines)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Take(30_000))
        {
            MatchCollection matches;
            try { matches = CallIdentifier.Matches(line); }
            catch (RegexMatchTimeoutException) { continue; }
            foreach (Match match in matches)
            {
                string name = match.Groups[1].Value;
                if (name.Length < 3 || ControlFlowCallWords.Contains(name)) continue;
                result.Add(name);
                if (result.Count >= MaximumCallRelationsPerFile * 4) break;
            }
            if (result.Count >= MaximumCallRelationsPerFile * 4) break;
        }
        return result.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly HashSet<string> ControlFlowCallWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "for", "foreach", "while", "switch", "catch", "using", "lock", "nameof", "typeof", "sizeof",
        "return", "new", "match", "when", "with", "assert"
    };

    internal static string? TryResolveCodeFileForTest(string testRelativePath, IEnumerable<string> allRelativePaths)
    {
        string fileName = Path.GetFileNameWithoutExtension(testRelativePath);
        string extension = Path.GetExtension(testRelativePath);
        if (IsCppInlineImplementationExtension(extension)) return null;
        string directory = Path.GetDirectoryName(testRelativePath)?.Replace('\\', '/') ?? string.Empty;
        string? candidateBaseName = null;

        foreach (string suffix in TestSuffixes.OrderByDescending(value => value.Length))
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && fileName.Length > suffix.Length)
            {
                candidateBaseName = fileName[..^suffix.Length];
                break;
            }
            string prefix = suffix.TrimStart('.', '_') + "_";
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && fileName.Length > prefix.Length)
            {
                candidateBaseName = fileName[prefix.Length..];
                break;
            }
        }
        candidateBaseName = candidateBaseName?.TrimEnd('.', '_');
        if (string.IsNullOrWhiteSpace(candidateBaseName)) return null;

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddCandidate(string dir, string name, string ext) =>
            candidates.Add(string.IsNullOrEmpty(dir) ? name + ext : dir + "/" + name + ext);
        AddCandidate(directory, candidateBaseName, extension);
        foreach (string testDirName in new[] { "tests", "test", "__tests__", "Tests" })
        {
            if (!directory.Contains(testDirName, StringComparison.OrdinalIgnoreCase)) continue;
            string mirrored = Regex.Replace(directory, Regex.Escape(testDirName), "src", RegexOptions.IgnoreCase);
            AddCandidate(mirrored, candidateBaseName, extension);
        }

        if (extension is ".c" or ".cc" or ".cpp" or ".cxx" or ".h" or ".hh" or ".hpp" or ".hxx")
        {
            foreach (string ext in new[] { ".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx" })
            {
                AddCandidate(directory, candidateBaseName, ext);
                foreach (string testDirName in new[] { "tests", "test", "Tests" })
                {
                    if (!directory.Contains(testDirName, StringComparison.OrdinalIgnoreCase)) continue;
                    string mirrored = Regex.Replace(directory, Regex.Escape(testDirName), "src", RegexOptions.IgnoreCase);
                    AddCandidate(mirrored, candidateBaseName, ext);
                }
            }
        }
        return allRelativePaths.FirstOrDefault(path => candidates.Contains(path));
    }

    private static readonly TimeSpan SymbolMatchTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex CSharpTypeDeclaration = new(
        @"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|internal|private|protected)\s+)?(?:static\s+|sealed\s+|abstract\s+|partial\s+)*(?:class|interface|struct|record|enum)\s+(\w+)",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly Regex CSharpMemberDeclaration = new(
        @"^\s*(?:public|internal|private|protected)\s+(?:static\s+|sealed\s+|virtual\s+|override\s+|async\s+|readonly\s+)*[\w<>\[\],\.\? ]+?\s(\w+)\s*\([^;{=]*\)\s*(?:=>|\{|$)",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly Regex JavaScriptDeclaration = new(
        @"^\s*(?:export\s+)?(?:default\s+)?(?:declare\s+)?(?:abstract\s+)?(?:async\s+)?(?:function\*?\s+(\w+)|class\s+(\w+)|interface\s+(\w+)|(?:const\s+)?enum\s+(\w+)|type\s+(\w+)\s*(?:<[^=]*>)?\s*=|(?:const|let|var)\s+(\w+)\s*(?::[^=]+)?=\s*(?:async\s+)?(?:function\b|\([^)]*\)\s*(?::[^=]+)?=>|\w+\s*=>)|(?:(?:public|private|protected|static|async|readonly|override|abstract|get|set)\s+)*\*?(\w+)\s*(?:<[^>]*>)?\s*\([^)]*\)\s*(?::\s*[^{;=]+?)?\s*\{)",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly Regex PythonDeclaration = new(
        @"^\s*(?:async\s+)?def\s+(\w+)|^\s*class\s+(\w+)",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly Regex JavaDeclaration = new(
        @"^\s*(?:(?:public|protected|private|static|final|abstract|sealed|non-sealed|synchronized|native|strictfp)\s+)*(?:(?:class|interface|enum|record)\s+(\w+)|(?:<[^>]+>\s*)?[\w<>,.?\[\]]+\s+(\w+)\s*\([^;{}]*\)\s*(?:throws\s+[\w.,\s]+)?(?:\{|$))",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly Regex KotlinDeclaration = new(
        @"^\s*(?:(?:public|private|protected|internal|open|final|abstract|sealed|data|enum|annotation|value|expect|actual|suspend|inline|tailrec|operator|infix|external|override)\s+)*(?:(?:class|interface|object)\s+(\w+)|fun\s+(?:<[^>]+>\s*)?(?:[\w<>,.?]+\.)?(\w+)\s*\()",
        RegexOptions.Compiled, SymbolMatchTimeout);
    // V2 already admits ordinary Kotlin script files. For saved locations,
    // support only bounded named physical top-level declarations; never run
    // Kotlin/Gradle or treat script-local names as JVM qualified imports.
    private const string KotlinScriptParameter = @"[A-Za-z_][A-Za-z0-9_]*[ \t]*:[ \t]*[A-Za-z_][A-Za-z0-9_]*\??";
    private static readonly Regex KotlinScriptDeclaration = new(
        @"^[ \t]*(?:(?:private|internal|public)[ \t]+)?"
        + @"(?:(?<kind>fun)[ \t]+(?<name>[A-Za-z_][A-Za-z0-9_]*)[ \t]*\([ \t]*"
        + "(?:" + KotlinScriptParameter + @"(?:[ \t]*,[ \t]*" + KotlinScriptParameter + @")*)?[ \t]*\)"
        + @"[ \t]*(?::[ \t]*[A-Za-z_][A-Za-z0-9_]*\??[ \t]*)?[={]"
        + @"|(?<kind>class|interface|object)[ \t]+(?<name>[A-Za-z_][A-Za-z0-9_]*)[ \t]*(?:\{|$))",
        RegexOptions.NonBacktracking, SymbolMatchTimeout);
    private static readonly Regex GoDeclaration = new(
        @"^\s*(?:func\s+(?:\([^)]*\)\s*)?(\w+)\s*\(|type\s+(\w+)\s+(?:struct|interface)\b)",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly Regex RubyDeclaration = new(
        @"^\s*(?:(?:class|module)\s+([A-Za-z_]\w*(?:::[A-Za-z_]\w*)*)|def\s+(?:self\.)?([A-Za-z_]\w*[!?=]?))",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly Regex CppTypeDeclaration = new(
        @"^\s*(?:(?:template\s*<[^;{}]+>\s*)?)(?:class|struct|union|enum(?:\s+class)?)\s+([A-Za-z_]\w*)",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly Regex CppFunctionDeclaration = new(
        @"^\s*(?:(?:inline|static|virtual|constexpr|consteval|constinit|extern|friend|explicit)\s+)*(?!if\b|for\b|while\b|switch\b|catch\b)(?:[A-Za-z_]\w*(?:::[A-Za-z_]\w*)*(?:\s*[*&]+)?(?:\s*<[^;{}()]+>)?\s+)+(?:(?:[A-Za-z_]\w*::)*~?([A-Za-z_]\w*)|operator\s*([^\s(]+))\s*\([^;{}]*\)\s*(?:const\s*)?(?:noexcept(?:\([^)]*\))?\s*)?(?:->\s*[^;{]+)?(?:\{|;|$)",
        RegexOptions.Compiled, SymbolMatchTimeout);
    // A deliberately narrow source-location projection for C++ definitions
    // without a return type. No templates, initializer lists, multiline
    // families or preprocessor evaluation are claimed.
    private static readonly Regex CppQualifiedSpecialMember = new(
        @"^[ \t]*(?:inline[ \t]+)?(?:constexpr[ \t]+)?(?<name>(?:[A-Za-z_][A-Za-z0-9_]*::)*"
        + @"(?<owner>[A-Za-z_][A-Za-z0-9_]*)::(?<destructor>~)?(?<member>[A-Za-z_][A-Za-z0-9_]*))"
        + @"[ \t]*\((?<parameters>[A-Za-z0-9_ \t:,*&<>\[\].=]*)\)[ \t]*(?:noexcept[ \t]*)?\{",
        RegexOptions.NonBacktracking, SymbolMatchTimeout);
    // Add a qualified location without replacing the legacy leaf projection.
    // This accepts only a built-in return type and a same-line body opener.
    private static readonly Regex CppQualifiedFunctionDefinition = new(
        @"^[ \t]*(?:inline[ \t]+)?(?:constexpr[ \t]+)?(?:void|bool|char|short|int|long|float|double|wchar_t|char8_t|char16_t|char32_t)"
        + @"[ \t]+(?<name>(?:[A-Za-z_][A-Za-z0-9_]*::)+[A-Za-z_][A-Za-z0-9_]*)"
        + @"[ \t]*\((?<parameters>[ \t]*(?:[A-Za-z_][A-Za-z0-9_ \t:*&\[\]]*(?:,[ \t]*[A-Za-z_][A-Za-z0-9_ \t:*&\[\]]*)*)?)\)[ \t]*(?:const[ \t]*)?(?:noexcept[ \t]*)?\{",
        RegexOptions.NonBacktracking, SymbolMatchTimeout);
    // Keep the semantic name in the graph and the raw spelling in the signature.
    // A malformed raw identifier must not degrade into the prefix "r".
    private const string RustRawNamePrefix = @"(?:r#(?!(?:crate|self|super|Self|_)\b))?";
    private const string RustItemName = RustRawNamePrefix + @"([A-Za-z_]\w*)(?![\w#])";
    private static readonly Regex RustDeclaration = new(
        @"^\s*(?:pub(?:\([^)]*\))?\s+)?(?:(?:async|unsafe|const|extern(?:\s+""[^""]+"")?)\s+)*(?:fn\s+"
        + RustItemName + @"|(?:struct|enum|trait|union|type|mod)\s+" + RustItemName
        + @"|(?:const\s+|static\s+(?:mut\s+)?)" + RustRawNamePrefix + @"([A-Za-z_][A-Za-z0-9_]*)\s*:(?!:))",
        RegexOptions.Compiled, SymbolMatchTimeout);

    // A conservative source-location projection, not macro expansion or resolution.
    // The name and its opening delimiter must both be explicit on one physical line.
    private static readonly Regex RustMacroRulesDeclaration = new(
        @"^\s*macro_rules\s*!\s*(?<raw>r#)?(?<name>[A-Za-z_][A-Za-z0-9_]{0,239})\s*[({\[]",
        RegexOptions.Compiled, SymbolMatchTimeout);
    private static readonly HashSet<string> RustMacroReservedNames = new(StringComparer.Ordinal)
    {
        "_", "as", "break", "const", "continue", "crate", "else", "enum", "extern", "false", "fn", "for", "if",
        "impl", "in", "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return", "self", "Self",
        "static", "struct", "super", "trait", "true", "type", "unsafe", "use", "where", "while", "async",
        "await", "dyn", "abstract", "become", "box", "do", "final", "gen", "macro", "override", "priv",
        "try", "typeof", "unsized", "virtual", "yield"
    };

    internal static List<(string Name, string Signature, int LineNumber)> ExtractSymbols(
        string relativePath, string[] lines, CancellationToken cancellationToken = default,
        JavaScriptDeclarationIndex.FileSyntax? jsSyntax = null, int maxSymbols = int.MaxValue,
        bool includeNavigationBindings = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(relativePath).ToLowerInvariant();
        if (IsCSharpScriptExtension(extension))
            return PaRuX.Intelligence.CSharpDeclarationIndex.TryReadScript(lines, cancellationToken) ?? [];
        if (extension == ".cs" && PaRuX.Intelligence.CSharpDeclarationIndex.TryRead(lines, cancellationToken) is { } parsed)
            return parsed;
        if (JavaScriptDeclarationIndex.SupportsExtension(extension)
            && JavaScriptDeclarationIndex.TryRead(extension, lines, cancellationToken, jsSyntax, includeNavigationBindings ? maxSymbols : 0) is { } jsDeclarations)
            return jsDeclarations;
        var textual = ExtractTextualSymbols(extension, lines, cancellationToken, maxSymbols);
        if (extension == ".go")
        {
            // Do not publish a new grouped location on top of a name the
            // established line projector already sees in an ambiguous file.
            var exact = GoReceiverDeclarationIndex.Read(lines, cancellationToken);
            static bool GroupedType(string signature) =>
                signature.StartsWith(GoReceiverDeclarationIndex.GroupedTypeSignature, StringComparison.Ordinal);
            if (exact.Any(row => GroupedType(row.Signature)))
            {
                var known = new HashSet<string>(textual.Select(row => row.Name), StringComparer.OrdinalIgnoreCase);
                textual.AddRange(exact.Where(row => !GroupedType(row.Signature) || !known.Contains(row.Name)));
            }
            else textual.AddRange(exact);
        }
        return textual;
    }

    private static List<(string Name, string Signature, int LineNumber)> ExtractTextualSymbols(
        string extension, string[] lines, CancellationToken cancellationToken, int maxSymbols = int.MaxValue)
    {
        if (IsPythonDeclarationExtension(extension))
            return ExtractTextualPythonSymbols(lines, cancellationToken);
        if (extension == ".kts")
            return ExtractKotlinScriptLocations(lines, cancellationToken);

        Func<string, Match> matcher = extension switch
        {
            ".cs" => SafeMatchCSharp,
            ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs" or ".mts" or ".cts" => SafeMatchJavaScript,
            ".java" => line => SafeMatch(JavaDeclaration, line),
            ".kt" => line => SafeMatch(KotlinDeclaration, line),
            ".go" => line => SafeMatch(GoDeclaration, line),
            ".rb" => line => SafeMatch(RubyDeclaration, line),
            _ when UsesCppImportSyntax(extension) => SafeMatchCpp,
            ".rs" => line => SafeMatch(RustDeclaration, line),
            _ => _ => Match.Empty
        };

        var results = new List<(string Name, string Signature, int LineNumber)>();
        CppPhysicalCodeLine[]? cppCodeLines = UsesCppImportSyntax(extension) ? ReadCppPhysicalCodeLines(lines, cancellationToken) : null;
        bool rust = extension == ".rs";
        List<(string Name, string Signature, int LineNumber)>? rustMacros = rust
            && ContainsRustMacroHeader(lines, cancellationToken) ? [] : null;
        IEnumerable<(string Text, int LineNumber)> sourceLines = rust
            ? RustDeclarationLines(lines, rustMacros, cancellationToken) : JoinContinuationLines(lines, cancellationToken);
        foreach ((string text, int lineNumber) in sourceLines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A declaration can span physical lines, but it cannot start
            // inside an existing comment, literal or continued directive.
            if (cppCodeLines is not null && !cppCodeLines[lineNumber - 1].StartsInCode) continue;
            Match match = matcher(text);
            if (!match.Success) continue;
            string? name = match.Groups.Cast<Group>().Skip(1).FirstOrDefault(group => group.Success)?.Value;
            if (string.IsNullOrWhiteSpace(name) || (rust && match.Groups[3].Success && name == "_")) continue;
            // Preserve a bounded multi-line signature for a recognized Rust
            // declaration without advancing the independent lexical observation.
            int first = lineNumber - 1;
            string signature = rust ? ReadContinuation(lines, ref first) : text;
            results.Add((name, Truncate(signature.Trim(), 300), lineNumber));
        }
        if (extension != ".c" && cppCodeLines is not null)
            AppendCppQualifiedDefinitions(lines, cppCodeLines, results, maxSymbols, cancellationToken);
        // Preserve the previous declaration order and projection budget.
        if (rustMacros is not null) results.AddRange(rustMacros);
        return results;
    }

    private static List<(string Name, string Signature, int LineNumber)> ExtractKotlinScriptLocations(
        string[] lines, CancellationToken ct)
    {
        var result = new List<(string Name, string Signature, int LineNumber)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lexical = new JvmImportLexicalState(kotlin: true, trackScriptScope: true);
        for (int i = 0; i < lines.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            string line = lines[i];
            bool admitted = lexical.StartsAtScriptTopLevel;
            lexical.Observe(line);
            if (!admitted || line.Length > 4096) continue;
            Match match = SafeMatch(KotlinScriptDeclaration, line);
            if (!match.Success || match.Groups["name"].Length is < 1 or > 240
                || (match.ValueSpan[^1] == '=' && match.Length < line.Length && line[match.Length] is '=' or '>'))
                continue;
            string name = match.Groups["name"].Value;
            if (seen.Add(name)) result.Add((name, match.Groups["kind"].Value + " " + name, i + 1));
            else duplicate.Add(name);
        }
        if (duplicate.Count != 0) result.RemoveAll(row => duplicate.Contains(row.Name));
        return result;
    }

    private readonly record struct CppPhysicalCodeLine(bool StartsInCode, bool IsComplete);

    private static CppPhysicalCodeLine[] ReadCppPhysicalCodeLines(string[] lines, CancellationToken ct)
    {
        var result = new CppPhysicalCodeLine[lines.Length];
        var lexical = new CppIncludeLexicalState();
        for (int i = 0; i < lines.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool complete = lexical.Observe(lines[i], ct, out bool startsInCode);
            result[i] = new(startsInCode, complete);
        }
        return result;
    }

    private static void AppendCppQualifiedDefinitions(string[] lines, CppPhysicalCodeLine[] codeLines,
        List<(string Name, string Signature, int LineNumber)> results, int maxSymbols, CancellationToken cancellationToken)
    {
        List<(string Name, string Signature, int LineNumber)>? functions = null;
        HashSet<string>? unique = null;
        HashSet<string>? ambiguous = null;
        for (int i = 0; i < lines.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string line = lines[i];
            if (!codeLines[i].IsComplete || line.Length > 4096
                || !line.Contains("::", StringComparison.Ordinal))
                continue;
            Match match = SafeMatch(CppQualifiedSpecialMember, line);
            if (match.Success
                && match.Groups["owner"].ValueSpan.SequenceEqual(match.Groups["member"].ValueSpan)
                && (!match.Groups["destructor"].Success || match.Groups["parameters"].ValueSpan.Trim().IsEmpty)
                && FitsQualifiedDefinition(match))
            {
                results.Add(QualifiedDefinition(match, line, i + 1));
                continue;
            }

            Match function = SafeMatch(CppQualifiedFunctionDefinition, line);
            if (function.Success && FitsQualifiedDefinition(function))
            {
                var definition = QualifiedDefinition(function, line, i + 1);
                // The existing saved-name search is case insensitive.
                if ((unique ??= new(StringComparer.OrdinalIgnoreCase)).Add(definition.Name))
                    (functions ??= []).Add(definition);
                else
                    (ambiguous ??= new(StringComparer.OrdinalIgnoreCase)).Add(definition.Name);
            }
        }

        // Preserve the existing order and projection budget for all earlier symbols.
        if (functions is not null && results.Count < maxSymbols)
        {
            foreach (var function in functions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ambiguous?.Contains(function.Name) == true) continue;
                results.Add(function);
                if (results.Count == maxSymbols) break;
            }
        }

        static bool FitsQualifiedDefinition(Match match) =>
            match.Groups["parameters"].Length <= 512
            && match.Groups["name"].Length <= SavedRepoSymbolSearchPolicy.MaximumQueryLength;

        static (string Name, string Signature, int LineNumber) QualifiedDefinition(Match match, string line, int number) =>
            (match.Groups["name"].Value, Truncate(line[..match.Length].Trim(), 300), number);
    }

    private static List<(string Name, string Signature, int LineNumber)> ExtractTextualPythonSymbols(
        string[] lines, CancellationToken cancellationToken)
    {
        // Classify every physical line even when no declaration matches.
        // Prose, string literals, and f-string expressions do not get to
        // supply a symbol or swallow the next declaration in a folded line.
        var lexical = new PythonImportLexicalState();
        var results = new List<(string Name, string Signature, int LineNumber)>();
        for (int i = 0; i < lines.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string line = lines[i];
            bool beginsInCode = lexical.StartsInCode;
            int balance = lexical.Observe(line, cancellationToken, countCodeParentheses: true);
            if (!beginsInCode || SafeMatch(PythonDeclaration, line) is not { Success: true } match)
                continue;
            string name = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(name)) continue;
            int lineNumber = i + 1;
            string signature = line;
            for (int continuation = 0; balance > 0 && i + 1 < lines.Length && continuation < MaximumContinuationLines; continuation++)
            {
                string next = lines[++i];
                balance += lexical.Observe(next, cancellationToken, countCodeParentheses: true);
                signature += " " + next.Trim();
            }

            results.Add((name, Truncate(signature.Trim(), 300), lineNumber));
        }
        return results;
    }

    private static IEnumerable<(string Text, int LineNumber)> RustDeclarationLines(
        string[] lines, List<(string Name, string Signature, int LineNumber)>? macros,
        CancellationToken cancellationToken)
    {
        // Classify each physical line before matching. Parentheses in a doc
        // comment or string must not consume the next real declaration line.
        // Ordinary Rust files retain the existing lexical pass. Tracking token
        // trees is needed only if a line could contain a direct macro header.
        var lexical = new RustLexicalState(trackDelimiters: macros is not null);
        for (int i = 0; i < lines.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string line = lines[i];
            bool startsInCode = lexical.StartsInCode;
            if (macros is not null && lexical.StartsAtTopLevel && HasRustMacroPrefix(line)
                && SafeMatch(RustMacroRulesDeclaration, line) is { Success: true } match)
            {
                string name = match.Groups["name"].Value;
                bool allowed = match.Groups["raw"].Success
                    ? name is not ("_" or "crate" or "self" or "Self" or "super")
                    : !RustMacroReservedNames.Contains(name);
                if (allowed)
                    macros.Add((name, Truncate(line.Trim(), 300), i + 1));
            }
            lexical.Observe(line, cancellationToken);
            if (startsInCode) yield return (line, i + 1);
        }
    }

    private static bool ContainsRustMacroHeader(string[] lines, CancellationToken cancellationToken)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            if ((i & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (HasRustMacroPrefix(lines[i])) return true;
        }
        return false;
    }

    private static bool HasRustMacroPrefix(string line) =>
        line.AsSpan().TrimStart().StartsWith("macro_rules", StringComparison.Ordinal);

    private static Match SafeMatchCSharp(string line)
    {
        Match typeMatch = SafeMatch(CSharpTypeDeclaration, line);
        return typeMatch.Success ? typeMatch : SafeMatch(CSharpMemberDeclaration, line);
    }

    private static readonly HashSet<string> JavaScriptNonSymbolWords = new(StringComparer.Ordinal)
    {
        "if", "for", "while", "switch", "catch", "with", "function", "return", "super", "do", "else", "constructor"
    };

    private static Match SafeMatchJavaScript(string line)
    {
        Match match = SafeMatch(JavaScriptDeclaration, line);
        if (!match.Success) return match;
        string? name = match.Groups.Cast<Group>().Skip(1).FirstOrDefault(group => group.Success)?.Value;
        return name != null && JavaScriptNonSymbolWords.Contains(name) ? Match.Empty : match;
    }

    private static Match SafeMatchCpp(string line)
    {
        Match typeMatch = SafeMatch(CppTypeDeclaration, line);
        return typeMatch.Success ? typeMatch : SafeMatch(CppFunctionDeclaration, line);
    }

    private static Match SafeMatch(Regex regex, string text)
    {
        try { return regex.Match(text); }
        catch (RegexMatchTimeoutException) { return Match.Empty; }
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "…";

    private static List<(string Text, int LineNumber)> JoinContinuationLines(string[] lines, CancellationToken cancellationToken)
    {
        var merged = new List<(string, int)>();
        int i = 0;
        while (i < lines.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int lineNumber = i + 1;
            merged.Add((ReadContinuation(lines, ref i), lineNumber));
            i++;
        }
        return merged;
    }

    private const int MaximumContinuationLines = 8;
    private static string ReadContinuation(string[] lines, ref int i)
    {
        string text = lines[i];
        int balance = CountChar(text, '(') - CountChar(text, ')');
        int continuations = 0;
        while (balance > 0 && i + 1 < lines.Length && continuations < MaximumContinuationLines)
        {
            i++;
            text += " " + lines[i].Trim();
            balance += CountChar(lines[i], '(') - CountChar(lines[i], ')');
            continuations++;
        }
        return text;
    }

    private static int CountChar(string text, char value)
    {
        int count = 0;
        foreach (char character in text) if (character == value) count++;
        return count;
    }

    public RepoContextPack SearchContext(string repoRoot, string goalText, int maxFiles = 8, int maxSymbols = 15)
    {
        if (string.IsNullOrWhiteSpace(goalText))
            return new RepoContextPack { RelevantFiles = new List<string>(), RelevantSymbols = new List<string>() };

        maxFiles = Math.Clamp(maxFiles, 1, 100);
        maxSymbols = Math.Clamp(maxSymbols, 1, 200);
        string prefix = RepoScope(repoRoot);
        MarkUsed(repoRoot);
        HashSet<string> goalTokens = Tokenize(goalText);
        float[]? goalEmbedding = _embeddings?.TryEmbed(goalText);
        if (goalTokens.Count == 0 && goalEmbedding is null)
            return new RepoContextPack { RelevantFiles = new List<string>(), RelevantSymbols = new List<string>() };

        int LexicalHits(string name) => CountLexicalMatches(name, goalTokens);
        List<string> files = goalTokens.Count == 0 ? [] : _graph.ListRepoSearchRows(EntityTypeFile, prefix, LexicalHits)
            .Select(item => (Path: item.Name, Score: item.LexicalHits.GetValueOrDefault() + HistoryBoost(item.MetadataJson)))
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Take(maxFiles)
            .Select(item => item.Path)
            .ToList();

        var selectedSymbols = _graph.ListRepoSearchRows(EntityTypeSymbol, prefix,
                goalEmbedding is null ? LexicalHits : null)
            .Select(entity => (Entity: entity, Score: ScoreSymbol(entity, goalTokens, goalEmbedding)))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Entity.Name, StringComparer.OrdinalIgnoreCase)
            // SQLite iteration order and ids differ between incremental and full indexing.
            .ThenBy(item => item.Entity.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Entity.Source, StringComparer.Ordinal)
            .ThenBy(item => item.Entity.MetadataJson, StringComparer.Ordinal)
            .Take(maxSymbols)
            .Select(item => item.Entity);
        var symbols = new List<string>(maxSymbols);
        var locations = new List<RepoSymbolLocation>();
        foreach (ContextGraphStore.RepoSearchRow symbol in selectedSymbols)
        {
            var (path, signature, line) = ReadSymbolMetadata(symbol.MetadataJson);
            if (path != null && line is int number
                && symbol.Source.StartsWith(prefix, StringComparison.Ordinal)
                && symbol.Source.AsSpan(prefix.Length).SequenceEqual(path.AsSpan())
                && IsSafeIndexedLocation(path))
                locations.Add(new RepoSymbolLocation(symbols.Count, path, number));
            symbols.Add(string.IsNullOrEmpty(path) ? symbol.Name : path + ": " + (signature ?? symbol.Name));
        }

        return new RepoContextPack { RelevantFiles = files, RelevantSymbols = symbols, SymbolLocations = locations };
    }

    private double ScoreSymbol(ContextGraphStore.RepoSearchRow entity, HashSet<string> goalTokens, float[]? goalEmbedding)
    {
        double keywordScore = entity.LexicalHits ?? CountLexicalMatches(entity.Name, goalTokens);
        double relevance = keywordScore;
        if (goalEmbedding != null && entity.MetadataJson != null)
        {
            float[]? symbolEmbedding = ExtractEmbeddingFromMetadata(entity.MetadataJson);
            if (symbolEmbedding != null)
            {
                float similarity = EmbeddingService.CosineSimilarity(goalEmbedding, symbolEmbedding);
                if (similarity >= EmbeddingService.RelevanceThreshold)
                    relevance = similarity + keywordScore * 0.1;
            }
        }
        return relevance <= 0 ? 0 : relevance + HistoryBoost(entity.MetadataJson);
    }

    private static double HistoryBoost(string? metadataJson)
    {
        (int commits, long lastUnix) = ParseHistory(metadataJson);
        if (commits <= 0 || lastUnix <= 0) return 0;
        double frequency = Math.Min(Math.Log2(commits + 1) * 0.12, 0.60);
        double ageDays = Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - lastUnix) / 86_400d);
        double recency = Math.Exp(-ageDays / 90d) * 0.45;
        return frequency + recency;
    }

    private static (int CommitCount, long LastCommitUnix) ParseHistory(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return (0, 0);
        try
        {
            using JsonDocument document = JsonDocument.Parse(metadataJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (0, 0);
            int commits = root.TryGetProperty("gitCommitCount", out JsonElement count)
                && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out int c) ? c : 0;
            long last = root.TryGetProperty("gitLastCommitUnix", out JsonElement timestamp)
                && timestamp.ValueKind == JsonValueKind.Number && timestamp.TryGetInt64(out long t) ? t : 0;
            return (Math.Max(0, commits), Math.Max(0, last));
        }
        catch (JsonException) { return (0, 0); }
    }

    private static bool IsSafeIndexedLocation(string path)
    {
        if (path.Length == 0 || path.Contains('\\') || path.Contains(':')
            || path.Split('/').Any(part => part.Length == 0 || part is "." or ".."))
            return false;

        ReadOnlySpan<char> remaining = path;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out Rune rune, out int consumed) != System.Buffers.OperationStatus.Done
                || Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control
                    or System.Globalization.UnicodeCategory.Format)
                return false;
            remaining = remaining[consumed..];
        }
        return true;
    }

    private static (string? RelativePath, string? Signature) ParsePathAndSignature(string? metadataJson)
    {
        var (path, signature, _) = ReadSymbolMetadata(metadataJson, includeLocation: false);
        return (path, signature);
    }

    private static (string? RelativePath, string? Signature, int? LineNumber) ReadSymbolMetadata(
        string? metadataJson, bool includeLocation = true)
    {
        if (string.IsNullOrEmpty(metadataJson)) return (null, null, null);
        try
        {
            using JsonDocument document = JsonDocument.Parse(metadataJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null, null);
            string? path = root.TryGetProperty("relativePath", out JsonElement p)
                && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            string? signature = root.TryGetProperty("signature", out JsonElement s)
                && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (!includeLocation) return (path, signature, null);
            int? line = null;
            bool ambiguous = false;
            // Do not elevate ambiguous legacy metadata to a structured location.
            int pathFields = 0, lineFields = 0;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.NameEquals("relativePath")) ambiguous |= ++pathFields > 1;
                if (!property.NameEquals("line")) continue;
                ambiguous |= ++lineFields > 1;
                if (property.Value.ValueKind == JsonValueKind.Number &&
                    property.Value.TryGetInt32(out int value) && value > 0 && value <= MaximumIndexedFileBytes) line = value;
            }
            return (path, signature, ambiguous ? null : line);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return (null, null, null); }
    }

    private static float[]? ExtractEmbeddingFromMetadata(string metadataJson)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(metadataJson);
            if (!document.RootElement.TryGetProperty("embeddingBase64", out JsonElement element)) return null;
            string? base64 = element.GetString();
            return base64 == null ? null : EmbeddingService.FromBytes(Convert.FromBase64String(base64));
        }
        catch { return null; }
    }

    private static string? EncodeBase64OrNull(float[]? embedding) =>
        embedding == null ? null : Convert.ToBase64String(EmbeddingService.ToBytes(embedding));
    private static string JsonQuote(string value) => JsonSerializer.Serialize(value);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "with", "is", "are", "this", "that", "it"
    };

    internal static HashSet<string> Tokenize(string text)
    {
        var words = new List<string>();
        foreach (string raw in Regex.Split(text, @"[^A-Za-z0-9]+"))
        {
            if (raw.Length == 0) continue;
            words.AddRange(SplitCamelCase(raw));
        }
        var result = words.Select(word => word.ToLowerInvariant())
            .Where(word => word.Length > 1 && !StopWords.Contains(word))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int start = 0;
        while (NextNonAsciiWord(text, ref start) is { Length: > 0 } word)
            result.Add(word.ToString());
        return result;
    }

    // Add complete Unicode words alongside the legacy ASCII fragments. ASCII
    // queries keep their established matching/ranking, while a non-Latin
    // identifier can be found with no embeddings or active language server.
    private static ReadOnlySpan<char> NextNonAsciiWord(ReadOnlySpan<char> text, ref int at)
    {
        int start = at;
        bool inWord = false, nonAscii = false;
        while (at < text.Length)
        {
            int before = at;
            char ch = text[at];
            bool letterOrDigit;
            bool mark = false;
            if (ch <= '\x7f')
            {
                at++;
                letterOrDigit = ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9';
            }
            else
            {
                bool valid = Rune.DecodeFromUtf16(text[at..], out Rune rune, out int consumed)
                    == System.Buffers.OperationStatus.Done;
                at += valid ? consumed : 1;
                letterOrDigit = valid && Rune.IsLetterOrDigit(rune);
                mark = valid && Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.NonSpacingMark
                    or System.Globalization.UnicodeCategory.SpacingCombiningMark
                    or System.Globalization.UnicodeCategory.EnclosingMark;
            }
            if (letterOrDigit || (inWord && mark))
            {
                if (!inWord) start = before;
                inWord = true;
                nonAscii |= ch > '\x7f';
            }
            else
            {
                if (inWord && nonAscii) return text[start..before];
                inWord = nonAscii = false;
            }
        }
        return inWord && nonAscii ? text[start..at] : default;
    }

    private static IEnumerable<string> SplitCamelCase(string word)
    {
        var builder = new StringBuilder();
        var parts = new List<string>();
        foreach (char character in word)
        {
            if (builder.Length > 0 && char.IsUpper(character) && !char.IsUpper(builder[^1]))
            {
                parts.Add(builder.ToString());
                builder.Clear();
            }
            builder.Append(character);
        }
        if (builder.Length > 0) parts.Add(builder.ToString());
        parts.Add(word);
        return parts;
    }

    /// <summary>Same words, ASCII camel-case components, and distinct overlap as Tokenize,
    /// without building token strings/sets for every indexed candidate on every query.</summary>
    internal static int CountLexicalMatches(string text, HashSet<string> goalTokens)
    {
        if (goalTokens.Count == 0) return 0;
        var lookup = goalTokens.GetAlternateLookup<ReadOnlySpan<char>>();
        string? first = null;
        string? second = null;
        string? third = null;
        HashSet<string>? additional = null;
        ReadOnlySpan<char> content = text.AsSpan();
        int at = 0;
        bool nonAscii = false;
        while (at < content.Length)
        {
            while (at < content.Length && !IsAsciiWord(content[at]))
            {
                nonAscii |= content[at] > '\x7f';
                at++;
            }
            if (at == content.Length) break;
            int wordStart = at;
            int partStart = at++;
            while (at < content.Length && IsAsciiWord(content[at]))
            {
                if (IsAsciiUpper(content[at]) && !IsAsciiUpper(content[at - 1]))
                {
                    Record(content[partStart..at]);
                    partStart = at;
                }
                at++;
            }
            Record(content[wordStart..at]);
            if (partStart != wordStart) Record(content[partStart..at]);
        }
        if (nonAscii)
        {
            at = 0;
            while (NextNonAsciiWord(content, ref at) is { Length: > 0 } word)
                Record(word, unicodeWord: true);
        }
        return (first is null ? 0 : second is null ? 1 : third is null ? 2 : 3) + (additional?.Count ?? 0);

        void Record(ReadOnlySpan<char> candidate, bool unicodeWord = false)
        {
            if ((!unicodeWord && candidate.Length < 2) || !lookup.TryGetValue(candidate, out string? key)) return;
            if (first is null) { first = key; return; }
            // The alternate lookup returns the canonical value already in the goal set.
            if (string.Equals(first, key, StringComparison.Ordinal)) return;
            // Keep the common few distinct hits without a set; only a fourth
            // distinct match needs a set. No candidate string is copied.
            if (second is null) { second = key; return; }
            if (string.Equals(second, key, StringComparison.Ordinal)) return;
            if (third is null) { third = key; return; }
            if (string.Equals(third, key, StringComparison.Ordinal)) return;
            (additional ??= new HashSet<string>(StringComparer.Ordinal)).Add(key);
        }

        static bool IsAsciiUpper(char value) => value is >= 'A' and <= 'Z';
        static bool IsAsciiWord(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9';
    }

    private Dictionary<string, FileHistoryEvidence> ProbeGitHistory(string root)
    {
        Interlocked.Increment(ref _gitHistoryProbeCountForTest);
        var result = new Dictionary<string, FileHistoryEvidence>(StringComparer.OrdinalIgnoreCase);
        if (!PaRuX.Contracts.AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _)) return result;
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in new[]
                     {
                         "log", "-n", MaximumGitCommitsToInspect.ToString(), "--format=@@PARUX:%ct",
                         "--name-only", "--no-renames", "--", "."
                     }) start.ArgumentList.Add(argument);

            using var process = new Process { StartInfo = start };
            process.Start();
            Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)GitProbeTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return result;
            }
            string output = outputTask.GetAwaiter().GetResult();
            _ = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0) return result;

            long currentTimestamp = 0;
            var seenInCommit = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawLine in output.Replace("\r\n", "\n").Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("@@PARUX:", StringComparison.Ordinal))
                {
                    _ = long.TryParse(line[8..], out currentTimestamp);
                    seenInCommit.Clear();
                    continue;
                }
                if (line.Length == 0 || currentTimestamp <= 0) continue;
                string path = line.Replace('\\', '/');
                if (!seenInCommit.Add(path) || !IsIndexableSourceExtension(Path.GetExtension(path))) continue;
                if (result.TryGetValue(path, out FileHistoryEvidence? old))
                    result[path] = new FileHistoryEvidence(old.CommitCount + 1, Math.Max(old.LastCommitUnix, currentTimestamp));
                else
                    result[path] = new FileHistoryEvidence(1, currentTimestamp);
            }
        }
        catch { }
        return result;
    }

    private static IEnumerable<string> EnumerateIndexableFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string directory = stack.Pop();
            foreach (string subdirectory in Directory.EnumerateDirectories(directory))
            {
                if (ExcludedDirectoryNames.Contains(Path.GetFileName(subdirectory))) continue;
                stack.Push(subdirectory);
            }

            foreach (string file in Directory.EnumerateFiles(directory))
                if (IsIndexableSourceExtension(Path.GetExtension(file))) yield return file;
        }
    }
}
