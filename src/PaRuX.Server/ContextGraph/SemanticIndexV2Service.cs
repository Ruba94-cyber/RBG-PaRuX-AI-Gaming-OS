using System.Buffers;
using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

/// <summary>
/// Persistent incremental coordinator over RepoIndexService's existing lexical + local-embedding
/// retrieval. V2 owns durable repository registration and file fingerprints. Normal add/update/
/// remove/rename syncs are applied as one explicit delta batch; only first sync or ForceFull clears
/// the repository graph. Project/config files are indexed as file evidence even when the heuristic
/// symbol extractor has no language-specific parser for them.
/// </summary>
public sealed partial class SemanticIndexV2Service
{
    private static readonly object Gate = new();
    // Endpoint requests construct separate services. Pin an in-process ownership entry only while
    // an operation still has an outstanding snapshot or mutation for this database and alias.
    // Lock order for both is scope then Gate; snapshot pinning never waits for a scope.
    private static readonly Dictionary<(string Database, string Alias), PublicationScope> PublicationScopes = new();
    private static readonly HashSet<string> IndexableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".py", ".java", ".kt", ".go", ".rb",
        ".c", ".h", ".cc", ".cpp", ".cxx", ".hh", ".hpp", ".hxx", ".rs",
        ".qml", ".xaml", ".cmake",
        ".json", ".jsonc", ".yaml", ".yml", ".toml", ".ini", ".config",
        ".props", ".targets", ".csproj", ".fsproj", ".vbproj", ".vcxproj",
        ".gradle", ".kts", ".mk",
        ".pro", ".pri", ".qrc", ".qbs", ".ui", ".sln", ".slnx", ".cfg"
    };
    private static readonly HashSet<string> IndexableFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CMakeLists.txt", "Makefile", "Dockerfile", ".editorconfig",
        "pom.xml", "meson.build", "BUILD", "BUILD.bazel", "WORKSPACE", "Gemfile", "go.mod",
        "requirements.txt", "Pipfile", "Justfile"
    };
    // Generated lockfiles are large, churn on every dependency change and carry no navigable symbols.
    private static readonly HashSet<string> ExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "pnpm-lock.yaml", "npm-shrinkwrap.json"
    };
    /// <summary>Files above this size are skipped (data dumps, bundles): bounded read cost per sync.</summary>
    internal const long MaximumIndexedFileBytes = RepoIndexService.MaximumIndexedFileBytes;

    /// <summary>
    /// Cost-based fallback: when more than this fraction of the indexed files must be re-projected, the
    /// sync is executed as a full rebuild (one clean pass, no per-file replacement or edge diff against
    /// stale rows). 0.40 is a conservative heuristic, not a measured crossover: on the synthetic 50k matrix
    /// the per-changed-file cost equals the per-file full-rebuild cost, so no crossover exists below 100%,
    /// while the real-history runs (ripgrep/fmt/requests/TaoQuick, 30-70% of 60-270 files changed) were
    /// 1.3-6x slower incrementally than a full rebuild. Only repositories with at least
    /// <see cref="FullRebuildMinimumFiles"/> files are subject to it so small repositories stay incremental.
    /// Settable for tests/benchmarks.
    /// </summary>
    internal double FullRebuildChangeRatio { get; set; } = 0.40;
    internal const int FullRebuildMinimumFiles = 200;
    // Increment independently whenever a language's declarations can change without a source-byte change.
    private const int CSharpProjectionEpoch = 39;
    private const int GoProjectionEpoch = 13;
    private const int JvmQualifiedProjectionEpoch = JvmQualifiedDeclarationIndex.Version;
    private const int JavaScriptProjectionEpoch = 12;
    private const int JavaScriptTopologyEpoch = 6;
    private const int OwnedJavaScriptTopologyEpoch = 1;
    // Bump when the pinned optional compiler or its declaration projection changes.
    private const int TypeScriptProjectionEpoch = 3;
    private const int TypeScriptTopologyEpoch = 1;
    private const int PythonTopologyEpoch = 3;
    private const int JvmImportTopologyEpoch = 8;
    private const int RustModuleTopologyEpoch = 2;
    private const int RustDeclarationProjectionEpoch = 3;
    private const int CppIncludeTopologyEpoch = 1;
    private const int RubyImportTopologyEpoch = 2;
    private const int PythonProjectionEpoch = 2;
    private const string CSharpProjectionTable = "semantic_csharp_projection";
    private const string GoProjectionTable = "semantic_go_projection";
    private const string JvmQualifiedProjectionTable = "semantic_jvm_qualified_projection";
    private const string JavaScriptProjectionTable = "semantic_javascript_projection";
    private const string JavaScriptTopologyTable = "semantic_javascript_topology";
    private const string OwnedJavaScriptTopologyTable = "semantic_owned_javascript_topology";
    private const string TypeScriptProjectionTable = "semantic_typescript_projection";
    private const string TypeScriptTopologyTable = "semantic_typescript_topology";
    private const string PythonTopologyTable = "semantic_python_topology";
    private const string JvmImportTopologyTable = "semantic_jvm_import_topology";
    private const string RustModuleTopologyTable = "semantic_rust_module_topology";
    private const string RustDeclarationProjectionTable = "semantic_rust_declaration_projection";
    private const string CppIncludeTopologyTable = "semantic_cpp_include_topology";
    private const string RubyImportTopologyTable = "semantic_ruby_import_topology";
    private const string PythonProjectionTable = "semantic_python_projection";
    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".parux-agents", ".vs", "packages", "dist", "build"
    };

    private readonly RepoIndexService _index;
    private readonly EmbeddingService? _embeddings;
    private readonly string _databaseDirectory;
    internal Func<CancellationToken, ITypeScriptDeclarationSource?>? TypeScriptSourceForTests { get; set; }
    internal Func<CancellationToken, IPythonDeclarationSource?>? PythonSourceForTests { get; set; }
    internal Action? BeforeFingerprintOpenForTests { get; set; }
    internal Action? AfterFingerprintChunkForTests { get; set; }
    private bool MayHavePython => PythonSourceForTests != null || PythonSyntaxPack.AppPackMayBePresent;
    private bool MayHaveTypeScript => TypeScriptSourceForTests != null || TypeScriptSyntaxPack.AppPackMayBePresent;
    private bool _initialized;
    private string DatabasePath => Path.Combine(_databaseDirectory, "semantic-index-v2.db");

    public SemanticIndexV2Service(RepoIndexService index, EmbeddingService? embeddings = null)
        : this(ServerState.StateDirectory, index, embeddings) { }

    public SemanticIndexV2Service(string databaseDirectory, RepoIndexService index, EmbeddingService? embeddings = null)
    {
        if (string.IsNullOrWhiteSpace(databaseDirectory))
            throw new ArgumentException("databaseDirectory is required.", nameof(databaseDirectory));
        _databaseDirectory = Path.GetFullPath(databaseDirectory);
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _embeddings = embeddings;
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(_databaseDirectory);
        var connection = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(
            DatabasePath, SqliteOpenMode.ReadWriteCreate, SqliteCacheMode.Shared));
        connection.Open();
        EnsureSchema(connection);
        return connection;
    }

    private void EnsureSchema(SqliteConnection connection)
    {
        lock (Gate)
        {
            if (_initialized && SqliteSchemaGuard.HasAllTables(connection, "semantic_repositories", "semantic_files",
                "semantic_pending", CSharpProjectionTable, GoProjectionTable, JvmQualifiedProjectionTable, JavaScriptProjectionTable, JavaScriptTopologyTable, OwnedJavaScriptTopologyTable,
                TypeScriptProjectionTable, TypeScriptTopologyTable, PythonTopologyTable, PythonProjectionTable, JvmImportTopologyTable, RustModuleTopologyTable, RustDeclarationProjectionTable, CppIncludeTopologyTable, RubyImportTopologyTable)) return;
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"
PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS semantic_repositories (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    registered_utc TEXT NOT NULL,
    last_synced_utc TEXT
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_semantic_repositories_root ON semantic_repositories(repository_root);
CREATE TABLE IF NOT EXISTS semantic_files (
    alias TEXT NOT NULL COLLATE NOCASE,
    relative_path TEXT NOT NULL,
    length_bytes INTEGER NOT NULL,
    last_write_ticks INTEGER NOT NULL,
    sha256 TEXT NOT NULL,
    PRIMARY KEY(alias, relative_path)
);
CREATE INDEX IF NOT EXISTS ix_semantic_files_alias ON semantic_files(alias);
CREATE TABLE IF NOT EXISTS semantic_csharp_projection (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_go_projection (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_javascript_projection (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_javascript_topology (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_owned_javascript_topology (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_typescript_projection (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_typescript_topology (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_python_projection (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_python_topology (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_jvm_qualified_projection (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_jvm_import_topology (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_rust_module_topology (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_rust_declaration_projection (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_cpp_include_topology (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_ruby_import_topology (
    alias TEXT PRIMARY KEY COLLATE NOCASE,
    repository_root TEXT NOT NULL,
    synced_utc TEXT NOT NULL,
    epoch INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS semantic_pending (
    alias TEXT NOT NULL COLLATE NOCASE,
    relative_path TEXT NOT NULL,
    PRIMARY KEY(alias, relative_path)
);";
            command.ExecuteNonQuery();
            _initialized = true;
        }
    }

    private sealed class PublicationScope
    {
        internal int References;
        internal long Revision;
    }

    private sealed class ScopeLease((string Database, string Alias) key, PublicationScope scope) : IDisposable
    {
        internal PublicationScope Scope { get; } = scope;

        public void Dispose()
        {
            lock (Gate)
                if (--Scope.References == 0)
                    PublicationScopes.Remove(key);
        }
    }

    private ScopeLease RetainScope(string alias)
    {
        string database = Path.GetFullPath(DatabasePath);
        var key = (OperatingSystem.IsWindows() ? database.ToUpperInvariant() : database, alias.ToUpperInvariant());
        lock (Gate)
        {
            if (!PublicationScopes.TryGetValue(key, out PublicationScope? scope))
                PublicationScopes.Add(key, scope = new PublicationScope());
            scope.References++;
            return new ScopeLease(key, scope);
        }
    }

    private sealed record SyncSnapshot(SemanticRepositoryRegistrationDto Repository, ScopeLease Lease, long Revision)
    {
        internal void RequireCurrent()
        {
            if (Lease.Scope.Revision != Revision)
                throw new SyncSupersededException();
        }
    }

    internal sealed class SyncSupersededException()
        : IOException("The semantic repository changed during sync. Start a new sync.");

    internal Action? BeforePublishForTests { get; init; }
    internal Action<int>? ManifestUpsertRowsForTests { get; set; }

    public SemanticRepositoryRegistrationDto Register(RegisterSemanticRepositoryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string alias = NormalizeAlias(request.Alias);
        string root = NormalizeRoot(request.RepositoryRoot);
        using ScopeLease lease = RetainScope(alias);
        lock (lease.Scope)
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            SemanticRepositoryRegistrationDto? existing = GetInternal(connection, alias);
            if (existing != null && HasDurableFreshIntent(connection, existing.Alias, existing.RepositoryRoot))
            {
                // Preserve the exact registration and epoch, even if a restore removed
                // its graph receipt. An exact repeat does not perform an upsert.
                if (string.Equals(existing.RepositoryRoot, root, StringComparison.Ordinal)) return existing;
                throw new FreshIntentOwnsRegistrationException();
            }

            SemanticRepositoryRegistrationDto? duplicatePath = ListInternal(connection)
                .FirstOrDefault(x => !string.Equals(x.Alias, alias, StringComparison.OrdinalIgnoreCase)
                    && PathEquals(x.RepositoryRoot, root));
            if (duplicatePath != null)
                throw new InvalidDataException("Repository root is already registered as alias '" + duplicatePath.Alias + "'.");

            bool changedRoot = existing != null && !PathEquals(existing.RepositoryRoot, root);
            if (existing == null || !string.Equals(existing.RepositoryRoot, root, StringComparison.Ordinal))
                lease.Scope.Revision++;
            if (existing != null && changedRoot)
            {
                _index.RemoveRepositoryIndex(existing.RepositoryRoot);
                using SqliteCommand clear = connection.CreateCommand();
                clear.CommandText = "DELETE FROM semantic_files WHERE alias=$alias; DELETE FROM semantic_pending WHERE alias=$alias; DELETE FROM semantic_csharp_projection WHERE alias=$alias; DELETE FROM semantic_go_projection WHERE alias=$alias; DELETE FROM semantic_javascript_projection WHERE alias=$alias; DELETE FROM semantic_javascript_topology WHERE alias=$alias; DELETE FROM semantic_owned_javascript_topology WHERE alias=$alias; DELETE FROM semantic_typescript_projection WHERE alias=$alias; DELETE FROM semantic_python_topology WHERE alias=$alias; DELETE FROM semantic_python_projection WHERE alias=$alias; DELETE FROM semantic_ruby_import_topology WHERE alias=$alias;";
                clear.Parameters.AddWithValue("$alias", alias);
                clear.ExecuteNonQuery();
            }

            DateTime registered = existing?.RegisteredUtc ?? DateTime.UtcNow;
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"INSERT INTO semantic_repositories(alias,repository_root,registered_utc,last_synced_utc)
VALUES($alias,$root,$registered,NULL)
ON CONFLICT(alias) DO UPDATE SET
 repository_root=excluded.repository_root,
 last_synced_utc=CASE WHEN semantic_repositories.repository_root=excluded.repository_root
                      THEN semantic_repositories.last_synced_utc ELSE NULL END;";
            command.Parameters.AddWithValue("$alias", alias);
            command.Parameters.AddWithValue("$root", root);
            command.Parameters.AddWithValue("$registered", registered.ToString("O"));
            command.ExecuteNonQuery();
            return GetInternal(connection, alias)!;
        }
    }

    public bool Unregister(string alias, bool removeIndex = true)
    {
        string normalized = NormalizeAlias(alias);
        using ScopeLease lease = RetainScope(normalized);
        lock (lease.Scope)
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            SemanticRepositoryRegistrationDto? existing = GetInternal(connection, normalized);
            if (existing == null) return false;
            if (HasDurableFreshIntent(connection, existing.Alias, existing.RepositoryRoot))
                throw new FreshIntentOwnsRegistrationException();
            lease.Scope.Revision++;
            if (removeIndex) _index.RemoveRepositoryIndex(existing.RepositoryRoot);
            using SqliteTransaction transaction = connection.BeginTransaction();
            using (SqliteCommand files = connection.CreateCommand())
            {
                files.Transaction = transaction;
                files.CommandText = "DELETE FROM semantic_files WHERE alias=$alias; DELETE FROM semantic_pending WHERE alias=$alias; DELETE FROM semantic_csharp_projection WHERE alias=$alias; DELETE FROM semantic_go_projection WHERE alias=$alias; DELETE FROM semantic_javascript_projection WHERE alias=$alias; DELETE FROM semantic_javascript_topology WHERE alias=$alias; DELETE FROM semantic_owned_javascript_topology WHERE alias=$alias; DELETE FROM semantic_typescript_projection WHERE alias=$alias; DELETE FROM semantic_python_topology WHERE alias=$alias; DELETE FROM semantic_python_projection WHERE alias=$alias; DELETE FROM semantic_ruby_import_topology WHERE alias=$alias;";
                files.Parameters.AddWithValue("$alias", normalized);
                files.ExecuteNonQuery();
            }
            using (SqliteCommand repo = connection.CreateCommand())
            {
                repo.Transaction = transaction;
                repo.CommandText = "DELETE FROM semantic_repositories WHERE alias=$alias;";
                repo.Parameters.AddWithValue("$alias", normalized);
                repo.ExecuteNonQuery();
            }
            transaction.Commit();
            return true;
        }
    }

    public IReadOnlyList<SemanticRepositoryRegistrationDto> ListRepositories()
    {
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            return ListInternal(connection);
        }
    }

    public SemanticIndexSyncResponse Sync(SemanticIndexSyncRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        List<SyncSnapshot> snapshots = new();
        try
        {
            lock (Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using SqliteConnection connection = Open();
                foreach (SemanticRepositoryRegistrationDto item in SelectRepositories(ListInternal(connection), request.Aliases))
                {
                    ScopeLease lease = RetainScope(item.Alias);
                    snapshots.Add(new SyncSnapshot(item, lease, lease.Scope.Revision));
                }
            }

            var response = new SemanticIndexSyncResponse();
            foreach (SyncSnapshot snapshot in snapshots)
                response.Repositories.Add(SyncOne(snapshot, request.ForceFull, request.VerifyAllHashes, cancellationToken));
            return response;
        }
        finally
        {
            foreach (SyncSnapshot snapshot in snapshots) snapshot.Lease.Dispose();
        }
    }

    public SemanticIndexSearchResponse Search(SemanticIndexSearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string query = (request.Query ?? string.Empty).Trim();
        if (query.Length is < 1 or > 32_000)
            throw new InvalidDataException("Semantic search query must contain 1-32,000 characters.");

        int maxFiles = Math.Clamp(request.MaxFiles, 1, 100);
        int maxSymbols = Math.Clamp(request.MaxSymbols, 1, 200);
        List<SemanticRepositoryRegistrationDto> repositories = ResolveRepositories(request.Aliases);
        var perRepoFiles = new List<List<string>>();
        var perRepoSymbols = new List<List<(string Text, string Alias, RepoSymbolLocation? Location)>>();
        foreach (SemanticRepositoryRegistrationDto repository in repositories)
        {
            RepoContextPack pack = _index.SearchContext(repository.RepositoryRoot, query, maxFiles, maxSymbols);
            perRepoFiles.Add(pack.RelevantFiles.Select(value => repository.Alias + ":" + value).ToList());
            var locations = pack.SymbolLocations.ToDictionary(location => location.Rank);
            perRepoSymbols.Add(pack.RelevantSymbols.Select((value, rank) =>
                (repository.Alias + ":" + value, repository.Alias, locations.GetValueOrDefault(rank))).ToList());
        }

        // Keep each hint attached to the exact row during merge/deduplication.
        // Old reports and unverified metadata may intentionally have no location.
        var symbols = MergeRoundRobin(perRepoSymbols, maxSymbols, static item => item.Text);
        var symbolLocations = new List<SemanticIndexSymbolLocation>();
        for (int rank = 0; rank < symbols.Count; rank++)
        {
            var item = symbols[rank];
            if (item.Location is { } location)
                symbolLocations.Add(new(rank, item.Alias, location.RelativePath, location.LineNumber));
        }

        return new SemanticIndexSearchResponse
        {
            RepositoriesSearched = repositories.Select(x => x.Alias).ToList(),
            RelevantFiles = MergeRoundRobin(perRepoFiles, maxFiles, static value => value),
            RelevantSymbols = symbols.Select(item => item.Text).ToList(),
            SymbolLocations = symbolLocations,
            EmbeddingCapable = _embeddings?.GetStatus().Loaded == true
        };
    }

    private SemanticRepositorySyncResult SyncOne(
        SyncSnapshot snapshot, bool forceFull, bool verifyAllHashes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SemanticRepositoryRegistrationDto repository = snapshot.Repository;
        string root = NormalizeRoot(repository.RepositoryRoot);
        Dictionary<string, FileFingerprint> previous;
        HashSet<string> pending;
        bool hasCompletedSync, csharpProjectionCurrent, goProjectionCurrent, javaScriptProjectionCurrent, typeScriptProjectionCurrent, jvmQualifiedProjectionCurrent;
        bool rustDeclarationProjectionCurrent;
        bool pythonTopologyCurrent, pythonProjectionCurrent, javaScriptTopologyCurrent, ownedJavaScriptTopologyCurrent, typeScriptTopologyCurrent, jvmImportTopologyCurrent, rustModuleTopologyCurrent, cppIncludeTopologyCurrent, rubyImportTopologyCurrent;
        bool mayHavePython = MayHavePython;
        bool mayHaveTypeScript = MayHaveTypeScript;
        lock (snapshot.Lease.Scope)
        lock (Gate)
        {
            snapshot.RequireCurrent();
            using SqliteConnection connection = Open();
            RefuseLegacySyncForFreshIntent(connection, repository.Alias, root, cancellationToken);
            previous = ReadManifest(connection, repository.Alias, forceFull);
            pending = ReadPending(connection, repository.Alias, forceFull);
            // A snapshot may be captured during an earlier publication. Read its final marker
            // under the scope along with the manifest, not from the earlier DTO.
            using SqliteCommand marker = connection.CreateCommand();
            marker.CommandText = "SELECT last_synced_utc FROM semantic_repositories WHERE alias=$alias;";
            marker.Parameters.AddWithValue("$alias", repository.Alias);
            string? lastSync = marker.ExecuteScalar() as string;
            hasCompletedSync = lastSync is not null;
            csharpProjectionCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                CSharpProjectionTable, CSharpProjectionEpoch);
            goProjectionCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                GoProjectionTable, GoProjectionEpoch);
            jvmQualifiedProjectionCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                JvmQualifiedProjectionTable, JvmQualifiedProjectionEpoch);
            javaScriptProjectionCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                JavaScriptProjectionTable, JavaScriptProjectionEpoch);
            javaScriptTopologyCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                JavaScriptTopologyTable, JavaScriptTopologyEpoch);
            ownedJavaScriptTopologyCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                OwnedJavaScriptTopologyTable, OwnedJavaScriptTopologyEpoch);
            typeScriptTopologyCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                TypeScriptTopologyTable, TypeScriptTopologyEpoch);
            typeScriptProjectionCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                TypeScriptProjectionTable, TypeScriptProjectionEpoch);
            pythonTopologyCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                PythonTopologyTable, PythonTopologyEpoch);
            jvmImportTopologyCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                JvmImportTopologyTable, JvmImportTopologyEpoch);
            rustModuleTopologyCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                RustModuleTopologyTable, RustModuleTopologyEpoch);
            rustDeclarationProjectionCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                RustDeclarationProjectionTable, RustDeclarationProjectionEpoch);
            cppIncludeTopologyCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                CppIncludeTopologyTable, CppIncludeTopologyEpoch);
            rubyImportTopologyCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                RubyImportTopologyTable, RubyImportTopologyEpoch);
            pythonProjectionCurrent = HasCurrentDeclarationProjection(connection, repository.Alias, root, lastSync,
                PythonProjectionTable, PythonProjectionEpoch);
        }

        bool IsTypeScript(string path) => TypeScriptSyntaxProtocol.SupportsExtension(Path.GetExtension(path).ToLowerInvariant());
        bool IsPython(string path) => RepoIndexService.IsPythonDeclarationExtension(Path.GetExtension(path));
        bool NeedsTypeScriptTopologyRefresh(string path) => !typeScriptTopologyCurrent && IsTypeScript(path);
        bool NeedsJvmImportTopologyRefresh(string path) => !jvmImportTopologyCurrent
            && Path.GetExtension(path).ToLowerInvariant() is ".java" or ".kt";
        bool NeedsRustModuleTopologyRefresh(string path) => !rustModuleTopologyCurrent
            && string.Equals(Path.GetExtension(path), ".rs", StringComparison.OrdinalIgnoreCase);
        bool NeedsCppIncludeTopologyRefresh(string path) => !cppIncludeTopologyCurrent
            && RepoIndexService.UsesCppImportSyntax(Path.GetExtension(path).ToLowerInvariant());
        bool NeedsRubyImportTopologyRefresh(string path) => !rubyImportTopologyCurrent
            && string.Equals(Path.GetExtension(path), ".rb", StringComparison.OrdinalIgnoreCase);
        bool NeedsPythonTopologyRefresh(string path) => !pythonTopologyCurrent
            && string.Equals(Path.GetExtension(path), ".py", StringComparison.OrdinalIgnoreCase);
        bool NeedsJavaScriptTopologyRefresh(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            return JavaScriptDeclarationIndex.RequiresOwnedModuleSyntax(extension)
                ? !ownedJavaScriptTopologyCurrent || !javaScriptTopologyCurrent
                : !javaScriptTopologyCurrent && JavaScriptDeclarationIndex.SupportsStaticRelativeImports(extension);
        }
        bool NeedsProjectionRefresh(string path) =>
            (!csharpProjectionCurrent && IsCSharp(path))
            || (!rustDeclarationProjectionCurrent && string.Equals(Path.GetExtension(path), ".rs", StringComparison.OrdinalIgnoreCase))
            || (!jvmQualifiedProjectionCurrent
                && JvmQualifiedDeclarationIndex.SupportsExtension(Path.GetExtension(path).ToLowerInvariant()))
            || (!goProjectionCurrent && string.Equals(Path.GetExtension(path), ".go", StringComparison.OrdinalIgnoreCase))
            || (!javaScriptProjectionCurrent && JavaScriptDeclarationIndex.SupportsExtension(Path.GetExtension(path).ToLowerInvariant()))
            || (mayHaveTypeScript && !typeScriptProjectionCurrent && IsTypeScript(path))
            || (mayHavePython && !pythonProjectionCurrent && IsPython(path));

        var current = new Dictionary<string, FileFingerprint>(StringComparer.OrdinalIgnoreCase);
        // Planning matches paths case-insensitively, but the graph source and stored
        // paths preserve exact spelling. Observe names before the size gate so a skipped
        // alias cannot shadow a small file or hide a casing-only rename.
        var observedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int added = 0, changed = 0, unchanged = 0;
        foreach (string file in EnumerateIndexableFiles(root, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!observedPaths.Add(relative))
                throw new InvalidDataException("Repository scan contains ambiguous case-insensitive file paths.");
            FileInfo info = new(file);
            if (info.Length > MaximumIndexedFileBytes) continue;
            if (!previous.TryGetValue(relative, out FileFingerprint? old))
            {
                current[relative] = Fingerprint(file, info, cancellationToken);
                added++;
                continue;
            }

            bool metadataSame = old.LengthBytes == info.Length && old.LastWriteTicks == info.LastWriteTimeUtc.Ticks;
            // The interrupted projection and its manifest no longer describe
            // one snapshot. A pending path can have changed again with its old
            // size and timestamp restored; do not make that old SHA the retry.
            if (metadataSame && !pending.Contains(relative)
                && hasCompletedSync && !forceFull && !verifyAllHashes && !NeedsProjectionRefresh(relative)
                && !NeedsPythonTopologyRefresh(relative) && !NeedsJavaScriptTopologyRefresh(relative)
                && !NeedsTypeScriptTopologyRefresh(relative) && !NeedsJvmImportTopologyRefresh(relative)
                && !NeedsRustModuleTopologyRefresh(relative) && !NeedsCppIncludeTopologyRefresh(relative)
                && !NeedsRubyImportTopologyRefresh(relative))
            {
                current[relative] = old;
                unchanged++;
                continue;
            }

            FileFingerprint fresh = Fingerprint(file, info, cancellationToken);
            current[relative] = fresh;
            if (string.Equals(old.Sha256, fresh.Sha256, StringComparison.OrdinalIgnoreCase)) unchanged++;
            else changed++;
        }

        if (!forceFull)
        {
            // Complete the unique scan before checking old spellings. Neither an equal
            // digest nor normal pending replay can prove a case-only rename is safe:
            // the old and new exact graph sources occupy different identities.
            foreach (string historicalPath in previous.Keys.Concat(pending))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (observedPaths.TryGetValue(historicalPath, out string? observedPath)
                    && !string.Equals(historicalPath, observedPath, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        "Repository file path casing changed. Restore the exact previous spelling, then retry. "
                        + "An explicit full rebuild may replace indexed file and symbol identities and drop their attached relationships.");
                }
            }
        }

        List<string> removed = previous.Keys.Where(path => !current.ContainsKey(path)).ToList();
        // A path left in the pending journal by an interrupted sync may already have a projection in the
        // graph that the manifest never recorded (it can even equal the old manifest hash after a revert),
        // so it is re-projected, or removed when it no longer exists, regardless of the hash comparison.
        List<string> graphRemoved = removed
            .Concat(pending.Where(path => !current.ContainsKey(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        bool BytesChanged(KeyValuePair<string, FileFingerprint> pair) =>
            !previous.TryGetValue(pair.Key, out FileFingerprint? old)
            || !string.Equals(old.Sha256, pair.Value.Sha256, StringComparison.OrdinalIgnoreCase);
        List<string> graphChangedPaths = current
            .Where(pair => pending.Contains(pair.Key) || BytesChanged(pair))
            .Select(pair => pair.Key)
            .Concat(graphRemoved)
            .ToList();
        int byteOrRemovalChangeCount = graphChangedPaths.Count;
        string? ExpectedHash(string path) => current.TryGetValue(path, out var fingerprint) ? fingerprint.Sha256 : null;
        // Interrupted append-only work is itself idempotent and does not enter
        // the replacement journal; an absent epoch witness retries it safely.
        bool refreshAnyDeclarations = !csharpProjectionCurrent || !goProjectionCurrent || !javaScriptProjectionCurrent
            || !rustDeclarationProjectionCurrent || !jvmQualifiedProjectionCurrent
            || (mayHaveTypeScript && !typeScriptProjectionCurrent)
            || (mayHavePython && !pythonProjectionCurrent);
        string[] declarationRefresh = refreshAnyDeclarations ? current
            .Where(pair => NeedsProjectionRefresh(pair.Key) && !pending.Contains(pair.Key) && !BytesChanged(pair))
            .Select(pair => pair.Key).ToArray() : Array.Empty<string>();
        List<string> manifestUpserts = current
            .Where(pair => !previous.TryGetValue(pair.Key, out FileFingerprint? old)
                || !Equals(old, pair.Value))
            .Select(pair => pair.Key)
            .ToList();

        bool full = forceFull || !hasCompletedSync
            || (current.Count >= FullRebuildMinimumFiles
                && byteOrRemovalChangeCount > FullRebuildChangeRatio * current.Count);
        cancellationToken.ThrowIfCancellationRequested();
        bool needsTypeScript = mayHaveTypeScript && (full ? current.Keys.Any(IsTypeScript)
            : graphChangedPaths.Any(path => current.ContainsKey(path) && IsTypeScript(path))
                || declarationRefresh.Any(IsTypeScript));
        using ITypeScriptDeclarationSource? typeScript = needsTypeScript
            ? TypeScriptSourceForTests is { } factory ? factory(cancellationToken) : TypeScriptSyntaxProcess.TryStart(cancellationToken)
            : null;
        bool needsPython = mayHavePython && (full ? current.Keys.Any(IsPython)
            : graphChangedPaths.Any(path => current.ContainsKey(path) && IsPython(path))
                || declarationRefresh.Any(IsPython));
        using IPythonDeclarationSource? python = needsPython
            ? PythonSourceForTests is { } pythonFactory ? pythonFactory(cancellationToken) : PythonSyntaxProcess.TryStart(cancellationToken)
            : null;
        BeforePublishForTests?.Invoke();
        DateTime synced;
        lock (snapshot.Lease.Scope)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (Gate)
            {
                snapshot.RequireCurrent();
                using SqliteConnection connection = Open();
                // Reservation takes the same alias lease. Recheck after the unlocked scan
                // and before touching either the semantic journal or the graph.
                RefuseLegacySyncForFreshIntent(connection, repository.Alias, root, cancellationToken);
                // Capture/validation reads the same revision under Gate. Invalidate other prepared
                // publishers before touching their shared pending journal, even if our work fails.
                snapshot.Lease.Scope.Revision++;
            }
            if (full)
            {
                MarkSyncIncomplete(repository.Alias);
                _index.RemoveRepositoryIndex(root);
                // Even without optional parsers, the graph must project the bytes
                // observed by the manifest scan, not whatever is now at the path.
                _index.ReindexVerifiedFiles(root, current.Keys, Array.Empty<string>(), cancellationToken, ExpectedHash, typeScript, python);
            }
            else if (graphChangedPaths.Count > 0)
            {
                // Journal the paths first: from here until the manifest commit the graph and the manifest
                // may disagree, and a crash/cancel must not let a later hash comparison hide that.
                RecordPending(repository.Alias, graphChangedPaths);
                _index.ReindexVerifiedFiles(root, graphChangedPaths.Where(current.ContainsKey), graphRemoved,
                    cancellationToken, ExpectedHash, typeScript, python);
            }

            // The import policy is independent of symbol projection. A retry is idempotent:
            // each source's checked inputs and owned edges commit together before the manifest witnesses this epoch.
            if (!full && (!javaScriptTopologyCurrent || !ownedJavaScriptTopologyCurrent || !typeScriptTopologyCurrent || !jvmImportTopologyCurrent
                || !rustModuleTopologyCurrent || !pythonTopologyCurrent || !cppIncludeTopologyCurrent || !rubyImportTopologyCurrent))
                _index.RefreshVerifiedImports(root, current.Keys.Where(path =>
                    NeedsJavaScriptTopologyRefresh(path) || NeedsTypeScriptTopologyRefresh(path) || NeedsJvmImportTopologyRefresh(path)
                    || NeedsRustModuleTopologyRefresh(path) || NeedsPythonTopologyRefresh(path) || NeedsCppIncludeTopologyRefresh(path)
                    || NeedsRubyImportTopologyRefresh(path)),
                    cancellationToken, ExpectedHash);
            if (!full && declarationRefresh.Length > 0)
                _index.AppendVerifiedDeclarations(root, declarationRefresh.Where(path => (!IsTypeScript(path)
                    || typeScript?.IsAvailable == true) && (!IsPython(path) || python?.IsAvailable == true)), cancellationToken, ExpectedHash, typeScript, python);
            bool certifyTypeScript = needsTypeScript
                ? typeScript?.IsAvailable == true
                    // A matching graph fingerprint can skip projection during pending recovery.
                    // Retry freshness next sync instead of witnessing a possibly textual row.
                    && (full || !pending.Any(path => current.ContainsKey(path) && IsTypeScript(path)))
                : !full && typeScriptProjectionCurrent
                    && !graphChangedPaths.Any(path => current.ContainsKey(path) && IsTypeScript(path));
            bool certifyPython = needsPython
                ? python?.IsAvailable == true && (full || !pending.Any(path => current.ContainsKey(path) && IsPython(path)))
                : !full && pythonProjectionCurrent
                    && !graphChangedPaths.Any(path => current.ContainsKey(path) && IsPython(path));
            synced = DateTime.UtcNow;
            PersistManifest(repository.Alias, root, current, manifestUpserts, removed, synced, full,
                certifyTypeScript, certifyPython, cancellationToken);
        }
        return new SemanticRepositorySyncResult
        {
            Alias = repository.Alias,
            RepositoryRoot = root,
            AddedFiles = added,
            ChangedFiles = changed,
            RemovedFiles = removed.Count,
            UnchangedFiles = unchanged,
            IndexedFiles = current.Count,
            IndexedSymbols = 0,
            FullRebuild = full,
            SyncedUtc = synced
        };
    }

    private static bool IsCSharp(string path) =>
        string.Equals(Path.GetExtension(path), ".cs", StringComparison.OrdinalIgnoreCase);

    private static bool HasCurrentDeclarationProjection(SqliteConnection connection, string alias, string root,
        string? lastSync, string table, int currentEpoch)
    {
        using SqliteCommand command = connection.CreateCommand();
        // Table is one of the internal parser-witness identifiers, never user input.
        command.CommandText = $"SELECT repository_root,synced_utc,epoch FROM {table} WHERE alias=$alias;";
        command.Parameters.AddWithValue("$alias", alias);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read() || !string.Equals(reader.GetString(0), root, StringComparison.Ordinal))
            return false;
        long epoch = reader.GetInt64(2);
        if (epoch > currentEpoch)
            throw new InvalidDataException("The declaration projection was written by a newer PaRuX version.");
        // Older binaries update the manifest's sync timestamp but cannot update this
        // witness. Their next upgrade must not trust the previous parser's projection.
        return epoch == currentEpoch && lastSync is not null
            && string.Equals(reader.GetString(1), lastSync, StringComparison.Ordinal);
    }

    private static HashSet<string> ReadPending(SqliteConnection connection, string alias, bool forceFull)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT relative_path FROM semantic_pending WHERE alias=$alias;";
        command.Parameters.AddWithValue("$alias", alias);
        using SqliteDataReader reader = command.ExecuteReader();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            if (!result.Add(reader.GetString(0)) && !forceFull)
                throw new InvalidDataException("Semantic pending journal contains ambiguous paths; an explicit full rebuild is required.");
        }
        return result;
    }

    private void RecordPending(string alias, IReadOnlyCollection<string> paths)
    {
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO semantic_pending(alias,relative_path) VALUES($alias,$path);";
            insert.Parameters.AddWithValue("$alias", alias);
            SqliteParameter path = insert.Parameters.Add("$path", SqliteType.Text);
            foreach (string relative in paths)
            {
                path.Value = relative;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    private void MarkSyncIncomplete(string alias)
    {
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE semantic_repositories SET last_synced_utc=NULL WHERE alias=$alias;";
            update.Parameters.AddWithValue("$alias", alias);
            update.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    private void PersistManifest(
        string alias, string root,
        Dictionary<string, FileFingerprint> current,
        IReadOnlyCollection<string> upserts,
        IReadOnlyCollection<string> removed,
        DateTime synced,
        bool full,
        bool certifyTypeScript,
        bool certifyPython,
        CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            if (full)
            {
                using SqliteCommand clear = connection.CreateCommand();
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM semantic_files WHERE alias=$alias;";
                clear.Parameters.AddWithValue("$alias", alias);
                clear.ExecuteNonQuery();
            }
            else
            {
                foreach (string relative in removed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using SqliteCommand delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM semantic_files WHERE alias=$alias AND relative_path=$path;";
                    delete.Parameters.AddWithValue("$alias", alias);
                    delete.Parameters.AddWithValue("$path", relative);
                    delete.ExecuteNonQuery();
                }
            }

            // Keep the original iteration order and transaction. A full-size
            // statement uses one shared alias and four parameters per row (513
            // total), below even SQLite's older 999-parameter default.
            const int manifestBatchSize = 128;
            IEnumerable<string> pathsToWrite = full ? current.Keys : upserts;
            var rows = new List<(string Path, FileFingerprint Fingerprint)>(manifestBatchSize);
            foreach (string relative in pathsToWrite)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!current.TryGetValue(relative, out FileFingerprint? fingerprint)) continue;
                rows.Add((relative, fingerprint));
                if (rows.Count == manifestBatchSize) FlushManifestRows();
            }
            if (rows.Count != 0) FlushManifestRows();

            void FlushManifestRows()
            {
                cancellationToken.ThrowIfCancellationRequested();
                using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                var sql = new StringBuilder("INSERT INTO semantic_files(alias,relative_path,length_bytes,last_write_ticks,sha256) VALUES");
                insert.Parameters.AddWithValue("$alias", alias);
                for (int i = 0; i < rows.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (i != 0) sql.Append(',');
                    string n = i.ToString(CultureInfo.InvariantCulture);
                    sql.Append("($alias,$path").Append(n).Append(",$length").Append(n)
                        .Append(",$ticks").Append(n).Append(",$sha").Append(n).Append(')');
                    var (relative, fingerprint) = rows[i];
                    insert.Parameters.AddWithValue("$path" + n, relative);
                    insert.Parameters.AddWithValue("$length" + n, fingerprint.LengthBytes);
                    insert.Parameters.AddWithValue("$ticks" + n, fingerprint.LastWriteTicks);
                    insert.Parameters.AddWithValue("$sha" + n, fingerprint.Sha256);
                }
                sql.Append(@" ON CONFLICT(alias,relative_path) DO UPDATE SET
 length_bytes=excluded.length_bytes,
 last_write_ticks=excluded.last_write_ticks,
 sha256=excluded.sha256;");
                insert.CommandText = sql.ToString();
                cancellationToken.ThrowIfCancellationRequested();
                insert.ExecuteNonQuery();
                ManifestUpsertRowsForTests?.Invoke(rows.Count);
                rows.Clear();
            }

            using (SqliteCommand clearPending = connection.CreateCommand())
            {
                clearPending.Transaction = transaction;
                clearPending.CommandText = "DELETE FROM semantic_pending WHERE alias=$alias;";
                clearPending.Parameters.AddWithValue("$alias", alias);
                clearPending.ExecuteNonQuery();
            }

            using (SqliteCommand update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE semantic_repositories SET last_synced_utc=$synced WHERE alias=$alias;";
                update.Parameters.AddWithValue("$synced", synced.ToString("O"));
                update.Parameters.AddWithValue("$alias", alias);
                update.ExecuteNonQuery();
            }
            // The legacy full rebuild is not a fingerprint-verified publication.
            // A later explicit incremental sync witnesses the current parser epochs.
            if (!full)
            {
                WriteDeclarationWitness(CSharpProjectionTable, CSharpProjectionEpoch);
                WriteDeclarationWitness(GoProjectionTable, GoProjectionEpoch);
                WriteDeclarationWitness(JavaScriptProjectionTable, JavaScriptProjectionEpoch);
                WriteDeclarationWitness(JavaScriptTopologyTable, JavaScriptTopologyEpoch);
                WriteDeclarationWitness(OwnedJavaScriptTopologyTable, OwnedJavaScriptTopologyEpoch);
            }
            // Both paths stage the current Rust declarations from the verified source bytes.
            WriteDeclarationWitness(RustDeclarationProjectionTable, RustDeclarationProjectionEpoch);
            WriteDeclarationWitness(JvmQualifiedProjectionTable, JvmQualifiedProjectionEpoch);
            if (certifyTypeScript)
                WriteDeclarationWitness(TypeScriptProjectionTable, TypeScriptProjectionEpoch);
            if (certifyPython)
                WriteDeclarationWitness(PythonProjectionTable, PythonProjectionEpoch);
            // These witnesses track the topology resolvers, not the freshness of source
            // declarations. Both successful full and incremental syncs applied them.
            WriteDeclarationWitness(PythonTopologyTable, PythonTopologyEpoch);
            WriteDeclarationWitness(TypeScriptTopologyTable, TypeScriptTopologyEpoch);
            WriteDeclarationWitness(JvmImportTopologyTable, JvmImportTopologyEpoch);
            WriteDeclarationWitness(RustModuleTopologyTable, RustModuleTopologyEpoch);
            WriteDeclarationWitness(CppIncludeTopologyTable, CppIncludeTopologyEpoch);
            WriteDeclarationWitness(RubyImportTopologyTable, RubyImportTopologyEpoch);

            void WriteDeclarationWitness(string table, int epoch)
            {
                using SqliteCommand witness = connection.CreateCommand();
                witness.Transaction = transaction;
                witness.CommandText = $@"INSERT INTO {table}(alias,repository_root,synced_utc,epoch)
VALUES($alias,$root,$synced,$epoch)
ON CONFLICT(alias) DO UPDATE SET repository_root=excluded.repository_root,synced_utc=excluded.synced_utc,epoch=excluded.epoch;";
                witness.Parameters.AddWithValue("$alias", alias);
                witness.Parameters.AddWithValue("$root", root);
                witness.Parameters.AddWithValue("$synced", synced.ToString("O"));
                witness.Parameters.AddWithValue("$epoch", epoch);
                witness.ExecuteNonQuery();
            }
            // Leave the earlier pending journal/full-rebuild marker intact on rollback.
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
    }

    private List<SemanticRepositoryRegistrationDto> ResolveRepositories(IEnumerable<string>? requestedAliases) =>
        SelectRepositories(ListRepositories().ToList(), requestedAliases);

    private static List<SemanticRepositoryRegistrationDto> SelectRepositories(
        List<SemanticRepositoryRegistrationDto> all, IEnumerable<string>? requestedAliases)
    {
        List<string> aliases = (requestedAliases ?? Array.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(NormalizeAlias)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (aliases.Count == 0) return all;
        return aliases.Select(alias => all.FirstOrDefault(x =>
                string.Equals(x.Alias, alias, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("Semantic repository alias is not registered: " + alias)).ToList();
    }

    private static List<SemanticRepositoryRegistrationDto> ListInternal(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = @"SELECT r.alias,r.repository_root,r.registered_utc,r.last_synced_utc,
(SELECT COUNT(*) FROM semantic_files f WHERE f.alias=r.alias)
FROM semantic_repositories r ORDER BY r.alias COLLATE NOCASE;";
        using SqliteDataReader reader = command.ExecuteReader();
        var result = new List<SemanticRepositoryRegistrationDto>();
        while (reader.Read())
        {
            result.Add(new SemanticRepositoryRegistrationDto
            {
                Alias = reader.GetString(0),
                RepositoryRoot = reader.GetString(1),
                RegisteredUtc = DateTime.Parse(reader.GetString(2), null,
                    System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime(),
                LastSyncedUtc = reader.IsDBNull(3) ? null : DateTime.Parse(reader.GetString(3), null,
                    System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime(),
                IndexedFiles = reader.GetInt32(4)
            });
        }
        return result;
    }

    private static SemanticRepositoryRegistrationDto? GetInternal(SqliteConnection connection, string alias) =>
        ListInternal(connection).FirstOrDefault(x => string.Equals(x.Alias, alias, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, FileFingerprint> ReadManifest(SqliteConnection connection, string alias, bool forceFull)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT relative_path,length_bytes,last_write_ticks,sha256 FROM semantic_files WHERE alias=$alias;";
        command.Parameters.AddWithValue("$alias", alias);
        using SqliteDataReader reader = command.ExecuteReader();
        var result = new Dictionary<string, FileFingerprint>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            if (result.TryAdd(reader.GetString(0), new FileFingerprint(reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3))))
                continue;
            // An explicit full rebuild can replace this cache, but it must not use a partial or
            // arbitrary historical identity. The fresh scan still has to be unambiguous.
            if (forceFull) return new(StringComparer.OrdinalIgnoreCase);
            throw new InvalidDataException("Semantic manifest contains ambiguous paths; a verified full rebuild is required.");
        }
        return result;
    }

    private FileFingerprint Fingerprint(string path, FileInfo info, CancellationToken ct)
    {
        const int chunkSize = 64 * 1024;
        try
        {
            ct.ThrowIfCancellationRequested();
            long expectedLength = info.Length;
            DateTime expectedWrite = info.LastWriteTimeUtc;
            DateTime expectedCreation = info.CreationTimeUtc;
            BeforeFingerprintOpenForTests?.Invoke();
            ct.ThrowIfCancellationRequested();
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, chunkSize, FileOptions.SequentialScan);
            bool HandleMatches() => stream.Length == expectedLength
                && File.GetLastWriteTimeUtc(stream.SafeFileHandle) == expectedWrite
                && File.GetCreationTimeUtc(stream.SafeFileHandle) == expectedCreation;
            if (expectedLength < 0 || expectedLength > MaximumIndexedFileBytes || !HandleMatches())
                throw new InvalidDataException("Repository file changed before fingerprinting.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                long remaining = expectedLength;
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = stream.Read(buffer, 0, (int)Math.Min(chunkSize, remaining));
                    if (read == 0) throw new InvalidDataException("Repository file changed while fingerprinting.");
                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                    AfterFingerprintChunkForTests?.Invoke();
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

            ct.ThrowIfCancellationRequested();
            var after = new FileInfo(path);
            if (!HandleMatches() || after.Length != expectedLength
                || after.LastWriteTimeUtc != expectedWrite || after.CreationTimeUtc != expectedCreation)
                throw new InvalidDataException("Repository file changed while fingerprinting.");
            string sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            return new FileFingerprint(expectedLength, expectedWrite.Ticks, sha);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            throw new IOException("Repository scan was incomplete. Its previous index was kept.", ex);
        }
    }

    internal static bool IsIndexableFile(string path)
    {
        string name = Path.GetFileName(path);
        if (ExcludedFileNames.Contains(name)) return false;
        string extension = Path.GetExtension(name);
        return IndexableFileNames.Contains(name) || IndexableExtensions.Contains(extension)
            || RepoIndexService.IsCppInlineImplementationExtension(extension) || RepoIndexService.IsPythonStubExtension(extension)
            || RepoIndexService.IsCSharpScriptExtension(extension);
    }

    private static IEnumerable<string> EnumerateIndexableFiles(string root, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string directory = stack.Pop();
            foreach (string child in EnumerateComplete(directory, Directory.EnumerateDirectories, ct))
                if (!ExcludedDirectoryNames.Contains(Path.GetFileName(child))) stack.Push(child);

            foreach (string file in EnumerateComplete(directory, Directory.EnumerateFiles, ct))
                if (IsIndexableFile(file)) yield return file;
        }
    }

    private static IEnumerable<string> EnumerateComplete(string directory, Func<string, IEnumerable<string>> enumerate,
        CancellationToken ct)
    {
        // The manifest diff uses unseen paths as removal evidence. A failed
        // directory open or lazy enumeration cannot establish that absence.
        IEnumerator<string> entries;
        try { entries = enumerate(directory).GetEnumerator(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new IOException("Repository scan was incomplete. Its previous index was kept.", ex); }
        using (entries)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                string path;
                try
                {
                    if (!entries.MoveNext()) yield break;
                    path = entries.Current;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new IOException("Repository scan was incomplete. Its previous index was kept.", ex); }
                yield return path;
            }
        }
    }

    private static List<T> MergeRoundRobin<T>(IReadOnlyList<List<T>> lists, int max, Func<T, string> identity)
    {
        var result = new List<T>(max);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int rank = 0; result.Count < max && lists.Any(list => rank < list.Count); rank++)
        {
            foreach (List<T> list in lists)
            {
                if (rank >= list.Count) continue;
                if (seen.Add(identity(list[rank]))) result.Add(list[rank]);
                if (result.Count >= max) break;
            }
        }
        return result;
    }

    private static string NormalizeAlias(string? value)
    {
        string alias = (value ?? string.Empty).Trim();
        if (alias.Length is < 1 or > 64 || !char.IsLetter(alias[0])
            || alias.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '_' or '-')))
            throw new InvalidDataException("Repository alias must start with a letter and use only letters, numbers, '.', '_' or '-' (max 64).");
        return alias;
    }

    private static string NormalizeRoot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("repositoryRoot is required.");
        string root = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Semantic repository root does not exist: " + root);
        return root;
    }

    private static bool PathEquals(string left, string right) => string.Equals(
        Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
        Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed record FileFingerprint(long LengthBytes, long LastWriteTicks, string Sha256);
}
