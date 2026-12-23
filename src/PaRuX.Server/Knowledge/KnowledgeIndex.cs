using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

/// <summary>Keyword = exact identifiers first, then full text (and the reranker); never the embedder. Auto = hybrid when an embedder is usable.</summary>
public enum KnowledgeSearchMode { Auto, Exact, Lexical, Semantic, Hybrid, Keyword }

/// <param name="Relevance">Cross-encoder score of this passage for the query (a logit: above zero means
/// "answers the query"), set only when the reranker scored it. Null for exact hits and unreranked searches.</param>
public sealed record KnowledgeHit(long ChunkId, string FilePath, string FileName, string Text, DocumentPosition Position, double Score, string Match,
    double? Relevance = null)
{
    public bool IsPreviousIndexedVersion { get; init; }

    internal string? IndexedSourceId { get; init; }
    internal long IndexedFileId { get; init; }
    internal string? IndexedFileHash { get; init; }
    internal long? IndexedChunkOrdinal { get; init; }
    internal string? IndexedDocumentTier { get; init; }

    /// <summary>"Report.pdf, p. 4" - what a citation shows.</summary>
    public string Citation => FileName + ", " + Position.Describe();
}

public sealed record IndexProgress(
    string State, int FilesSeen, int Indexed, int Unchanged, int MetadataOnly, int Failed, int Skipped,
    int Removed, int Renamed, int Duplicates, string? Current)
{
    /// <summary>Only populated while an out-of-core PDF is being processed; no fake folder-wide ETA.</summary>
    public int? CurrentPage { get; init; }
    public int? TotalPages { get; init; }
}

/// <summary>A file that could not be indexed. Holds a relative path and a reason, never document content.</summary>
public sealed record IndexFileProblem(string RelativePath, string Kind, string Reason);

/// <summary>One indexed file (identity for the chat skills).</summary>
public sealed record IndexedFile(long Id, string SourceId, string Path, string Name, string Hash, long MtimeTicks, long Size)
{
    public string ShortHash => Hash.Length >= 8 ? Hash[..8].ToLowerInvariant() : Hash.ToLowerInvariant();
}

public sealed record IndexedPassage(string Text, DocumentPosition Position);

/// <summary>What a secure deletion removed and whether the database file(s) were scrubbed/removed.</summary>
public sealed record SecureDeletionResult(int FilesRemoved, int ChunksRemoved, bool Vacuumed, bool FilesRemovedOnDisk);

public sealed class KnowledgeIndexOptions
{
    public string[] ExcludedFolderNames { get; init; } =
        { ".git", ".svn", ".hg", "node_modules", "$RECYCLE.BIN", "System Volume Information", ".vs", "__pycache__", "Temp", "tmp", ".cache" };
    public long MaxFileBytes { get; init; } = 2L * 1024 * 1024 * 1024;
    public int ChunkChars { get; init; } = 900;
    public int ChunkOverlap { get; init; } = 150;
    /// <summary>Embed chunks at index time when an embedding provider is available (semantic search needs them).</summary>
    public bool EmbedChunks { get; init; } = true;
    public int EmbedBatchSize { get; init; } = 16;
    /// <summary>PDFs at/above this page count use crash-resumable page batches instead of accumulating the whole document in RAM.</summary>
    public int LargePdfPageThreshold { get; init; } = 512;
    /// <summary>Pause between files so indexing stays light on small PCs (0 = none).</summary>
    public int ThrottleMilliseconds { get; init; }
    public ExtractionLimits Limits { get; init; } = ExtractionLimits.Default;
    /// <summary>Resource plan (profile): duty-cycle throttle, worker priority, memory budget. Null = unthrottled (tests, Performance).</summary>
    public KnowledgeResourcePlan? Plan { get; init; }
    /// <summary>Folders never entered while walking (PaRuX's own data root by default), even when a parent folder is indexed.</summary>
    public string[] ProtectedFolders { get; init; } = { PaRuX.Contracts.PaRuXDataRoot.Path };
}

/// <summary>Pause/resume handle for a running index job.</summary>
public sealed class IndexControl
{
    private readonly Func<bool>? _gamingActive;
    private volatile bool _paused;

    public IndexControl() { }
    internal IndexControl(Func<bool> gamingActive) => _gamingActive = gamingActive;

    public bool IsPaused => _paused || _gamingActive?.Invoke() == true;
    public void Pause() => _paused = true;
    public void Resume() => _paused = false;
    internal async Task WaitIfPausedAsync(CancellationToken ct, Action<bool>? reportPause = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsPaused) return;
        reportPause?.Invoke(true);
        do { await Task.Delay(100, ct).ConfigureAwait(false); } while (IsPaused);
        ct.ThrowIfCancellationRequested();
        reportPause?.Invoke(false);
    }
}

/// <summary>
/// Local document index with positions: SQLite + FTS5 (word index tuned for identifiers, plus a trigram index for partial
/// identifiers), incremental and resumable indexing, and a query router that prefers exact matches for technical codes.
/// It never needs a generative model; embeddings are optional and only add semantic ranking. Documents are only read.
/// The text is stored once (kn_chunks); both FTS tables are external-content views of it.
/// </summary>
public sealed partial class KnowledgeIndex : IDisposable
{
    private readonly string _dbPath;
    private volatile KnowledgeIndexOptions _options;
    private readonly IRetrievalEmbeddingProvider? _embedder;
    private readonly IRetrievalRerankerProvider? _reranker;
    private readonly object _gate = new();
    private bool _hasFts5;
    private bool _ready;
    internal Action<int>? InitialHashReadForTests { get; set; }
    internal Func<string, FileAttributes> ReadEntryAttributes { get; set; } = File.GetAttributes;

    public KnowledgeIndex(string dbPath, KnowledgeIndexOptions? options = null, IRetrievalEmbeddingProvider? embedder = null,
        IRetrievalRerankerProvider? reranker = null)
    {
        _dbPath = dbPath;
        _options = options ?? new KnowledgeIndexOptions();
        _embedder = embedder;
        _reranker = reranker;
    }

    /// <summary>True while the persisted Gaming marker exists; cross-encoder reranking is skipped then (Gaming hard-off).</summary>
    internal Func<bool> GamingActive { get; set; } = GamingHardOffWatch.MarkerActive;

    /// <summary>Replaces the options used by the next indexing run (settings or profile changed).</summary>
    public void UpdateOptions(KnowledgeIndexOptions options)
    {
        lock (_gate)
        {
            _options = options;
            DropAnn("Knowledge resource options changed; exact search retained.");
        }
    }

    public bool HasFts5 { get { EnsureSchema(); return _hasFts5; } }
    public void Dispose() => ReleaseAnn();

    // Integration fixtures can enforce SQLite's own page quota on isolated test connections,
    // without exhausting a host filesystem or adding a production database setting.
    internal Action<SqliteConnection>? ConfigureConnectionForTests { get; set; }
    internal Action? BeforeExactSemanticHydrationForTests { get; init; }

    private SqliteConnection Open()
    {
        string? dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString());
        try
        {
            connection.Open();
            ConfigureConnectionForTests?.Invoke(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Set when a damaged index file was moved aside and an empty one created (the file is kept, never deleted).</summary>
    public string? LastCorruptionRecoveryPath { get; private set; }

    internal static bool IsCorrupt(SqliteException ex) => ex.SqliteErrorCode is 11 or 26 || ex.Message.Contains("malformed", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("not a database", StringComparison.OrdinalIgnoreCase);

    /// <summary>Moves a damaged database (and its WAL/SHM) aside to <c>*.corrupt-yyyyMMddHHmmss</c> so the next use starts empty. Nothing is deleted.</summary>
    public string? RecoverFromCorruption()
    {
        lock (_gate)
        {
            PaRuX.Server.SqlitePoolIsolation.ClearDatabasePools(_dbPath);
            string stamp = ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            string? moved = null;
            foreach (string suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                string src = _dbPath + suffix;
                if (!File.Exists(src)) continue;
                try { File.Move(src, _dbPath + stamp + suffix); if (suffix.Length == 0) moved = _dbPath + stamp; }
                catch (Exception) { /* a locked sidecar is left in place; the main file move is what matters */ }
            }
            DropAnn("Database recovery invalidated ANN.");
            _ready = false;
            LastCorruptionRecoveryPath = moved;
            return moved;
        }
    }

    /// <summary>Runs SQLite's quick integrity check. False means damaged (call <see cref="RecoverFromCorruption"/>).</summary>
    public bool VerifyIntegrity()
    {
        try
        {
            EnsureSchema();
            lock (_gate)
            {
                using SqliteConnection c = Open();
                return string.Equals(Scalar(c, "PRAGMA quick_check;") as string, "ok", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (SqliteException ex) when (IsCorrupt(ex)) { return false; }
    }

    private void EnsureSchema()
    {
        lock (_gate)
        {
            if (_ready) return;
            try { EnsureSchemaCore(); }
            catch (SqliteException ex) when (IsCorrupt(ex) && File.Exists(_dbPath))
            {
                RecoverFromCorruption();
                EnsureSchemaCore();
            }
        }
    }

    private void EnsureSchemaCore()
    {
        lock (_gate)
        {
            if (_ready) return;
            using SqliteConnection c = Open();
            string? protectedDir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(protectedDir)) LocalFileProtection.RestrictToCurrentUser(protectedDir);   // index text is as sensitive as the documents
            Exec(c, @"
PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS kn_files (
    id INTEGER PRIMARY KEY AUTOINCREMENT, source_id TEXT NOT NULL, path TEXT NOT NULL, name TEXT NOT NULL,
    size INTEGER NOT NULL, mtime_ticks INTEGER NOT NULL, hash TEXT NOT NULL, tier TEXT NOT NULL, extractor TEXT,
    note TEXT, duplicate_of INTEGER, indexed_utc TEXT NOT NULL, ocr_mode INTEGER NOT NULL DEFAULT 0,
    previous_indexed_version INTEGER NOT NULL DEFAULT 0, projection_truncated INTEGER, pdf_empty_pages INTEGER, pdf_ocr_available INTEGER, pdf_ocr_last_unimproved_ticks INTEGER,
    UNIQUE(source_id, path));
CREATE INDEX IF NOT EXISTS ix_kn_files_hash ON kn_files(source_id, hash);
CREATE TABLE IF NOT EXISTS kn_chunks (
    id INTEGER PRIMARY KEY AUTOINCREMENT, file_id INTEGER NOT NULL, ord INTEGER NOT NULL, text TEXT NOT NULL, heading TEXT,
    page INTEGER, sheet TEXT, cell_range TEXT, slide INTEGER, char_offset INTEGER NOT NULL DEFAULT 0,
    embedding BLOB, archive_member_path TEXT);
CREATE INDEX IF NOT EXISTS ix_kn_chunks_file ON kn_chunks(file_id);
CREATE TABLE IF NOT EXISTS kn_problems (source_id TEXT NOT NULL, rel_path TEXT NOT NULL, kind TEXT NOT NULL, reason TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS kn_problems_source ON kn_problems(source_id);
CREATE TABLE IF NOT EXISTS kn_problem_runs (source_id TEXT PRIMARY KEY, registration TEXT NOT NULL, reset_generation INTEGER NOT NULL, run_revision TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS kn_pdf_progress (
    source_id TEXT NOT NULL, path TEXT NOT NULL, hash TEXT NOT NULL, total_pages INTEGER NOT NULL,
    next_page INTEGER NOT NULL, next_ord INTEGER NOT NULL, empty_pages INTEGER NOT NULL,
    ocr_mode INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(source_id,path));
CREATE TABLE IF NOT EXISTS kn_pdf_staging (
    source_id TEXT NOT NULL, path TEXT NOT NULL, ord INTEGER NOT NULL, text TEXT NOT NULL,
    page INTEGER NOT NULL, char_offset INTEGER NOT NULL, embedding BLOB,
    PRIMARY KEY(source_id,path,ord));
CREATE INDEX IF NOT EXISTS ix_kn_pdf_stage_source ON kn_pdf_staging(source_id,path);");
            // Upgrade databases created by earlier Corporate versions without
            // discarding any indexed passages, citations or user documents.
            try { Exec(c, "ALTER TABLE kn_chunks ADD COLUMN archive_member_path TEXT;"); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            try { Exec(c, "ALTER TABLE kn_files ADD COLUMN ocr_mode INTEGER NOT NULL DEFAULT 0;"); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            try
            {
                Exec(c, "ALTER TABLE kn_chunks ADD COLUMN embed_key TEXT;");
                // Every vector stored before this column existed came from the one embedder this index ever used (MiniLM):
                // tag it so a later embedder switch can tell them apart. Metadata only, no vector is touched.
                Exec(c, "UPDATE kn_chunks SET embed_key=$k WHERE embedding IS NOT NULL;", ("$k", LegacyMiniLmEmbeddingProvider.DefaultIdentity.StableKey));
            }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            try { Exec(c, "ALTER TABLE kn_pdf_progress ADD COLUMN ocr_mode INTEGER NOT NULL DEFAULT 0;"); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            try { Exec(c, "ALTER TABLE kn_files ADD COLUMN previous_indexed_version INTEGER NOT NULL DEFAULT 0;"); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            try { Exec(c, "ALTER TABLE kn_files ADD COLUMN projection_truncated INTEGER;"); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            try { Exec(c, "ALTER TABLE kn_files ADD COLUMN pdf_empty_pages INTEGER;"); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            try { Exec(c, "ALTER TABLE kn_files ADD COLUMN pdf_ocr_available INTEGER;"); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            try { Exec(c, "ALTER TABLE kn_files ADD COLUMN pdf_ocr_last_unimproved_ticks INTEGER;"); }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
            EnsurePdfCheckpointRecipeColumn(c);
            try
            {
                Exec(c, @"
CREATE VIRTUAL TABLE IF NOT EXISTS kn_fts USING fts5(text, heading, content='kn_chunks', content_rowid='id', tokenize=""unicode61 tokenchars '-_.'"");
CREATE VIRTUAL TABLE IF NOT EXISTS kn_tri USING fts5(text, content='kn_chunks', content_rowid='id', tokenize='trigram');");
                _hasFts5 = true;
            }
            catch (SqliteException ex) when (!IsIndexDiskFull(ex)) { _hasFts5 = false; }   // scan fallback is used for search
            EnsureAnnRevision(c);
            EnsureWorkspacePinContentRevisions(c);
            EnsureSearchableFilesView(c);
            _ready = true;
        }
    }

    private const string PriorArchiveExtractorsSql =
        "'" + ArchiveExtractor.LegacyName + "', '" + ArchiveExtractor.VisibilityOnlyName + "', '"
        + ArchiveExtractor.TypedMembersName + "', '" + ArchiveExtractor.VisibleSlidesName + "', '" + ArchiveExtractor.VisibleShapesName + "', '"
        + ArchiveExtractor.PriorAttachmentName + "', '" + ArchiveExtractor.PriorMiniLegacySlidesName + "', '"
        + ArchiveExtractor.PriorRegularLegacySlidesName + "'";
    // v9–v14 attach the canonical JSON member path to every typed body.
    // Only the terminal member can supply Word or OpenDocument text. Keep
    // pathless listings and unrelated archives eligible under the old epoch.
    private const string PriorWordArchiveExtractorsSql =
        "'" + ArchiveExtractor.PriorSafeStoredLegacyName + "', '" + ArchiveExtractor.PriorSafeDeflatedLegacyName + "', '"
        + ArchiveExtractor.PriorSafeExpandedLegacyName + "', '" + ArchiveExtractor.PriorSafeUtf8LegacyName + "', '"
        + ArchiveExtractor.PriorDosLegacyName + "'";
    private const string ArchiveOpenDocumentTerminalSql =
        "CASE WHEN json_valid(wc.archive_member_path)=1 THEN CASE WHEN json_type(wc.archive_member_path)='array'"
        + " AND json_array_length(wc.archive_member_path) BETWEEN 1 AND 2"
        + " AND json_type(wc.archive_member_path,'$[#-1]')='text'"
        + " THEN LOWER(SUBSTR(json_extract(wc.archive_member_path,'$[#-1]'),-4))"
        + " IN ('.odt','.ods','.odp','.ott','.ots','.otp') ELSE 0 END ELSE 0 END";
    private const string WithheldArchiveProjectionSql =
        "CASE WHEN f.extractor IN (" + PriorWordArchiveExtractorsSql + ", '" + ArchiveExtractor.PriorWordRunsName + "') THEN EXISTS("
        + "SELECT 1 FROM kn_chunks wc WHERE wc.file_id=f.id AND ("
        + "(f.extractor <> '" + ArchiveExtractor.PriorWordRunsName + "' AND LOWER(SUBSTR(wc.archive_member_path,-7))='.docx\"]')"
        + " OR " + ArchiveOpenDocumentTerminalSql + ")) ELSE 0 END";

    private const string PriorPresentationExtractor = "pptx";
    private const string PriorEmlExtractor = "eml";
    private const string PriorMsgExtractor = "msg";
    // The existing source notice is generic: some older structured results
    // require a rescan. Standalone ODF uses it without changing archive epochs.
    private const string PriorPresentationExtractorsSql =
        "'" + OpenDocumentExtractor.PriorName + "', '" + PriorPresentationExtractor + "', '" + PresentationExtractor.VisibilityOnlyName
        + "', '" + PresentationExtractor.LiveSlidesName + "', '" + LegacyPptExtractor.PriorName + "', '"
        + PriorEmlExtractor + "', '" + PriorMsgExtractor + "', '"
        + EmailExtractor.PriorAttachmentName + "', '" + MsgExtractor.PriorAttachmentName + "'";

    // Generic archive-member extraction does not set the top-level extractor tag.
    // This older tag identifies standalone Rich Text Format projections only.
    private const string PriorRtfExtractorSql = "'" + RtfExtractor.PriorName + "'";

    private const string PriorWordExtractorsSql = "'" + WordExtractor.PriorName + "', '" + WordExtractor.RevisionsOnlyName
        + "', '" + WordExtractor.DirectRunVisibilityName + "', '" + WordExtractor.AlternateVisibilityName
        + "', '" + WordExtractor.DirectOutlineName + "'";
    private const string PriorWorkbookExtractorsSql =
        "'" + OpenXmlSpreadsheetExtractor.PriorName + "', '" + OpenXmlSpreadsheetExtractor.SheetVisibilityOnlyName
        + "', '" + OpenXmlSpreadsheetExtractor.AnchoredCellsName + "', '"
        + OpenXmlSpreadsheetExtractor.CellVisibilityName + "', '"
        + OpenXmlSpreadsheetExtractor.DirectTextVisibilityName + "'";

    private static string? VisibilityRefreshTarget(string? extractor, bool oldArchiveProjection) => oldArchiveProjection
        ? ArchiveExtractor.CurrentName : extractor switch
    {
        PriorPresentationExtractor or PresentationExtractor.VisibilityOnlyName
            or PresentationExtractor.LiveSlidesName => PresentationExtractor.CurrentName,
        OpenDocumentExtractor.PriorName => OpenDocumentExtractor.CurrentName,
        JsonExtractor.PriorName => JsonExtractor.CurrentName,
        NotebookExtractor.PriorName => NotebookExtractor.CurrentName,
        HtmlExtractor.PriorName => HtmlExtractor.CurrentName,
        RtfExtractor.PriorName => RtfExtractor.CurrentName,
        SubtitleExtractor.PriorName => SubtitleExtractor.CurrentName,
        WordExtractor.PriorName or WordExtractor.RevisionsOnlyName
            or WordExtractor.DirectRunVisibilityName or WordExtractor.AlternateVisibilityName
            or WordExtractor.DirectOutlineName => WordExtractor.CurrentName,
        OpenXmlSpreadsheetExtractor.PriorName or OpenXmlSpreadsheetExtractor.SheetVisibilityOnlyName
            or OpenXmlSpreadsheetExtractor.AnchoredCellsName
            or OpenXmlSpreadsheetExtractor.CellVisibilityName
            or OpenXmlSpreadsheetExtractor.DirectTextVisibilityName => OpenXmlSpreadsheetExtractor.CurrentName,
        LegacyPptExtractor.PriorName => LegacyPptExtractor.CurrentName,
        PriorEmlExtractor or EmailExtractor.PriorAttachmentName or EmailExtractor.PriorMultipartBoundaryName
            or EmailExtractor.PriorBoundaryLineName => EmailExtractor.CurrentName,
        PriorMsgExtractor or MsgExtractor.PriorAttachmentName => MsgExtractor.CurrentName,
        _ => ArchiveExtractor.IsWithheldVersion(extractor) ? ArchiveExtractor.CurrentName : null
    };

    private static void EnsureSearchableFilesView(SqliteConnection c)
    {
        // Previous Office and container extractors can include removed revisions
        // or non-visible slide and sheet text. Old rows lack proof of current text.
        // Change retrieval eligibility, not stored content or source settings.
        const string sql = "CREATE VIEW kn_searchable_files AS SELECT f.* FROM kn_files f WHERE (f.extractor IS NULL OR f.extractor NOT IN ("
            + PriorArchiveExtractorsSql + ", " + PriorPresentationExtractorsSql + ", " + PriorWordExtractorsSql + ", " + PriorWorkbookExtractorsSql + ", " + PriorRtfExtractorSql + "))"
            + " AND NOT (" + WithheldArchiveProjectionSql + ")";
        const string currentViewQuery = "SELECT sql FROM sqlite_master WHERE type='view' AND name='kn_searchable_files';";
        string? previous = Scalar(c, currentViewQuery) as string;
        if (string.Equals(previous, sql, StringComparison.Ordinal)) return;

        // CREATE VIEW IF NOT EXISTS would leave the old filter on actual upgraded databases.
        // SQLite DDL and the vector eligibility revision are published together.
        using SqliteTransaction tx = c.BeginTransaction();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx;
        // An independent opener may have completed the same upgrade before we acquired the write lock.
        cmd.CommandText = currentViewQuery;
        previous = cmd.ExecuteScalar() as string;
        if (string.Equals(previous, sql, StringComparison.Ordinal))
        {
            tx.Commit();
            return;
        }
        cmd.CommandText = "DROP VIEW IF EXISTS kn_searchable_files";
        cmd.ExecuteNonQuery();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
        if (previous is not null)
        {
            cmd.CommandText = "UPDATE kn_vector_revision SET revision=revision+1 WHERE id=1";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] parameters)
    {
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, string sql, params (string, object?)[] parameters)
    {
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteScalar();
    }

    // SQLITE_FULL (13), Windows ERROR_DISK_FULL (112) and ERROR_HANDLE_DISK_FULL (39).
    // Do not classify generic IO, permissions, a locked database or an arbitrary message as full.
    internal static bool IsIndexDiskFull(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteErrorCode: 13 }) return true;
            if (current is IOException &&
                current.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027))
                return true;
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------------------ indexing

    public Task<IndexProgress> IndexFolderAsync(string sourceId, string folder, IProgress<IndexProgress>? progress = null,
        IndexControl? control = null, CancellationToken ct = default) =>
        IndexFolderCoreAsync(sourceId, folder, progress, control, isWatchedRefresh: false, ct);

    internal Task<IndexProgress> IndexWatchedFolderAsync(string sourceId, string folder, IProgress<IndexProgress>? progress = null,
        IndexControl? control = null, CancellationToken ct = default) =>
        IndexFolderCoreAsync(sourceId, folder, progress, control, isWatchedRefresh: true, ct);

    internal sealed record ProblemRun(string Registration, long ResetGeneration, Guid Revision);

    internal Task<IndexProgress> IndexFolderWithProblemReviewAsync(string sourceId, string folder, IProgress<IndexProgress> progress,
        IndexControl control, bool isWatchedRefresh, CancellationToken ct, ProblemRun run,
        IReadOnlySet<string>? watchedFilePaths = null) =>
        IndexFolderCoreAsync(sourceId, folder, progress, control, isWatchedRefresh, ct, run, watchedFilePaths);

    private async Task<IndexProgress> IndexFolderCoreAsync(string sourceId, string folder, IProgress<IndexProgress>? progress,
        IndexControl? control, bool isWatchedRefresh, CancellationToken ct, ProblemRun? problemRun = null,
        IReadOnlySet<string>? watchedFilePaths = null)
    {
        int seen = 0, indexed = 0, unchanged = 0, metaOnly = 0, failed = 0, skipped = 0, removed = 0, renamed = 0, dupes = 0;
        IndexProgress Snap(string state, string? current = null) =>
            new(state, seen, indexed, unchanged, metaOnly, failed, skipped, removed, renamed, dupes, current);
        Action<bool>? reportPause = progress == null ? null : paused => progress.Report(Snap(paused ? "paused" : "running"));
        Task Checkpoint()
        {
            ct.ThrowIfCancellationRequested();
            return control?.WaitIfPausedAsync(ct, reportPause) ?? Task.CompletedTask;
        }

        await Checkpoint().ConfigureAwait(false);
        EnsureSchema();
        string root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Folder not found.");

        KnowledgeResourcePlan? plan = _options.Plan;
        long maxFileBytes = plan == null ? _options.MaxFileBytes : Math.Min(_options.MaxFileBytes, plan.MaxFileBytes);
        ExtractionLimits limits = plan == null ? _options.Limits : _options.Limits with { MaxCharacters = Math.Min(_options.Limits.MaxCharacters, plan.MaxCharacters) };
        ThreadPriority priority = plan?.WorkerPriority ?? ThreadPriority.Normal;
        var memory = plan == null ? null : new MemoryBudgetGuard(plan.ManagedMemoryBudgetBytes);
        var skippedByPolicy = new List<(string rel, string reason)>();
        var failedDirs = new List<string>();
        var unclassifiedEntries = new Dictionary<string, bool>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var onDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        await WalkAsync(root, root, files, failedDirs, unclassifiedEntries, skippedByPolicy, Checkpoint).ConfigureAwait(false);
        foreach (string f in files) onDisk.Add(f);
        var unreadableDirectories = new HashSet<string>(failedDirs.Select(Path.TrimEndingDirectorySeparator),
            StringComparer.OrdinalIgnoreCase);

        await Checkpoint().ConfigureAwait(false);
        // A stopped or interrupted traversal must not replace the previous diagnostic
        // snapshot with only the files reached so far. Document checkpoints are independent.
        var problems = new List<IndexFileProblem>();
        void AddProblem(string rel, string kind, string reason) => problems.Add(new(rel, kind, reason));
        void RecordProjectionProblems(string file, ProjectionDiagnostic projection)
        {
            string rel = Rel(root, file);
            if (projection.PagedPdf)
            {
                if (projection.EmptyPdfPages > 0) AddProblem(rel, "partial", PdfPartialWarning(projection.EmptyPdfPages));
                return;
            }
            if (projection.Note is { } note) AddProblem(rel, projection.MetadataOnly ? "metadata-only" : "partial", note);
            if (projection.Truncated) AddProblem(rel, "truncated", ProjectionTruncatedWarning);
        }
        foreach (string dir in failedDirs) AddProblem(Rel(root, dir), "folder", "Folder is not accessible; any affected search results are from the previous index.");
        // Entry names have not passed the hidden/sensitive policy. Keep them private
        // to this scan and report at most one source-level problem for each class.
        int unavailable = 0, denied = 0;
        foreach (bool accessDenied in unclassifiedEntries.Values)
        {
            if ((unavailable + denied) % 32 == 0) await Checkpoint().ConfigureAwait(false);
            if (accessDenied) denied++; else unavailable++;
        }
        failed += denied + unavailable;
        if (denied > 0)
            AddProblem(".", "access", "Access to some entry metadata was denied; any affected search results are from the previous index.");
        if (unavailable > 0)
            AddProblem(".", "io", "Some entry metadata could not be read; any affected search results are from the previous index.");
        foreach ((string rel, string reason) in skippedByPolicy) { skipped++; AddProblem(rel, "skipped(policy)", reason); }

        foreach (string file in files)
        {
            await Checkpoint().ConfigureAwait(false);
            seen++;
            progress?.Report(Snap("running", Path.GetFileName(file)));
            int fixedPause = plan?.ThrottleMilliseconds ?? _options.ThrottleMilliseconds;
            if (fixedPause > 0) await Task.Delay(fixedPause, ct).ConfigureAwait(false);
            if (memory != null) await memory.WaitForHeadroomAsync(ct).ConfigureAwait(false);
            await Checkpoint().ConfigureAwait(false);
            long workStart = Stopwatch.GetTimestamp();

            FileInfo info;
            try { info = new FileInfo(file); if (!info.Exists) { skipped++; continue; } }
            catch (Exception) { failed++; AddProblem(Rel(root, file), "access", "File is not accessible."); continue; }
            // Large text-layer PDFs use bounded page staging even under the Eco
            // profile. The 2 GiB hard cap still prevents unbounded structured input.
            bool largePdf = IsLargePdf(file, info, _options.LargePdfPageThreshold);
            long admittedFileBytes = largePdf ? Math.Max(maxFileBytes, 2L << 30) : maxFileBytes;
            if (info.Length > admittedFileBytes) { skipped++; AddProblem(Rel(root, file), "skipped", "Larger than the configured size limit."); continue; }

            long ticks = info.LastWriteTimeUtc.Ticks;
            (long id, long size, long mtime, string hash, bool ocrMode, string extractor, bool failed, bool textProjection, bool previousIndexedVersion, bool oldArchiveProjection, ProjectionDiagnostic diagnostic, bool oldDelimitedLabel, string? legacyTxtLabel)? existing = Lookup(sourceId, file);
            bool delimitedPath = Path.GetExtension(file).ToLowerInvariant() is ".csv" or ".tsv" or ".tab" or ".psv";
            bool warmDelimitedNameMismatch = delimitedPath && existing is { oldDelimitedLabel: true };
            bool imageOcrPath = ImageOcrExtractor.IsImagePath(file);
            bool ocrMode = limits.Ocr != null && (imageOcrPath
                || Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase));
            // Older indexes could record a text-bearing image as OCR-off for some
            // supported extensions. A surviving text projection is not reusable with OCR off.
            bool NeedsOcrRefresh(bool recordedMode, bool hasText) =>
                recordedMode != ocrMode || (!ocrMode && imageOcrPath && hasText);
            Task<IOcrEngine?>? availability = null;
            async Task<bool> CanRecoverPdfOcr(bool recordedMode, ProjectionDiagnostic diagnostic, bool sameObservedPath)
            {
                if (!largePdf || !ocrMode || !recordedMode || !diagnostic.PagedPdf
                    || diagnostic.EmptyPdfPages <= 0 || diagnostic.PdfOcrAvailable) return false;
                long now = DateTime.UtcNow.Ticks;
                if (isWatchedRefresh && sameObservedPath && diagnostic.PdfOcrLastUnimprovedTicks > 0
                    && diagnostic.PdfOcrLastUnimprovedTicks <= now
                    && now - diagnostic.PdfOcrLastUnimprovedTicks < TimeSpan.TicksPerMinute * 30)
                    return false;
                availability ??= LowPriorityRunner.Run(() => ObserveLargePdfOcr(limits.Ocr, ct), priority, ct);
                return await availability.ConfigureAwait(false) is not null;
            }

            bool recoverPdfOcr = existing is { failed: false } recovering
                && await CanRecoverPdfOcr(recovering.ocrMode, recovering.diagnostic, sameObservedPath: true).ConfigureAwait(false);
            string? withheldTarget = VisibilityRefreshTarget(existing?.extractor, existing?.oldArchiveProjection == true);
            bool additiveExisting = withheldTarget == null && existing is { failed: false } &&
                ArchiveExtractor.NeedsAdditiveLegacyRefresh(existing?.extractor, file, info.Length, limits, ct);
            bool refreshMarkdown = existing is { extractor: MarkdownExtractor.PriorName, textProjection: true, failed: false }
                && MarkdownExtractor.IsPath(file);
            // The previous Word projection remains useful and visible. Revisit
            // unchanged bytes only on an explicit source scan, not watcher churn.
            bool refreshWordControls = !isWatchedRefresh && existing is { extractor: WordExtractor.BlockControlName, failed: false }
                && Path.GetExtension(file).ToLowerInvariant() is ".docx" or ".docm";
            // A failed decode is an observation, not a successfully reusable projection.
            // Retrying must re-open it even when the file metadata and digest still match.
            bool refreshParser = existing is { } old
                && (recoverPdfOcr || old.failed || NeedsOcrRefresh(old.ocrMode, old.textProjection) || (largePdf && old.extractor != "pdf-paged") || withheldTarget != null || additiveExisting || refreshMarkdown || refreshWordControls);
            // The watcher never names a file to open: 'file' has already passed
            // this run's normal enumeration and policy. A bounded exact event
            // only defeats the size/time shortcut; the normal hash, parser and
            // commit/recheck pipeline decide whether the projection changed.
            bool watchedContentHint = isWatchedRefresh && problemRun is not null && watchedFilePaths?.Contains(file) == true;
            if (!watchedContentHint && existing is { } e && e.size == info.Length && e.mtime == ticks
                && !e.previousIndexedVersion && !refreshParser && !warmDelimitedNameMismatch && e.legacyTxtLabel == null)
            {
                RecordProjectionProblems(file, e.diagnostic);
                unchanged++;
                continue;
            }

            string hash;
            try { hash = await HashAsync(file, ct, control == null ? null : Checkpoint, InitialHashReadForTests).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                failed++;
                if (existing is { failed: false } prior)
                {
                    MarkPreviousIndexedVersion(prior.id);
                    AddProblem(Rel(root, file), "access",
                        "File could not be read (in use or no permission). Any search results are from the previous index; retry this source.");
                }
                else AddProblem(Rel(root, file), "access", "File could not be read (in use or no permission).");
                continue;
            }

            await Checkpoint().ConfigureAwait(false);
            if (existing is { legacyTxtLabel: { } oldLabel } legacy && legacy.hash == hash)
            {
                ExtractedDocument? projection = await ReplaceLegacyTextCsvAsync(sourceId, legacy.id, file, oldLabel,
                    info.Length, ticks, hash, limits, priority, Checkpoint, ct).ConfigureAwait(false);
                if (projection == null)
                {
                    MarkPreviousIndexedVersion(legacy.id, sourceId, file, hash);
                    failed++;
                    AddProblem(Rel(root, file), "changed", "Could not verify the replacement table projection. Search results are from the previous index; retry this source.");
                }
                else
                {
                    indexed++;
                    RecordProjectionProblems(file, new(projection.Note, false, projection.Truncated, false, 0));
                }
                continue;
            }
            if (existing is { } same && same.hash == hash && !refreshParser)
            {
                if (warmDelimitedNameMismatch)
                {
                    if (!await RebindDelimitedCitationAsync(sourceId, same.id, file, file, info.Length, ticks, hash,
                        clearPrevious: true, Checkpoint, ct).ConfigureAwait(false))
                    {
                        MarkPreviousIndexedVersion(same.id, sourceId, file, hash);
                        failed++;
                        AddProblem(Rel(root, file), "changed", "Could not verify the renamed table citation. Retry this source.");
                        continue;
                    }
                }
                else Touch(same.id, info.Length, ticks);
                RecordProjectionProblems(file, same.diagnostic);
                unchanged++;
                continue;
            }

            // Same bytes under another path: a rename if the old path is gone, a duplicate otherwise.
            (long id, string path, string extractor, bool failed, bool oldArchiveProjection, bool previousIndexedVersion, ProjectionDiagnostic diagnostic, bool ocrMode, bool textProjection)? twin = FindByHash(sourceId, hash, file, allowPriorDelimiter: existing == null);
            long? duplicateOf = null;
            string? mode = DelimitedDelimiterMode(file);
            string? twinMode = twin is { } delimiterTwin ? DelimitedDelimiterMode(delimiterTwin.path) : null;
            bool incompatibleDelimitedTwin = mode != twinMode && (mode is not null || twinMode is not null);
            string? twinRefreshTarget = incompatibleDelimitedTwin ? null
                : VisibilityRefreshTarget(twin?.extractor, twin?.oldArchiveProjection == true);
            if (existing == null) withheldTarget = twinRefreshTarget;
            bool additiveTwin = existing == null && !incompatibleDelimitedTwin && twinRefreshTarget == null && twin is { failed: false } &&
                ArchiveExtractor.NeedsAdditiveLegacyRefresh(twin?.extractor, file, info.Length, limits, ct);
            // A digest match is not a move without positive absence evidence for the
            // original path. File.Exists alone also returns false on denied access.
            bool confirmedTwinMove = existing == null && twin is { } candidate
                && !IsIncompleteObservation(candidate.path, unreadableDirectories, failedDirs, unclassifiedEntries)
                && ((!onDisk.Contains(candidate.path) && IsConfirmedAbsent(candidate.path))
                    || (delimitedPath && candidate is { extractor: "csv", textProjection: true }
                        && IsConfirmedCaseOnlyDelimitedMove(candidate.path, file)));
            if (confirmedTwinMove && mode != null && twinMode != null && incompatibleDelimitedTwin
                && twin is { failed: false, extractor: "csv", textProjection: true } priorDelimited)
            {
                ExtractedDocument? fresh = await IndexChangedDelimiterAsync(
                    sourceId, file, info.Length, ticks, hash, limits, priority, Checkpoint, ct).ConfigureAwait(false);
                if (fresh == null)
                {
                    onDisk.Add(priorDelimited.path);
                    if (IsConfirmedAbsent(priorDelimited.path))
                        MarkPreviousIndexedVersion(priorDelimited.id, sourceId, priorDelimited.path, hash);
                    failed++;
                    AddProblem(Rel(root, file), "changed", "Could not verify the table under its new delimiter. Retry this source.");
                }
                else
                {
                    indexed++;
                    RecordProjectionProblems(file, new(fresh.Note, false, fresh.Truncated, false, 0));
                }
                continue;
            }

            var movedAdditiveTwin = additiveTwin && confirmedTwinMove ? twin : null;
            if (confirmedTwinMove && twin is { failed: false, previousIndexedVersion: false } movedPdf
                && await CanRecoverPdfOcr(movedPdf.ocrMode, movedPdf.diagnostic, sameObservedPath: false).ConfigureAwait(false))
            {
                // The exact byte-identical rename is already proven. Keep the
                // old projection searchable under the live name during repair.
                Rename(movedPdf.id, file, info.Length, ticks);
                existing = Lookup(sourceId, file);
                recoverPdfOcr = existing?.id == movedPdf.id;
                twin = null;
            }
            if (twin is { failed: false } t && twinRefreshTarget == null && !additiveTwin && !incompatibleDelimitedTwin
                && imageOcrPath == ImageOcrExtractor.IsImagePath(t.path)
                && !NeedsOcrRefresh(t.ocrMode, t.textProjection))
            {
                if (confirmedTwinMove)
                {
                    if (delimitedPath && t.extractor == "csv" && t.textProjection
                        && !string.Equals(Path.GetFileName(t.path), Path.GetFileName(file), StringComparison.Ordinal))
                    {
                        if (!await RebindDelimitedCitationAsync(sourceId, t.id, t.path, file, info.Length, ticks, hash,
                            clearPrevious: false, Checkpoint, ct).ConfigureAwait(false))
                        {
                            // Keep the old citation only at its former path and visibly as previous.
                            // A raced or ambiguous move must not re-home it to the new table.
                            onDisk.Add(t.path);
                            MarkPreviousIndexedVersion(t.id, sourceId, t.path, hash);
                            failed++;
                            AddProblem(Rel(root, file), "changed", "Could not verify the renamed table citation. Retry this source.");
                            continue;
                        }
                    }
                    else if (t is { extractor: "text", textProjection: true }
                        && string.Equals(Path.GetExtension(file), ".txt", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(Path.GetFileName(t.path), Path.GetFileName(file), StringComparison.Ordinal))
                    {
                        if (!await RebindMovedPlainTextFilenameAsync(sourceId, t.id, t.path, file, info.Length, ticks, hash,
                            Checkpoint, ct).ConfigureAwait(false))
                        {
                            onDisk.Add(t.path);
                            MarkPreviousIndexedVersion(t.id, sourceId, t.path, hash);
                            failed++;
                            AddProblem(Rel(root, file), "changed", "Could not verify the renamed text citation. Retry this source.");
                            continue;
                        }
                    }
                    else Rename(t.id, file, info.Length, ticks);
                    if (!t.previousIndexedVersion) RecordProjectionProblems(file, t.diagnostic);
                    renamed++;
                    continue;
                }
                duplicateOf = t.id;
                dupes++;
            }

            if (largePdf && withheldTarget == null)
            {
                try
                {
                    int? previousEmptyPages = recoverPdfOcr && existing is { } previous && previous.hash == hash
                        ? previous.diagnostic.EmptyPdfPages : null;
                    IOcrEngine? observedOcr = availability is null ? null : await availability.ConfigureAwait(false);
                    LargePdfIndexResult result = await LowPriorityRunner.Run(
                        () => IndexLargePdf(sourceId, file, info, ticks, hash, duplicateOf, existing?.id,
                            control, progress, Snap, limits, ocrMode, observedOcr, previousEmptyPages, ct), priority, ct).ConfigureAwait(false);
                    if (result.Promoted) indexed++;
                    else unchanged++;
                    if (result.EmptyPages > 0)
                        AddProblem(Rel(root, file), "partial", PdfPartialWarning(result.EmptyPages));
                }
                catch (OperationCanceledException) { throw; }
                // A full index volume is a job-level failure, not a bad document.
                // Do not attempt another SQLite write to record a problem or continue to deletion.
                catch (Exception ex) when (!IsIndexDiskFull(ex))
                {
                    failed++;
                    AddProblem(Rel(root, file), "failed",
                        "Large PDF indexing failed: " + ex.GetType().Name
                        + ". The last checkpoint is retained; retry this source to resume.");
                }
                continue;
            }
            // Keep a read lease for this additive replacement. The original
            // indexing hash and the later parser may otherwise observe a different
            // ordinary version that must not replace the old safe SQLite row.
            FileStream? TryHoldWordSource()
            {
                if (!refreshWordControls || info.Length > limits.MaxStructuredFileBytes) return null;
                try { return File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            }
            using FileStream? wordSource = TryHoldWordSource();
            ExtractedDocument doc = refreshWordControls && wordSource is null
                ? StructuredDocumentExtractor.Failed(file, "Could not hold the Word source.", WordExtractor.CurrentName)
                : await LowPriorityRunner.Run(() => StructuredDocumentExtractor.Extract(file, limits, ct), priority, ct).ConfigureAwait(false);
            // A single decoder may finish after a pause; do not begin a new storage/embedding step
            // until it clears. No SQLite transaction or index lock is held while waiting.
            await Checkpoint().ConfigureAwait(false);
            // The independent source hash and extraction can observe different bytes
            // after an ordinary writer changes a file. Admit only the exact byte proof.
            if (doc.ProvenSnapshotSha256 is { } snapshot && !string.Equals(snapshot, hash, StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                AddProblem(Rel(root, file), "changed", "Document changed while being indexed; retry this source.");
                // Preserve either a private retry row or a previously safe row when a digest twin moved.
                if (existing == null && (withheldTarget != null || movedAdditiveTwin != null) && twin is { } changedTwin)
                    onDisk.Add(changedTwin.path);
                continue;
            }

            if ((additiveExisting || additiveTwin) && (doc.Tier == DocumentTier.Failed || doc.Extractor != ArchiveExtractor.CurrentName))
            {
                // An additive rescan cannot delete an older safe row when refreshing it fails.
                failed++;
                AddProblem(Rel(root, file), "failed", doc.Note ?? "Could not refresh the archive.");
                if (movedAdditiveTwin is { } prior) onDisk.Add(prior.path);
                continue;
            }
            if (((additiveExisting && existing?.hash == hash) || movedAdditiveTwin != null)
                && doc.ProvenSnapshotSha256 == null)
            {
                // Same bytes but no newly proved slide batch (unsupported member or a smaller budget).
                // Retain the old safe projection and retry only on a later explicit scan.
                if (movedAdditiveTwin is { } prior) onDisk.Add(prior.path);
                unchanged++;
                continue;
            }

            if (refreshMarkdown && (doc.Tier != DocumentTier.Structured || doc.Truncated || doc.Extractor != MarkdownExtractor.CurrentName))
            {
                failed++;
                if (existing is { } prior && prior.hash != hash) MarkPreviousIndexedVersion(prior.id, sourceId, file, prior.hash);
                AddProblem(Rel(root, file), "failed", "Could not finish the Markdown citation rebuild. The last successful searchable projection was kept.");
                continue;
            }

            if (refreshWordControls)
            {
                bool sourceCurrent = false;
                if (wordSource is not null && doc.Tier != DocumentTier.Failed && !doc.Truncated && doc.Extractor == WordExtractor.CurrentName)
                {
                    try
                    {
                        sourceCurrent = wordSource.Length == info.Length
                            && string.Equals(await HashStreamAsync(wordSource, ct, Checkpoint, afterRead: null).ConfigureAwait(false),
                                hash, StringComparison.OrdinalIgnoreCase)
                            && wordSource.Length == info.Length
                            && new FileInfo(file) is { Exists: true } current && current.Length == info.Length
                            && current.LastWriteTimeUtc.Ticks == ticks;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                if (!sourceCurrent)
                {
                    failed++;
                    if (existing is { } prior && prior.hash != hash) MarkPreviousIndexedVersion(prior.id, sourceId, file, prior.hash);
                    AddProblem(Rel(root, file), "failed", "Could not finish the Word table-control rebuild. The last successful searchable projection was kept.");
                    continue;
                }
            }

            LegacyExtractorReplacement? replacement = existing switch
            {
                { extractor: RtfExtractor.PriorName } priorRtf when doc.Tier != DocumentTier.Failed && doc.Extractor == RtfExtractor.CurrentName
                    => new(RtfExtractor.PriorName, priorRtf.hash, RtfExtractor.CurrentName),
                { } priorMarkdown when refreshMarkdown
                    => new(MarkdownExtractor.PriorName, priorMarkdown.hash, MarkdownExtractor.CurrentName),
                { } priorWord when refreshWordControls
                    => new(WordExtractor.BlockControlName, priorWord.hash, WordExtractor.CurrentName),
                _ => null
            };
            if (replacement != null && !Store(sourceId, file, info, ticks, hash, doc, duplicateOf,
                existing!.Value.id, ocrMode, ct, priorExtractor: replacement))
            {
                failed++;
                AddProblem(Rel(root, file), "changed", "The prior document index row changed; retry this source.");
                continue;
            }

            if (doc.Tier == DocumentTier.Failed || (withheldTarget != null && doc.Extractor != withheldTarget))
            {
                failed++;
                if (withheldTarget == null && doc.Tier == DocumentTier.Failed && existing is { textProjection: true })
                {
                    // Leave the last successful projection and its original metadata intact.
                    // Comparing against that metadata also makes the next update retry a failed replacement.
                    MarkPreviousIndexedVersion(existing.Value.id);
                    AddProblem(Rel(root, file), "failed",
                        (doc.Note ?? "Could not be read.") + " Any searchable text is from the last successful version, not this update. Retry this source.");
                    continue;
                }
                AddProblem(Rel(root, file), "failed", doc.Note ?? "Could not be read.");
                // A failed or unversioned rescan cannot replace a withheld row or lose its refresh marker.
                if (withheldTarget != null)
                {
                    // A byte-identical moved source must not lose the private retry row during end-of-walk cleanup.
                    if (existing == null && twin is { } withheldTwin) onDisk.Add(withheldTwin.path);
                    continue;
                }
            }
            else
            {
                if (doc.Tier == DocumentTier.MetadataOnly) metaOnly++; else indexed++;
                RecordProjectionProblems(file, new(doc.Note, doc.Tier == DocumentTier.MetadataOnly, doc.Truncated, false, 0));
            }

            if (replacement == null)
                Store(sourceId, file, info, ticks, hash, doc, duplicateOf, existing?.id ?? movedAdditiveTwin?.id, ocrMode,
                    withheldTarget != null || additiveExisting || additiveTwin ? ct : CancellationToken.None);
            // Duty cycle: after real work, rest for (1/duty - 1) times as long, so a light PC stays responsive.
            if (plan is { DutyCycle: > 0 and < 1 })
            {
                double workedMs = Stopwatch.GetElapsedTime(workStart).TotalMilliseconds;
                int rest = (int)Math.Min(2000, workedMs * (1.0 / plan.DutyCycle - 1.0));
                if (rest > 0) await Task.Delay(rest, ct).ConfigureAwait(false);
            }
        }
        // Deleted files are removed after the walk so a rename is recognised first; an incomplete observation is not a deletion.
        await Checkpoint().ConfigureAwait(false);
        removed += RemoveMissing(sourceId, onDisk, unreadableDirectories, failedDirs, unclassifiedEntries);
        PublishProblems(sourceId, problems, ct, problemRun);
        IndexProgress final = Snap("done");
        progress?.Report(final);
        return final;
    }

    private async Task WalkAsync(string root, string dir, List<string> files, List<string> failedDirs,
        Dictionary<string, bool> unclassifiedEntries, List<(string rel, string reason)> policySkips, Func<Task> checkpoint)
    {
        const int CheckpointInterval = 32;
        await checkpoint().ConfigureAwait(false);
        var entries = new List<string>();
        // Retain the existing whole-directory read before classification: an enumeration
        // failure still protects all existing rows for that directory from cleanup.
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (entries.Count % CheckpointInterval == 0) await checkpoint().ConfigureAwait(false);
                entries.Add(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failedDirs.Add(dir);
            return;
        }
        for (int i = 0; i < entries.Count; i++)
        {
            if (i % CheckpointInterval == 0) await checkpoint().ConfigureAwait(false);
            string entry = entries[i];
            FileAttributes attributes;
            try { attributes = ReadEntryAttributes(entry); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // We saw this exact entry, but cannot tell whether it is a file or a folder.
                // Do not enter it or infer deletion from failed metadata (even if it raced away).
                unclassifiedEntries[entry] = ex is UnauthorizedAccessException;
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;           // never follow links out of the folder
            string name = Path.GetFileName(entry);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (_options.ExcludedFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                if (IsProtectedFolder(entry))
                { policySkips.Add((Rel(root, entry), "Skipped: PaRuX's own data folder.")); continue; }
                SensitiveFinding sensitiveDir = SensitivePathPolicy.EvaluateEntry(Rel(root, entry), true);
                if (sensitiveDir.Verdict == SensitiveVerdict.Blocked) { policySkips.Add((Rel(root, entry), sensitiveDir.Reason ?? "Skipped by policy.")); continue; }
                await WalkAsync(root, entry, files, failedDirs, unclassifiedEntries, policySkips, checkpoint).ConfigureAwait(false);
            }
            else
            {
                if (name.StartsWith("~$", StringComparison.Ordinal)) continue;       // Office lock files
                bool hiddenOrSystem = (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                // Classify known credential names by path even when the filesystem
                // already excludes hidden files. Never open those files to sniff content.
                SensitiveFinding sensitiveFile = SensitivePathPolicy.EvaluateEntry(Rel(root, entry), false,
                    hiddenOrSystem ? null : entry);
                if (sensitiveFile.Verdict == SensitiveVerdict.Blocked) { policySkips.Add((Rel(root, entry), sensitiveFile.Reason ?? "Skipped by policy.")); continue; }
                if (!hiddenOrSystem) files.Add(entry);
            }
        }
    }

    private bool IsProtectedFolder(string entry)
    {
        string normalizedEntry = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry));
        foreach (string f in _options.ProtectedFolders)
        {
            if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(f)), normalizedEntry, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path);

    private static async Task<string> HashAsync(string path, CancellationToken ct,
        Func<Task>? checkpoint, Action<int>? afterRead)
    {
        if (checkpoint != null) await checkpoint().ConfigureAwait(false);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, true);
        return await HashStreamAsync(stream, ct, checkpoint, afterRead).ConfigureAwait(false);
    }

    private static async Task<string> HashStreamAsync(Stream stream, CancellationToken ct,
        Func<Task>? checkpoint, Action<int>? afterRead)
    {
        if (checkpoint == null)
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));

        // A controlled indexing job must not keep reading a single large file
        // while manually paused or Gaming is active. Previously the whole first hash
        // ran between folder-level checkpoints. Keep exact SHA-256 and no partial publication.
        const int chunkBytes = 64 * 1024;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkBytes);
        try
        {
            while (true)
            {
                await checkpoint().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                int read = await stream.ReadAsync(buffer.AsMemory(0, chunkBytes), ct).ConfigureAwait(false);
                if (read == 0) return Convert.ToHexString(hash.GetHashAndReset());
                hash.AppendData(buffer, 0, read);
                afterRead?.Invoke(read);
            }
        }
        finally
        {
            // The buffer can contain private local documents. Do not return them to the shared pool.
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private void PublishProblems(string sourceId, IReadOnlyList<IndexFileProblem> problems, CancellationToken ct, ProblemRun? run)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection c = Open();
            using SqliteTransaction tx = c.BeginTransaction();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM kn_problems WHERE source_id=$s;";
            cmd.Parameters.AddWithValue("$s", sourceId);
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO kn_problems(source_id,rel_path,kind,reason) VALUES($s,$p,$k,$r);";
            SqliteParameter path = cmd.Parameters.Add("$p", SqliteType.Text);
            SqliteParameter kind = cmd.Parameters.Add("$k", SqliteType.Text);
            SqliteParameter reason = cmd.Parameters.Add("$r", SqliteType.Text);
            foreach (IndexFileProblem problem in problems)
            {
                ct.ThrowIfCancellationRequested();
                path.Value = problem.RelativePath;
                kind.Value = problem.Kind;
                reason.Value = problem.Reason;
                cmd.ExecuteNonQuery();
            }
            using (SqliteCommand witness = c.CreateCommand())
            {
                witness.Transaction = tx;
                witness.Parameters.AddWithValue("$s", sourceId);
                witness.CommandText = "DELETE FROM kn_problem_runs WHERE source_id=$s;";
                witness.ExecuteNonQuery();
                if (run is not null)
                {
                    witness.CommandText = "INSERT INTO kn_problem_runs(source_id,registration,reset_generation,run_revision) VALUES($s,$reg,$reset,$run);";
                    witness.Parameters.AddWithValue("$reg", run.Registration);
                    witness.Parameters.AddWithValue("$reset", run.ResetGeneration);
                    witness.Parameters.AddWithValue("$run", run.Revision.ToString("D"));
                    witness.ExecuteNonQuery();
                }
            }
            ct.ThrowIfCancellationRequested();
            tx.Commit();
        }
    }

    // Old cross-extension moves changed only the row's path/name. Restrict
    // this repair to plain TXT text projections with a canonical synthetic
    // .txt filename witness under an actual .csv row; unknown fallbacks stay untouched.
    private const string LegacyTxtCsvLabelSql = @"CASE WHEN f.extractor='text' AND f.tier='Text'
  AND LOWER(SUBSTR(f.name,-4))='.csv' THEN (
    SELECT k.text FROM kn_chunks k WHERE k.file_id=f.id AND k.ord=0 AND k.heading='file name'
      AND k.page IS NULL AND k.sheet IS NULL AND k.cell_range IS NULL AND k.slide IS NULL
      AND k.archive_member_path IS NULL AND k.embedding IS NULL AND k.char_offset=0
      AND SUBSTR(k.text,1,6)='File: ' AND LENGTH(k.text)>10 AND LOWER(SUBSTR(k.text,-4))='.txt'
      AND INSTR(SUBSTR(k.text,7),'/')=0 AND INSTR(SUBSTR(k.text,7),CHAR(92))=0
      AND INSTR(k.text,CHAR(0))=0 AND (SELECT COUNT(*) FROM kn_chunks h WHERE h.file_id=f.id AND h.ord=0)=1
      LIMIT 1) END";

    private (long id, long size, long mtime, string hash, bool ocrMode, string extractor, bool failed, bool textProjection, bool previousIndexedVersion, bool oldArchiveProjection, ProjectionDiagnostic diagnostic, bool oldDelimitedLabel, string? legacyTxtLabel)? Lookup(string sourceId, string path)
    {
        lock (_gate)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            // Inspect the single synthetic label in the same lookup. The
            // CASE avoids another read for unrelated extractors; healthy CSVs
            // need no extra connection, hash or body walk.
            const string oldDelimitedLabel = @"CASE WHEN f.extractor='csv' AND f.tier IN ('Structured','Text') THEN
COALESCE((SELECT SUBSTR(k.text,1,6)='File: ' AND k.text<>'File: ' || $name FROM kn_chunks k
  WHERE k.file_id=f.id AND k.ord=0 AND k.heading='file name' LIMIT 1),0) ELSE 0 END";
            cmd.CommandText = "SELECT id,size,mtime_ticks,hash,ocr_mode,extractor,tier,previous_indexed_version, "
                + WithheldArchiveProjectionSql + ",note,projection_truncated,pdf_empty_pages,pdf_ocr_available,pdf_ocr_last_unimproved_ticks,"
                + oldDelimitedLabel + ", CASE WHEN f.name=$name THEN " + LegacyTxtCsvLabelSql
                + " END FROM kn_files f WHERE source_id=$s AND path=$p;";
            cmd.Parameters.AddWithValue("$s", sourceId); cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$name", Path.GetFileName(path));
            using SqliteDataReader r = cmd.ExecuteReader();
            return r.Read() ? (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetInt32(4) != 0,
                r.IsDBNull(5) ? string.Empty : r.GetString(5), r.GetString(6) == nameof(DocumentTier.Failed),
                r.GetString(6) is nameof(DocumentTier.Structured) or nameof(DocumentTier.Text), r.GetInt64(7) != 0, r.GetInt64(8) != 0,
                ReadProjectionDiagnostic(r, 5, 6, 9), r.GetInt64(14) != 0, r.IsDBNull(15) ? null : r.GetString(15)) : null;
        }
    }

    private static void RegisterProjectionExtensionComparison(SqliteConnection connection) =>
        connection.CreateFunction<string, string, bool>("kn_same_projection_extension",
            (first, second) => string.Equals(Path.GetExtension(first), Path.GetExtension(second),
                StringComparison.OrdinalIgnoreCase), isDeterministic: true);

    private (long id, string path, string extractor, bool failed, bool oldArchiveProjection, bool previousIndexedVersion, ProjectionDiagnostic diagnostic, bool ocrMode, bool textProjection)? FindByHash(string sourceId, string hash, string excludePath, bool allowPriorDelimiter)
    {
        lock (_gate)
        {
            using SqliteConnection c = Open();
            c.CreateFunction<string, string, int>("kn_twin_projection_priority", (first, second) =>
            {
                if (string.Equals(Path.GetExtension(first), Path.GetExtension(second), StringComparison.OrdinalIgnoreCase))
                    return 2;
                return (DelimitedDelimiterMode(first), DelimitedDelimiterMode(second)) switch
                {
                    (string a, string b) when a == b => 2,
                    (string, string) => 1,
                    _ => 0
                };
            }, isDeterministic: true);
            using SqliteCommand cmd = c.CreateCommand();
            // The package suffix can change interpretation, including presentation
            // visibility. A ZIP or differently typed ODF cannot witness this projection.
            const string twinFormat = " AND (($odfExtension IS NULL AND (f.extractor IS NULL OR f.extractor NOT IN ($odfPrior,$odfCurrent)))"
                + " OR ($odfExtension IS NOT NULL AND f.extractor IN ($odfPrior,$odfCurrent) AND LOWER(SUBSTR(f.name,-4))=$odfExtension))";
            const string projection = "SELECT id,path,extractor,tier, " + WithheldArchiveProjectionSql
                + ",previous_indexed_version,note,projection_truncated,pdf_empty_pages,pdf_ocr_available,pdf_ocr_last_unimproved_ticks,ocr_mode"
                + " FROM kn_files f WHERE source_id=$s AND hash=$h AND path<>$p" + twinFormat
                + " AND (" + LegacyTxtCsvLabelSql + ") IS NULL";
            cmd.CommandText = projection + " AND kn_twin_projection_priority(f.name,$name)=2 ORDER BY id LIMIT 1;";
            cmd.Parameters.AddWithValue("$s", sourceId); cmd.Parameters.AddWithValue("$h", hash); cmd.Parameters.AddWithValue("$p", excludePath);
            cmd.Parameters.AddWithValue("$name", Path.GetFileName(excludePath));
            cmd.Parameters.AddWithValue("$odfPrior", OpenDocumentExtractor.PriorName);
            cmd.Parameters.AddWithValue("$odfCurrent", OpenDocumentExtractor.CurrentName);
            cmd.Parameters.AddWithValue("$odfExtension", OpenDocumentExtractor.IsPath(excludePath)
                ? Path.GetExtension(excludePath).ToLowerInvariant() : DBNull.Value);

            using (SqliteDataReader equivalent = cmd.ExecuteReader())
                if (equivalent.Read()) return ReadRow(equivalent);

            if (!allowPriorDelimiter || DelimitedDelimiterMode(excludePath) is null) return null;
            // A different-format prior is evidence for retention only when
            // there is exactly one candidate, never whichever ID sorts first.
            cmd.CommandText = projection
                + " AND f.extractor='csv' AND kn_twin_projection_priority(f.name,$name)=1 ORDER BY id LIMIT 2;";
            using SqliteDataReader prior = cmd.ExecuteReader();
            if (!prior.Read()) return null;
            var first = ReadRow(prior);
            return prior.Read() ? null : first;

            static (long, string, string, bool, bool, bool, ProjectionDiagnostic, bool, bool) ReadRow(SqliteDataReader r) =>
                (r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? string.Empty : r.GetString(2), r.GetString(3) == nameof(DocumentTier.Failed),
                    r.GetInt64(4) != 0, r.GetInt64(5) != 0, ReadProjectionDiagnostic(r, 2, 3, 6), r.GetInt32(11) != 0,
                    r.GetString(3) is nameof(DocumentTier.Structured) or nameof(DocumentTier.Text));
        }
    }

    private const string ProjectionTruncatedWarning = "Read up to the configured limit; the rest is not indexed.";
    private const string LegacyPdfNotePrefix = "PDF indexed across ";
    private const string LegacyPdfNoteMiddle = " pages, but ";
    private const string LegacyPdfNoteSuffix = " page(s) have no readable text even after available opt-in OCR."
        + " Those pages are NOT searchable; no technical conclusion is inferred from them.";

    private readonly record struct ProjectionDiagnostic(string? Note, bool MetadataOnly, bool Truncated, bool PagedPdf, int EmptyPdfPages, bool PdfOcrAvailable = false, long PdfOcrLastUnimprovedTicks = 0);

    private static string PdfPartialWarning(int emptyPages) =>
        emptyPages.ToString(CultureInfo.InvariantCulture) + " PDF page(s) have no extracted or successfully recognised OCR text."
        + " They are NOT searchable; review OCR configuration and source scans.";

    private static ProjectionDiagnostic ReadProjectionDiagnostic(SqliteDataReader row, int extractorColumn, int tierColumn, int noteColumn)
    {
        if (row.GetString(tierColumn) == nameof(DocumentTier.Failed)) return default;
        string? note = row.IsDBNull(noteColumn) ? null : row.GetString(noteColumn);
        if (!row.IsDBNull(extractorColumn) && row.GetString(extractorColumn) == "pdf-paged")
        {
            long count = row.IsDBNull(noteColumn + 2) ? ReadLegacyPdfEmptyPages(note) : row.GetInt64(noteColumn + 2);
            return new(null, false, false, true, count is > 0 and <= int.MaxValue ? (int)count : 0,
                !row.IsDBNull(noteColumn + 3) && row.GetInt64(noteColumn + 3) == 1,
                row.IsDBNull(noteColumn + 4) ? 0 : row.GetInt64(noteColumn + 4));
        }
        // Old rows did not record truncation. A note or an old scan's warning alone cannot prove it.
        bool truncated = !row.IsDBNull(noteColumn + 1) && row.GetInt64(noteColumn + 1) == 1;
        return new(note, row.GetString(tierColumn) == nameof(DocumentTier.MetadataOnly), truncated, false, 0, false);
    }

    private static int ReadLegacyPdfEmptyPages(string? note)
    {
        // Only this exact historical producer format can recover a pre-upgrade count.
        if (note is null || note.Length > 256
            || note.Length <= LegacyPdfNotePrefix.Length + LegacyPdfNoteMiddle.Length + LegacyPdfNoteSuffix.Length
            || !note.StartsWith(LegacyPdfNotePrefix, StringComparison.Ordinal)
            || !note.EndsWith(LegacyPdfNoteSuffix, StringComparison.Ordinal)) return 0;
        ReadOnlySpan<char> counts = note.AsSpan(LegacyPdfNotePrefix.Length,
            note.Length - LegacyPdfNotePrefix.Length - LegacyPdfNoteSuffix.Length);
        int middle = counts.IndexOf(LegacyPdfNoteMiddle, StringComparison.Ordinal);
        if (middle <= 0) return 0;
        ReadOnlySpan<char> totalText = counts[..middle];
        ReadOnlySpan<char> emptyText = counts[(middle + LegacyPdfNoteMiddle.Length)..];
        if (!int.TryParse(totalText, NumberStyles.None, CultureInfo.InvariantCulture, out int total)
            || !int.TryParse(emptyText, NumberStyles.None, CultureInfo.InvariantCulture, out int empty)
            || empty <= 0 || empty > total
            || !totalText.SequenceEqual(total.ToString(CultureInfo.InvariantCulture))
            || !emptyText.SequenceEqual(empty.ToString(CultureInfo.InvariantCulture))) return 0;
        return empty;
    }

    private void MarkPreviousIndexedVersion(long id)
    {
        lock (_gate)
        {
            using SqliteConnection c = Open();
            Exec(c, "UPDATE kn_files SET previous_indexed_version=1 WHERE id=$i AND previous_indexed_version=0;", ("$i", id));
        }
    }

    private void MarkPreviousIndexedVersion(long id, string sourceId, string path, string hash)
    {
        lock (_gate)
        {
            using SqliteConnection c = Open();
            Exec(c, "UPDATE kn_files SET previous_indexed_version=1 WHERE id=$i AND source_id=$s AND path=$p AND hash=$h AND previous_indexed_version=0;",
                ("$i", id), ("$s", sourceId), ("$p", path), ("$h", hash));
        }
    }

    private void Touch(long id, long size, long ticks)
    {
        lock (_gate) { using SqliteConnection c = Open(); Exec(c, "UPDATE kn_files SET size=$z, mtime_ticks=$m, previous_indexed_version=0 WHERE id=$i;", ("$z", size), ("$m", ticks), ("$i", id)); }
    }

    private void Rename(long id, string newPath, long size, long ticks)
    {
        lock (_gate)
        {
            using SqliteConnection c = Open();
            Exec(c, "UPDATE kn_files SET path=$p, name=$n, size=$z, mtime_ticks=$m, pdf_ocr_last_unimproved_ticks=NULL WHERE id=$i;",
                ("$p", newPath), ("$n", Path.GetFileName(newPath)), ("$z", size), ("$m", ticks), ("$i", id));
        }
    }

    private async Task<bool> RebindMovedPlainTextFilenameAsync(string sourceId, long id, string oldPath, string path,
        long size, long ticks, string expectedHash, Func<Task> checkpoint, CancellationToken ct)
    {
        if (!string.Equals(Path.GetExtension(oldPath), ".txt", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase)) return false;
        string oldName = Path.GetFileName(oldPath), name = Path.GetFileName(path);
        if (oldName == name) return false;
        var observed = new FileInfo(path);
        const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
        const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
        const FileAttributes unsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline
            | FileAttributes.Device | RecallOnOpen | RecallOnDataAccess;
        bool OrdinaryPath()
        {
            for (string? item = path; item != null; item = Path.GetDirectoryName(item))
            {
                ct.ThrowIfCancellationRequested();
                if ((File.GetAttributes(item) & unsafeAttributes) != 0) return false;
            }
            return true;
        }

        try
        {
            if (!OrdinaryPath()) return false;
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            bool StillObserved()
            {
                observed.Refresh();
                return observed.Exists && observed.Length == size && observed.LastWriteTimeUtc.Ticks == ticks
                    && OrdinaryPath()
                    && file.Length == size && File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks == ticks
                    && IsConfirmedAbsent(oldPath);
            }

            if (!StillObserved()) return false;
            string digest = await HashStreamAsync(file, ct, checkpoint, null).ConfigureAwait(false);
            if (!string.Equals(digest, expectedHash, StringComparison.Ordinal) || !StillObserved()) return false;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                using SqliteConnection c = Open();
                using SqliteTransaction tx = c.BeginTransaction(deferred: false);
                using SqliteCommand cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$i", id);
                cmd.Parameters.AddWithValue("$s", sourceId);
                cmd.Parameters.AddWithValue("$oldPath", oldPath);
                cmd.Parameters.AddWithValue("$newPath", path);
                cmd.Parameters.AddWithValue("$oldName", oldName);
                cmd.Parameters.AddWithValue("$newName", name);
                cmd.Parameters.AddWithValue("$digest", digest);
                cmd.Parameters.AddWithValue("$size", size);
                cmd.Parameters.AddWithValue("$ticks", ticks);
                cmd.Parameters.AddWithValue("$oldLabel", "File: " + oldName);
                cmd.Parameters.AddWithValue("$newLabel", "File: " + name);
                cmd.CommandText = @"SELECT k.id FROM kn_files f JOIN kn_chunks k ON k.file_id=f.id
WHERE f.id=$i AND f.source_id=$s AND f.path=$oldPath AND f.name=$oldName AND f.hash=$digest AND f.size=$size
 AND f.extractor='text' AND f.tier='Text'
 AND NOT EXISTS(SELECT 1 FROM kn_files dst WHERE dst.source_id=$s AND dst.path=$newPath)
 AND k.ord=0 AND k.text=$oldLabel AND k.heading='file name' AND k.char_offset=0
 AND k.page IS NULL AND k.sheet IS NULL AND k.cell_range IS NULL AND k.slide IS NULL
 AND k.archive_member_path IS NULL AND k.embedding IS NULL AND k.embed_key IS NULL
 AND (SELECT COUNT(*) FROM kn_chunks WHERE file_id=f.id AND ord=0)=1;";
                if (cmd.ExecuteScalar() is not long header) return false;
                cmd.Parameters.AddWithValue("$header", header);
                if (_hasFts5)
                {
                    cmd.CommandText = @"INSERT INTO kn_fts(kn_fts,rowid,text,heading) VALUES('delete',$header,$oldLabel,'file name');
INSERT INTO kn_tri(kn_tri,rowid,text) VALUES('delete',$header,$oldLabel);
INSERT INTO kn_fts(rowid,text,heading) VALUES($header,$newLabel,'file name');
INSERT INTO kn_tri(rowid,text) VALUES($header,$newLabel);";
                    cmd.ExecuteNonQuery();
                }

                cmd.CommandText = "UPDATE kn_chunks SET text=$newLabel WHERE id=$header AND file_id=$i;";
                if (cmd.ExecuteNonQuery() != 1) return false;
                cmd.CommandText = @"UPDATE kn_files SET path=$newPath,name=$newName,size=$size,mtime_ticks=$ticks,
    pdf_ocr_last_unimproved_ticks=NULL WHERE id=$i AND source_id=$s AND path=$oldPath AND hash=$digest;";
                if (cmd.ExecuteNonQuery() != 1) return false;
                ct.ThrowIfCancellationRequested();
                if (!StillObserved()) return false;
                tx.Commit();
                return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException && !IsIndexDiskFull(ex))
        {
            return false;
        }
    }

    private static bool IsConfirmedCaseOnlyDelimitedMove(string oldPath, string newPath)
    {
        if (oldPath == newPath || !oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase)) return false;
        string? parent = Path.GetDirectoryName(newPath);
        if (parent == null || parent != Path.GetDirectoryName(oldPath)) return false;
        string name = Path.GetFileName(newPath);
        if (name.IndexOfAny(['*', '?']) >= 0) return false;
        try
        {
            // File.Exists(oldPath) also accepts the new spelling on Windows.
            // Enumerate this single literal basename and require exactly its
            // new spelling; both spellings may really exist on a case-sensitive volume.
            var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0 };
            using var entries = Directory.EnumerateFileSystemEntries(parent, name, options).GetEnumerator();
            return entries.MoveNext() && entries.Current == newPath && !entries.MoveNext();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private async Task<bool> RebindDelimitedCitationAsync(string sourceId, long id, string oldPath, string path,
        long size, long ticks, string expectedHash, bool clearPrevious, Func<Task> checkpoint, CancellationToken ct)
    {
        if (DelimitedDelimiterMode(oldPath) is not { } mode || mode != DelimitedDelimiterMode(path)) return false;
        var observed = new FileInfo(path);
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            bool StillObserved()
            {
                observed.Refresh();
                return observed.Exists && observed.Length == size && observed.LastWriteTimeUtc.Ticks == ticks
                    && file.Length == size && File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks == ticks
                    && (oldPath == path || IsConfirmedAbsent(oldPath) || IsConfirmedCaseOnlyDelimitedMove(oldPath, path));
            }

            if (!StillObserved()) return false;
            string digest = await HashStreamAsync(file, ct, checkpoint, null).ConfigureAwait(false);
            if (!string.Equals(digest, expectedHash, StringComparison.Ordinal) || !StillObserved()) return false;

            string name = Path.GetFileName(path);
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                using SqliteConnection c = Open();
                using SqliteTransaction tx = c.BeginTransaction(deferred: false);
                using SqliteCommand cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$i", id);
                cmd.Parameters.AddWithValue("$source", sourceId);
                cmd.Parameters.AddWithValue("$oldPath", oldPath);
                cmd.Parameters.AddWithValue("$path", path);
                cmd.Parameters.AddWithValue("$oldRowName", Path.GetFileName(oldPath));
                cmd.Parameters.AddWithValue("$digest", digest);
                cmd.CommandText = @"SELECT k.id,k.text FROM kn_files f JOIN kn_chunks k ON k.file_id=f.id
WHERE f.id=$i AND f.source_id=$source AND f.path=$oldPath AND f.name=$oldRowName AND f.hash=$digest
  AND f.extractor='csv' AND f.tier IN ('Structured','Text')
  AND NOT EXISTS(SELECT 1 FROM kn_files target WHERE target.source_id=$source AND target.path=$path AND target.id<>f.id)
  AND k.ord=0 AND k.heading='file name' AND k.sheet IS NULL AND k.cell_range IS NULL
  AND k.page IS NULL AND k.slide IS NULL AND k.archive_member_path IS NULL AND k.embedding IS NULL
  AND (SELECT COUNT(*) FROM kn_chunks WHERE file_id=f.id AND ord=0)=1;";
                long headerId;
                string oldLabel;
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read()) return false;
                    headerId = reader.GetInt64(0);
                    oldLabel = reader.GetString(1);
                }
                if (!oldLabel.StartsWith("File: ", StringComparison.Ordinal)) return false;
                string oldName = oldLabel["File: ".Length..];
                if (oldName.Length == 0 || oldName.Contains('/') || oldName.Contains('\\') || oldName != Path.GetFileName(oldName)
                    || oldName == name || DelimitedDelimiterMode(oldName) != DelimitedDelimiterMode(name)) return false;

                cmd.Parameters.AddWithValue("$oldName", oldName);
                cmd.CommandText = @"SELECT EXISTS(SELECT 1 FROM kn_chunks WHERE file_id=$i AND ord>0)
  AND NOT EXISTS(SELECT 1 FROM kn_chunks WHERE file_id=$i AND ord>0 AND
      (sheet IS NOT $oldName OR cell_range IS NULL OR page IS NOT NULL OR slide IS NOT NULL OR archive_member_path IS NOT NULL));";
                if (cmd.ExecuteScalar() is not 1L) return false;

                string label = "File: " + name;
                cmd.Parameters.AddWithValue("$header", headerId);
                cmd.Parameters.AddWithValue("$oldLabel", oldLabel);
                cmd.Parameters.AddWithValue("$label", label);
                cmd.Parameters.AddWithValue("$name", name);
                cmd.Parameters.AddWithValue("$size", size);
                cmd.Parameters.AddWithValue("$ticks", ticks);
                cmd.Parameters.AddWithValue("$clearPrevious", clearPrevious ? 1 : 0);
                if (_hasFts5)
                {
                    cmd.CommandText = @"INSERT INTO kn_fts(kn_fts,rowid,text,heading) VALUES('delete',$header,$oldLabel,'file name');
INSERT INTO kn_tri(kn_tri,rowid,text) VALUES('delete',$header,$oldLabel);
INSERT INTO kn_fts(rowid,text,heading) VALUES($header,$label,'file name');
INSERT INTO kn_tri(rowid,text) VALUES($header,$label);";
                    cmd.ExecuteNonQuery();
                }
                cmd.CommandText = @"UPDATE kn_chunks SET text=$label WHERE id=$header;
UPDATE kn_chunks SET sheet=$name WHERE file_id=$i AND ord>0;
UPDATE kn_files SET path=$path,name=$name,size=$size,mtime_ticks=$ticks,
    previous_indexed_version=CASE WHEN $clearPrevious=1 THEN 0 ELSE previous_indexed_version END WHERE id=$i;";
                cmd.ExecuteNonQuery();
                ct.ThrowIfCancellationRequested();
                if (!StillObserved()) return false;
                tx.Commit();
                return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException && !IsIndexDiskFull(ex))
        {
            return false;
        }

    }

    private static bool IsUnclassified(string path, Dictionary<string, bool> unclassifiedEntries)
    {
        if (unclassifiedEntries.Count == 0) return false;
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if (unclassifiedEntries.ContainsKey(current)) return true;
        return false;
    }

    private static bool IsIncompleteObservation(string path, HashSet<string> unreadableDirectories, List<string> failedDirs,
        Dictionary<string, bool> unclassifiedEntries)
    {
        if (IsUnclassified(path, unclassifiedEntries)) return true;
        if (unreadableDirectories.Count == 0) return false;
        // Do not make legacy path spelling safer to remove by normalizing it.
        // Rows from a current walk are canonical; other rows keep the old check.
        bool canonical;
        try { canonical = Path.IsPathFullyQualified(path) && Path.GetFullPath(path).Equals(path, StringComparison.Ordinal); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { canonical = false; }
        if (!canonical || Path.EndsInDirectorySeparator(path)
            || (OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal)))
            return failedDirs.Any(dir => path.StartsWith(Path.EndsInDirectorySeparator(dir)
                ? dir : dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        // Ancestors protect indexed children, not similarly prefixed siblings.
        for (string? dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir))
            if (unreadableDirectories.Contains(dir)) return true;
        return false;
    }

    private static bool HasExactRefusal(string path, HashSet<string> refusedDirectories,
        Dictionary<string, bool> unclassifiedEntries)
    {
        if (refusedDirectories.Count == 0 && unclassifiedEntries.Count == 0) return false;
        // An ambiguous legacy spelling may preserve a row, not change its
        // freshness. Normal current paths and literal UNC ancestors work here.
        bool literal;
        try { literal = Path.IsPathFullyQualified(path) && !Path.EndsInDirectorySeparator(path)
                && Path.GetFullPath(path).Equals(path, StringComparison.Ordinal); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { literal = false; }
        if (!literal) return false;
        if (IsUnclassified(path, unclassifiedEntries)) return true;
        for (string? parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
            if (refusedDirectories.Contains(parent)) return true;
        return false;
    }

    private static bool IsConfirmedAbsent(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private int RemoveMissing(string sourceId, HashSet<string> onDisk, HashSet<string> unreadableDirectories, List<string> failedDirs,
        Dictionary<string, bool> unclassifiedEntries)
    {
        int removed = 0;
        // Keep old conservative deletion protection separate from freshness
        // marking, which needs exact ancestry under this platform's path comparer.
        var exactRefusedDirectories = OperatingSystem.IsWindows() ? unreadableDirectories
            : new HashSet<string>(failedDirs.Select(Path.TrimEndingDirectorySeparator), StringComparer.Ordinal);
        lock (_gate)
        {
            using SqliteConnection c = Open();
            var gone = new List<long>();
            var refused = new List<long>();
            using (SqliteCommand cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT id,path,tier,previous_indexed_version FROM kn_files WHERE source_id=$s;";
                cmd.Parameters.AddWithValue("$s", sourceId);
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string path = r.GetString(1);
                    // A positively collected path wins over incomplete ancestry.
                    // Its own failed hash is recorded by the per-file scan.
                    if (onDisk.Contains(path)) continue;
                    if (IsIncompleteObservation(path, unreadableDirectories, failedDirs, unclassifiedEntries))
                    {
                        // Keep the exact row and passages, but never present them as the
                        // current file after this walk explicitly failed to observe it.
                        if (r.GetInt64(3) == 0 && r.GetString(2) != nameof(DocumentTier.Failed)
                            && HasExactRefusal(path, exactRefusedDirectories, unclassifiedEntries))
                            refused.Add(r.GetInt64(0));
                        continue;
                    }
                    gone.Add(r.GetInt64(0));
                }
            }
            if (refused.Count > 0)
            {
                using SqliteTransaction tx = c.BeginTransaction();
                using SqliteCommand mark = c.CreateCommand();
                mark.Transaction = tx;
                mark.CommandText = "UPDATE kn_files SET previous_indexed_version=1 WHERE id=$i;";
                SqliteParameter idParameter = mark.Parameters.Add("$i", SqliteType.Integer);
                foreach (long id in refused)
                {
                    idParameter.Value = id;
                    mark.ExecuteNonQuery();
                }
                tx.Commit();
            }
            foreach (long id in gone) { DeleteFile(c, id); removed++; }
        }
        return removed;
    }

    private void DeleteFile(SqliteConnection c, long fileId)
    {
        using SqliteTransaction tx = c.BeginTransaction();
        DeleteChunks(c, tx, fileId);
        using SqliteCommand cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM kn_files WHERE id=$i;";
        cmd.Parameters.AddWithValue("$i", fileId);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private void DeleteChunks(SqliteConnection c, SqliteTransaction tx, long fileId)
    {
        if (_hasFts5)
        {
            // Never load millions of FTS rows from a 30,000-page manual into RAM
            // just to retire its previous version. Pages are read and deleted in
            // small bounded slices, while the containing transaction is atomic.
            long lastId = 0;
            while (true)
            {
                var rows = new List<(long id, string text, string? heading)>(256);
                using (SqliteCommand read = c.CreateCommand())
                {
                    read.Transaction = tx;
                    read.CommandText = @"SELECT id,text,heading FROM kn_chunks
WHERE file_id=$f AND id>$after ORDER BY id LIMIT 256;";
                    read.Parameters.AddWithValue("$f", fileId);
                    read.Parameters.AddWithValue("$after", lastId);
                    using SqliteDataReader r = read.ExecuteReader();
                    while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1),
                        r.IsDBNull(2) ? null : r.GetString(2)));
                }
                if (rows.Count == 0) break;
                foreach ((long id, string text, string? heading) in rows)
                {
                    using SqliteCommand d1 = c.CreateCommand();
                    d1.Transaction = tx;
                    d1.CommandText = "INSERT INTO kn_fts(kn_fts,rowid,text,heading) VALUES('delete',$i,$t,$h);";
                    d1.Parameters.AddWithValue("$i", id); d1.Parameters.AddWithValue("$t", text);
                    d1.Parameters.AddWithValue("$h", (object?)heading ?? DBNull.Value);
                    d1.ExecuteNonQuery();
                    using SqliteCommand d2 = c.CreateCommand();
                    d2.Transaction = tx;
                    d2.CommandText = "INSERT INTO kn_tri(kn_tri,rowid,text) VALUES('delete',$i,$t);";
                    d2.Parameters.AddWithValue("$i", id); d2.Parameters.AddWithValue("$t", text);
                    d2.ExecuteNonQuery();
                    lastId = id;
                }
            }
        }
        using SqliteCommand del = c.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM kn_chunks WHERE file_id=$f;";
        del.Parameters.AddWithValue("$f", fileId);
        del.ExecuteNonQuery();
    }

    // Match CsvExtractor.Sniff: CSV is content-sniffed, TSV and TAB are the
    // same fixed policy, and PSV is always pipe. Digest equality alone does
    // not make two different interpretations interchangeable.
    private static string? DelimitedDelimiterMode(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".csv" => "sniffed",
        ".tsv" or ".tab" => "tab",
        ".psv" => "pipe",
        _ => null
    };

    private async Task<ExtractedDocument?> IndexChangedDelimiterAsync(string sourceId, string path, long size,
        long ticks, string hash, ExtractionLimits limits, ThreadPriority priority, Func<Task> checkpoint,
        CancellationToken ct)
    {
        if (size > limits.MaxStructuredFileBytes) return null;
        var observed = new FileInfo(path);
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            bool StillObserved()
            {
                observed.Refresh();
                return observed.Exists && observed.Length == size && observed.LastWriteTimeUtc.Ticks == ticks
                    && file.Length == size && File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks == ticks;
            }

            if (!StillObserved() || !string.Equals(hash,
                await HashStreamAsync(file, ct, checkpoint, null).ConfigureAwait(false), StringComparison.Ordinal))
                return null;
            await checkpoint().ConfigureAwait(false);
            ExtractedDocument doc = await LowPriorityRunner.Run(() =>
            {
                file.Position = 0;
                var sink = new ExtractionSink(limits, ct);
                var csv = new CsvExtractor();
                csv.Read(file, Path.GetFileName(path), sink);
                return sink.Build(path, csv.Name);
            }, priority, ct).ConfigureAwait(false);
            await checkpoint().ConfigureAwait(false);
            file.Position = 0;
            if (doc.Tier != DocumentTier.Structured || doc.Truncated || !StillObserved() || !string.Equals(hash,
                await HashStreamAsync(file, ct, checkpoint, null).ConfigureAwait(false), StringComparison.Ordinal))
                return null;
            // Keep the destination held through the same publishing gate as
            // the rest of the index. No old row or chunks are relabeled.
            return Store(sourceId, path, observed, ticks, hash, doc, null, null, false, ct,
                newDelimitedFileCurrent: StillObserved) ? doc : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException && !IsIndexDiskFull(ex))
        {
            return null;
        }
    }

    private sealed record LegacyCsvReplacement(string OldLabel, Func<bool> IsCurrent);

    private async Task<ExtractedDocument?> ReplaceLegacyTextCsvAsync(string sourceId, long id, string path,
        string oldLabel, long size, long ticks, string hash, ExtractionLimits limits, ThreadPriority priority,
        Func<Task> checkpoint, CancellationToken ct)
    {
        if (size > limits.MaxStructuredFileBytes) return null;
        var observed = new FileInfo(path);
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            bool StillObserved()
            {
                observed.Refresh();
                return observed.Exists && observed.Length == size && observed.LastWriteTimeUtc.Ticks == ticks
                    && file.Length == size && File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks == ticks;
            }
            if (!StillObserved() || !string.Equals(hash,
                await HashStreamAsync(file, ct, checkpoint, null).ConfigureAwait(false), StringComparison.Ordinal))
                return null;
            await checkpoint().ConfigureAwait(false);
            ExtractedDocument doc = await LowPriorityRunner.Run(() =>
            {
                file.Position = 0;
                var sink = new ExtractionSink(limits, ct);
                var csv = new CsvExtractor();
                csv.Read(file, Path.GetFileName(path), sink);
                return sink.Build(path, csv.Name);
            }, priority, ct).ConfigureAwait(false);
            await checkpoint().ConfigureAwait(false);
            if (doc.Tier != DocumentTier.Structured || !StillObserved()) return null;
            return Store(sourceId, path, observed, ticks, hash, doc, null, id, false, ct,
                new LegacyCsvReplacement(oldLabel, StillObserved)) ? doc : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException && !IsIndexDiskFull(ex))
        {
            return null;
        }
    }

    private sealed record LegacyExtractorReplacement(string PriorName, string PriorHash, string CurrentName);

    private bool Store(string sourceId, string path, FileInfo info, long ticks, string hash, ExtractedDocument doc,
        long? duplicateOf, long? existingId, bool ocrMode, CancellationToken refreshCancellation,
        LegacyCsvReplacement? legacyCsv = null, LegacyExtractorReplacement? priorExtractor = null,
        Func<bool>? newDelimitedFileCurrent = null)
    {
        refreshCancellation.ThrowIfCancellationRequested();
        var chunks = new List<(string text, DocumentPosition pos)>();
        foreach (DocumentSegment segment in doc.Segments)
            foreach ((string text, long offset) in Split(segment.Text))
                chunks.Add((text, segment.Position with { CharOffset = segment.Position.CharOffset + offset }));
        IReadOnlyList<float[]?> vectors = Embed(chunks.Select(c => c.text).ToList());

        lock (_gate)
        {
            refreshCancellation.ThrowIfCancellationRequested();
            using SqliteConnection c = Open();
            using SqliteTransaction tx = c.BeginTransaction(deferred: false);
            if (newDelimitedFileCurrent != null)
            {
                using SqliteCommand guard = c.CreateCommand();
                guard.Transaction = tx;
                guard.CommandText = "SELECT 1 FROM kn_files WHERE source_id=$s AND path=$p COLLATE BINARY LIMIT 1;";
                guard.Parameters.AddWithValue("$s", sourceId);
                guard.Parameters.AddWithValue("$p", path);
                if (guard.ExecuteScalar() is not null || !newDelimitedFileCurrent()) return false;
            }
            if (legacyCsv != null)
            {
                using SqliteCommand guard = c.CreateCommand();
                guard.Transaction = tx;
                guard.CommandText = "SELECT (" + LegacyTxtCsvLabelSql + ") FROM kn_files f"
                    + " WHERE id=$id AND source_id=$source AND path=$path AND name=$name AND hash=$hash;";
                guard.Parameters.AddWithValue("$id", existingId!.Value);
                guard.Parameters.AddWithValue("$source", sourceId);
                guard.Parameters.AddWithValue("$path", path);
                guard.Parameters.AddWithValue("$name", Path.GetFileName(path));
                guard.Parameters.AddWithValue("$hash", hash);
                if (guard.ExecuteScalar() as string != legacyCsv.OldLabel || !legacyCsv.IsCurrent()) return false;
            }
            if (existingId.HasValue && priorExtractor == null) { DeleteChunks(c, tx, existingId.Value); using var del = c.CreateCommand(); del.Transaction = tx; del.CommandText = "DELETE FROM kn_files WHERE id=$i;"; del.Parameters.AddWithValue("$i", existingId.Value); del.ExecuteNonQuery(); }
            long fileId;
            using (SqliteCommand ins = c.CreateCommand())
            {
                ins.Transaction = tx;
                // A reviewed same-path extractor cutover keeps the original file
                // ID only while the exact prior row still exists. Its owned chunks
                // and indexes change in the same transaction.
                ins.CommandText = priorExtractor != null ? @"UPDATE kn_files SET name=$n,size=$z,mtime_ticks=$m,hash=$h,tier=$t,
    extractor=$e,note=$o,duplicate_of=$d,indexed_utc=$u,ocr_mode=$ocr,projection_truncated=$truncated,
    previous_indexed_version=0,pdf_empty_pages=NULL,pdf_ocr_available=NULL,pdf_ocr_last_unimproved_ticks=NULL
WHERE id=$priorId AND source_id=$s AND path=$p COLLATE BINARY AND extractor=$priorExtractor AND hash=$priorHash
RETURNING id;" : @"INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,extractor,note,duplicate_of,indexed_utc,ocr_mode,projection_truncated)
VALUES($s,$p,$n,$z,$m,$h,$t,$e,$o,$d,$u,$ocr,$truncated); SELECT last_insert_rowid();";
                ins.Parameters.AddWithValue("$s", sourceId); ins.Parameters.AddWithValue("$p", path); ins.Parameters.AddWithValue("$n", Path.GetFileName(path));
                ins.Parameters.AddWithValue("$z", info.Length); ins.Parameters.AddWithValue("$m", ticks); ins.Parameters.AddWithValue("$h", hash);
                ins.Parameters.AddWithValue("$t", doc.Tier.ToString()); ins.Parameters.AddWithValue("$e", (object?)doc.Extractor ?? DBNull.Value);
                ins.Parameters.AddWithValue("$o", (object?)doc.Note ?? DBNull.Value); ins.Parameters.AddWithValue("$d", (object?)duplicateOf ?? DBNull.Value);
                ins.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
                ins.Parameters.AddWithValue("$ocr", ocrMode ? 1 : 0);
                ins.Parameters.AddWithValue("$truncated", doc.Truncated ? 1 : 0);
                if (priorExtractor != null)
                {
                    if (existingId == null || doc.Tier == DocumentTier.Failed || doc.Extractor != priorExtractor.CurrentName)
                        return false;
                    ins.Parameters.AddWithValue("$priorId", existingId.Value);
                    ins.Parameters.AddWithValue("$priorExtractor", priorExtractor.PriorName);
                    ins.Parameters.AddWithValue("$priorHash", priorExtractor.PriorHash);
                    if (ins.ExecuteScalar() is not long matchedId || matchedId != existingId.Value) return false;
                    fileId = matchedId;
                    DeleteChunks(c, tx, fileId);
                }
                else fileId = (long)ins.ExecuteScalar()!;
            }
            // File name is searchable even for metadata-only files: it is stored as its own first chunk.
            var all = new List<(string text, DocumentPosition pos, float[]? vec)> { ("File: " + Path.GetFileName(path), new DocumentPosition(Heading: "file name"), null) };
            for (int i = 0; i < chunks.Count; i++) all.Add((chunks[i].text, chunks[i].pos, i < vectors.Count ? vectors[i] : null));
            int ord = 0;
            foreach ((string text, DocumentPosition pos, float[]? vec) in all)
            {
                long chunkId;
                using (SqliteCommand ic = c.CreateCommand())
                {
                    ic.Transaction = tx;
                    ic.CommandText = @"INSERT INTO kn_chunks(file_id,ord,text,heading,page,sheet,cell_range,slide,char_offset,embedding,embed_key,archive_member_path)
VALUES($f,$o,$t,$h,$pg,$sh,$cr,$sl,$co,$e,$ek,$archive_path); SELECT last_insert_rowid();";
                    ic.Parameters.AddWithValue("$f", fileId); ic.Parameters.AddWithValue("$o", ord++); ic.Parameters.AddWithValue("$t", text);
                    ic.Parameters.AddWithValue("$h", (object?)pos.Heading ?? DBNull.Value); ic.Parameters.AddWithValue("$pg", (object?)pos.Page ?? DBNull.Value);
                    ic.Parameters.AddWithValue("$sh", (object?)pos.Sheet ?? DBNull.Value); ic.Parameters.AddWithValue("$cr", (object?)pos.CellRange ?? DBNull.Value);
                    ic.Parameters.AddWithValue("$sl", (object?)pos.Slide ?? DBNull.Value); ic.Parameters.AddWithValue("$co", pos.CharOffset);
                    ic.Parameters.AddWithValue("$e", vec == null ? DBNull.Value : ToBlob(vec));
                    ic.Parameters.AddWithValue("$ek", vec == null || _embedder == null ? DBNull.Value : _embedder.Identity.StableKey);
                    ic.Parameters.AddWithValue("$archive_path", (object?)ArchiveMemberPathStorage.Encode(pos.ArchiveMemberPath) ?? DBNull.Value);
                    chunkId = (long)ic.ExecuteScalar()!;
                }
                if (!_hasFts5) continue;
                using SqliteCommand f1 = c.CreateCommand();
                f1.Transaction = tx; f1.CommandText = "INSERT INTO kn_fts(rowid,text,heading) VALUES($i,$t,$h);";
                f1.Parameters.AddWithValue("$i", chunkId); f1.Parameters.AddWithValue("$t", text); f1.Parameters.AddWithValue("$h", (object?)pos.Heading ?? DBNull.Value);
                f1.ExecuteNonQuery();
                using SqliteCommand f2 = c.CreateCommand();
                f2.Transaction = tx; f2.CommandText = "INSERT INTO kn_tri(rowid,text) VALUES($i,$t);";
                f2.Parameters.AddWithValue("$i", chunkId); f2.Parameters.AddWithValue("$t", text);
                f2.ExecuteNonQuery();
            }
            refreshCancellation.ThrowIfCancellationRequested();
            if (legacyCsv != null && !legacyCsv.IsCurrent()) return false;
            tx.Commit();
            return true;
        }
    }

    private IEnumerable<(string text, long offset)> Split(string text) =>
        Split(text, _options.ChunkChars, _options.ChunkOverlap);

    private static IEnumerable<(string text, long offset)> Split(string text, int chunkChars, int chunkOverlap)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        int step = Math.Max(1, chunkChars - chunkOverlap);
        for (int pos = 0; pos < text.Length; pos += step)
        {
            int len = Math.Min(chunkChars, text.Length - pos);
            yield return (text.Substring(pos, len), pos);
            if (pos + len >= text.Length) yield break;
        }
    }

    private IReadOnlyList<float[]?> Embed(List<string> texts) => Embed(texts, _embedder);

    private IReadOnlyList<float[]?> Embed(List<string> texts, IRetrievalEmbeddingProvider? provider, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new List<float[]?>(texts.Count);
        if (!_options.EmbedChunks || provider is not { IsAvailable: true } || texts.Count == 0)
            return Enumerable.Repeat<float[]?>(null, texts.Count).ToList();
        for (int i = 0; i < texts.Count; i += _options.EmbedBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = texts.Skip(i).Take(_options.EmbedBatchSize).ToList();
            try
            {
                IReadOnlyList<float[]?> v = provider.TryEmbedBatch(batch);
                ct.ThrowIfCancellationRequested();
                if (v.Count != batch.Count) v = batch.Select(_ => (float[]?)null).ToList();
                foreach (float[]? x in v)
                {
                    result.Add(x != null && x.Length == provider.Identity.Dimensions && x.All(float.IsFinite) ? x : null);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                ct.ThrowIfCancellationRequested();
                result.AddRange(batch.Select(_ => (float[]?)null));
            }
        }
        return result;
    }

    private static byte[] ToBlob(float[] v) { var b = new byte[v.Length * 4]; Buffer.BlockCopy(v, 0, b, 0, b.Length); return b; }
    private static float[] FromBlob(byte[] b) { var v = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, v, 0, b.Length); return v; }

    // ------------------------------------------------------------------------------------------------------ status

    internal ReviewedDocumentIssues? ReviewProblems(string sourceId, ProblemRun run, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureSchema();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection c = Open();
            using SqliteTransaction tx = c.BeginTransaction(deferred: true);
            using SqliteCommand cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$s", sourceId);
            cmd.Parameters.AddWithValue("$reg", run.Registration);
            cmd.Parameters.AddWithValue("$reset", run.ResetGeneration);
            cmd.Parameters.AddWithValue("$run", run.Revision.ToString("D"));
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM kn_problem_runs WHERE source_id=$s AND registration=$reg AND reset_generation=$reset AND run_revision=$run);";
            if ((long)cmd.ExecuteScalar()! != 1L) return null;
            cmd.CommandText = "SELECT COUNT(*) FROM kn_problems WHERE source_id=$s;";
            long total = (long)cmd.ExecuteScalar()!;
            ct.ThrowIfCancellationRequested();
            var labels = new List<ReviewedDocumentIssue>();
            // Inspect only a bounded window. The count includes omitted rows.
            // Never project policy-held names or the old diagnostic reason.
            cmd.CommandText = "SELECT rel_path,kind FROM kn_problems WHERE source_id=$s AND length(rel_path)<=512 ORDER BY rowid LIMIT 96;";
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (labels.Count < ReviewedDocumentIssue.MaximumRows && reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                string kind = reader.GetString(1);
                string? label = ReviewedDocumentIssue.SafeLabel(reader.GetString(0), kind);
                if (label is not null && ReviewedDocumentIssue.IsKnownKind(kind))
                    labels.Add(new(label, kind));
            }
            ct.ThrowIfCancellationRequested();
            return new(total, labels.ToArray());
        }
    }

    public IReadOnlyList<IndexFileProblem> Problems(string sourceId)
    {
        EnsureSchema();
        var list = new List<IndexFileProblem>();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "SELECT rel_path,kind,reason FROM kn_problems WHERE source_id=$s;";
            cmd.Parameters.AddWithValue("$s", sourceId);
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new IndexFileProblem(r.GetString(0), r.GetString(1), r.GetString(2)));
        }
        return list;
    }

    /// <summary>Whether this source has withheld archive-generation rows. No source files or cached passages are read.</summary>
    internal bool HasWithheldArchiveRows(string sourceId)
    {
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            return Convert.ToInt64(Scalar(c, "SELECT EXISTS (SELECT 1 FROM kn_files f WHERE source_id=$source AND (f.extractor IN ("
                + PriorArchiveExtractorsSql + ") OR " + WithheldArchiveProjectionSql + "));", ("$source", sourceId))) != 0;
        }
    }

    /// <summary>Whether this source has withheld standalone structured container rows.</summary>
    internal bool HasWithheldPresentationRows(string sourceId) =>
        HasWithheldExtractorRows(sourceId, PriorPresentationExtractorsSql);

    internal bool HasWithheldWordRows(string sourceId) =>
        HasWithheldExtractorRows(sourceId, PriorWordExtractorsSql);

    internal bool HasWithheldWorkbookRows(string sourceId) =>
        HasWithheldExtractorRows(sourceId, PriorWorkbookExtractorsSql);

    internal bool HasWithheldRtfRows(string sourceId) =>
        HasWithheldExtractorRows(sourceId, PriorRtfExtractorSql);

    private bool HasWithheldExtractorRows(string sourceId, string extractorConstants)
    {
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            // extractorConstants comes only from the private compile-time lists above.
            return Convert.ToInt64(Scalar(c, "SELECT EXISTS (SELECT 1 FROM kn_files WHERE source_id=$source AND extractor IN ("
                + extractorConstants + "));", ("$source", sourceId))) != 0;
        }
    }

    public (int files, int chunks) Stats(string sourceId)
    {
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            int files = Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM kn_files WHERE source_id=$s;", ("$s", sourceId)));
            int chunks = Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM kn_chunks WHERE file_id IN (SELECT id FROM kn_files WHERE source_id=$s);", ("$s", sourceId)));
            return (files, chunks);
        }
    }

    /// <summary>
    /// Fast single-query readiness check across all currently registered
    /// sources. An indexed *file* with zero chunks is not enough.
    /// Unlike calling Stats() once per folder, this stays practical for
    /// thousands of Corporate folders and uses the same bound SQL scope.
    /// </summary>
    public bool HasAnyIndexedChunks(IReadOnlyCollection<string> sourceIds)
    {
        if (sourceIds == null || sourceIds.Count == 0) return false;
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM kn_searchable_files f "
                + "JOIN kn_chunks k ON k.file_id=f.id WHERE 1=1"
                + AppendSourceRestriction(cmd, sourceIds, "f") + " LIMIT 1;";
            return cmd.ExecuteScalar() != null;
        }
    }

    /// <summary>
    /// Deletes everything indexed for a source (the documents themselves are never touched) and scrubs what SQLite would otherwise
    /// leave behind: rows, word/trigram index entries and vectors are removed with secure_delete on (freed pages are zeroed),
    /// the FTS segments are rebuilt without the removed text, the WAL is folded in and truncated, and the file is vacuumed.
    /// </summary>
    public SecureDeletionResult RemoveSource(string sourceId)
    {
        EnsureSchema();
        int files, chunks;
        lock (_gate)
        {
            DropAnn("Knowledge source removed; ANN released.");
            using SqliteConnection c = Open();
            Exec(c, "PRAGMA secure_delete=ON;");
            files = Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM kn_files WHERE source_id=$s;", ("$s", sourceId)));
            chunks = Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM kn_chunks WHERE file_id IN (SELECT id FROM kn_files WHERE source_id=$s);", ("$s", sourceId)));
            var ids = new List<long>();
            using (SqliteCommand cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM kn_files WHERE source_id=$s;";
                cmd.Parameters.AddWithValue("$s", sourceId);
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read()) ids.Add(r.GetInt64(0));
            }
            foreach (long id in ids) DeleteFile(c, id);
            Exec(c, "DELETE FROM kn_problems WHERE source_id=$s;", ("$s", sourceId));
            Exec(c, "DELETE FROM kn_problem_runs WHERE source_id=$s;", ("$s", sourceId));
            Exec(c, "DELETE FROM kn_pdf_staging WHERE source_id=$s;", ("$s", sourceId));
            Exec(c, "DELETE FROM kn_pdf_progress WHERE source_id=$s;", ("$s", sourceId));
            Scrub(c);
        }
        return new SecureDeletionResult(files, chunks, true, true);
    }

    /// <summary>Rebuilds the FTS segments from the remaining rows (drops the removed text from them), folds the WAL in and vacuums.</summary>
    private void Scrub(SqliteConnection c)
    {
        if (_hasFts5)
        {
            Exec(c, "INSERT INTO kn_fts(kn_fts) VALUES('rebuild');");
            Exec(c, "INSERT INTO kn_tri(kn_tri) VALUES('rebuild');");
        }
        Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);");
        Exec(c, "VACUUM;");
        Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);");
    }

    /// <summary>
    /// "Delete everything": every indexed row, word/trigram entry and vector is removed, the tables are dropped, the database is
    /// vacuumed, then the database file and its -wal/-shm/-journal sidecars are overwritten with zeros and deleted. The index
    /// is recreated empty on next use. Documents are never touched.
    /// </summary>
    public SecureDeletionResult DeleteEverything()
    {
        EnsureSchema();
        int files, chunks;
        bool sidecarsGone = true;
        lock (_gate)
        {
            DropAnn("Knowledge deletion requested; ANN released.");
            using (SqliteConnection c = Open())
            {
                Exec(c, "PRAGMA secure_delete=ON;");
                files = Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM kn_files;"));
                chunks = Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM kn_chunks;"));
                if (_hasFts5)
                {
                    Exec(c, "INSERT INTO kn_fts(kn_fts) VALUES('delete-all');");
                    Exec(c, "INSERT INTO kn_tri(kn_tri) VALUES('delete-all');");
                    Exec(c, "DROP TABLE IF EXISTS kn_fts;");
                    Exec(c, "DROP TABLE IF EXISTS kn_tri;");
                }
                Exec(c, "DELETE FROM kn_chunks;");
                Exec(c, "DELETE FROM kn_files;");
                Exec(c, "DELETE FROM kn_problems;");
                Exec(c, "DELETE FROM kn_problem_runs;");
                Exec(c, "DELETE FROM kn_pdf_staging;");
                Exec(c, "DELETE FROM kn_pdf_progress;");
                Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);");
                Exec(c, "VACUUM;");
                Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
            PaRuX.Server.SqlitePoolIsolation.ClearDatabasePools(_dbPath);
            foreach (string suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
                if (!OverwriteAndDelete(_dbPath + suffix)) sidecarsGone = false;
            DropAnn("Knowledge database deleted; ANN released.");
            _ready = false;   // next use recreates an empty schema
        }
        return new SecureDeletionResult(files, chunks, true, sidecarsGone);
    }

    /// <summary>Zero-fills a file in place, then deletes it. Best effort on SSDs (wear levelling is outside software control); returns false when the file is still there.</summary>
    internal static bool OverwriteAndDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.SetAttributes(path, FileAttributes.Normal);
            long length = new FileInfo(path).Length;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                var zeros = new byte[81920];
                for (long done = 0; done < length;)
                {
                    int n = (int)Math.Min(zeros.Length, length - done);
                    stream.Write(zeros, 0, n);
                    done += n;
                }
                stream.Flush(true);
            }
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception) { try { File.Delete(path); } catch (Exception) { } return !File.Exists(path); }
    }

    // ------------------------------------------------------------------------------------------------------ document access (skills)

    /// <summary>
    /// Indexed files whose name equals / contains the text, or whose content hash starts with it (6+ hex characters).
    /// Newest first. Used by the chat skills to find two versions of a document by name or hash.
    /// </summary>
    public IReadOnlyList<IndexedFile> FindFiles(string nameOrHash, IReadOnlyCollection<string>? sourceIds, int limit = 25) =>
        FindFiles(nameOrHash, sourceIds, limit, distinctRevisions: false);

    internal IReadOnlyList<IndexedFile> FindRevisionCandidates(
        string nameOrHash, IReadOnlyCollection<string>? sourceIds, int limit) =>
        FindFiles(nameOrHash, sourceIds, limit, distinctRevisions: true);

    private IReadOnlyList<IndexedFile> FindFiles(
        string nameOrHash, IReadOnlyCollection<string>? sourceIds, int limit, bool distinctRevisions)
    {
        string needle = (nameOrHash ?? string.Empty).Trim().Trim('"', '\\');
        var list = new List<IndexedFile>();
        if (needle.Length == 0 || limit <= 0 || sourceIds is { Count: 0 }) return list;
        EnsureSchema();
        bool hex = needle.Length >= 6 && needle.All(Uri.IsHexDigit);
        lock (_gate)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            const string exactSql = "f.name=$n COLLATE NOCASE OR ($hex=1 AND f.hash LIKE $h)";
            // Scope and exact-match priority must be applied before LIMIT; excluded
            // sources or newer partial names must not hide an authorized exact revision.
            const string columns = "f.id,f.source_id,f.path,f.name,f.hash,f.mtime_ticks,f.size";
            string matching = " FROM kn_files f WHERE (" + exactSql + " OR f.name LIKE $like ESCAPE '\\')"
                + AppendSourceRestriction(cmd, sourceIds, "f");
            string priority = "CASE WHEN (" + exactSql + ") THEN 1 ELSE 0 END";
            cmd.CommandText = distinctRevisions
                ? "WITH matches AS (SELECT " + columns + ", " + priority + " AS exact_match" + matching + "), "
                    + "ranked AS (SELECT *, ROW_NUMBER() OVER (PARTITION BY hash COLLATE NOCASE "
                    + "ORDER BY exact_match DESC, mtime_ticks DESC, id DESC) AS copy_rank FROM matches) "
                    + "SELECT id,source_id,path,name,hash,mtime_ticks,size FROM ranked "
                    + "WHERE copy_rank=1 AND exact_match=(SELECT MAX(exact_match) FROM matches) "
                    + "ORDER BY mtime_ticks DESC,id DESC LIMIT $limit;"
                : "SELECT " + columns + matching + " ORDER BY " + priority + " DESC, f.mtime_ticks DESC,f.id DESC LIMIT $limit;";
            cmd.Parameters.AddWithValue("$n", needle);
            cmd.Parameters.AddWithValue("$like", "%" + needle.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
            cmd.Parameters.AddWithValue("$hex", hex ? 1 : 0);
            cmd.Parameters.AddWithValue("$h", needle.ToUpperInvariant() + "%");
            cmd.Parameters.AddWithValue("$limit", Math.Min(500, limit));
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new IndexedFile(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetInt64(6)));
            }
        }
        // Revision resolution already applied exact-match precedence and
        // distinct content identities inside SQL, before its bounded result cap.
        if (distinctRevisions) return list;
        // An exact name beats a partial one.
        var exact = list.Where(f => f.Name.Equals(needle, StringComparison.OrdinalIgnoreCase) || (hex && f.Hash.StartsWith(needle, StringComparison.OrdinalIgnoreCase))).ToList();
        return (exact.Count > 0 ? exact : list).ToList();
    }

    internal sealed record IndexedOutlineRead(IReadOnlyList<string> Landmarks, bool Truncated, bool PreviousIndexedVersion);

    internal (IndexedFile? File, IndexedOutlineRead? Outline, bool Ambiguous) ReadIndexedOutline(
        string nameOrHash, IReadOnlyCollection<string> sourceIds, int limit)
    {
        string needle = (nameOrHash ?? string.Empty).Trim().Trim('"', '\\');
        if (limit is < 1 or > 100 || needle.Length == 0 || sourceIds.Count == 0) return default;
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction snapshot = connection.BeginTransaction(deferred: true);
            connection.CreateCollation("PARUX_OUTLINE_NAME", StringComparer.OrdinalIgnoreCase.Compare);
            IndexedFile selected;
            using (SqliteCommand lookup = connection.CreateCommand())
            {
                lookup.Transaction = snapshot;
                const string exact = "f.name=$n COLLATE PARUX_OUTLINE_NAME OR ($hex=1 AND f.hash LIKE $h)";
                // Unlike a revision diff, an outline describes one indexed
                // projection, not bytes shared by a set of possible copies.
                // Count withheld copies too so an eligible sibling cannot
                // silently substitute for a selected but withheld document.
                lookup.CommandText = "SELECT f.id,f.source_id,f.path,f.name,f.hash,f.mtime_ticks,f.size,"
                    + " CASE WHEN (" + exact + ") THEN 1 ELSE 0 END AS exact FROM kn_files f WHERE ("
                    + exact + " OR f.name LIKE $like ESCAPE '\\')"
                    + AppendSourceRestriction(lookup, sourceIds, "f") + " ORDER BY exact DESC,f.id LIMIT 2;";
                lookup.Parameters.AddWithValue("$n", needle);
                lookup.Parameters.AddWithValue("$like", "%" + needle.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
                lookup.Parameters.AddWithValue("$hex", needle.Length >= 6 && needle.All(Uri.IsHexDigit) ? 1 : 0);
                lookup.Parameters.AddWithValue("$h", needle.ToUpperInvariant() + "%");
                using SqliteDataReader rows = lookup.ExecuteReader();
                if (!rows.Read()) return default;
                selected = new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                    rows.GetString(4), rows.GetInt64(5), rows.GetInt64(6));
                long priority = rows.GetInt64(7);
                if (rows.Read() && rows.GetInt64(7) == priority) return (null, null, true);
            }
            return (selected, ReadIndexedOutline(connection, snapshot, selected, limit), false);
        }
    }

    internal IndexedOutlineRead? ReadIndexedOutline(IndexedFile expected, int limit)
    {
        if (limit is < 1 or > 100) return null;
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction snapshot = connection.BeginTransaction(deferred: true);
            return ReadIndexedOutline(connection, snapshot, expected, limit);
        }
    }

    private static IndexedOutlineRead? ReadIndexedOutline(SqliteConnection connection, SqliteTransaction snapshot,
        IndexedFile expected, int limit)
    {
        using SqliteCommand identity = connection.CreateCommand();
        identity.Transaction = snapshot;
        identity.CommandText = "SELECT source_id,path,name,hash,mtime_ticks,size,previous_indexed_version "
            + "FROM kn_files WHERE id=$f;";
        identity.Parameters.AddWithValue("$f", expected.Id);
        bool previous;
        using (SqliteDataReader row = identity.ExecuteReader())
        {
            if (!row.Read() || expected != new IndexedFile(expected.Id, row.GetString(0), row.GetString(1),
                row.GetString(2), row.GetString(3), row.GetInt64(4), row.GetInt64(5))) return null;
            previous = row.GetInt64(6) != 0;
        }

        // Work from coordinates only, never materializing document text. Archive
        // members can reuse page/slide numbers and are outside this first outline.
        using SqliteCommand read = connection.CreateCommand();
        read.Transaction = snapshot;
        read.CommandText = """
            WITH coords AS (
              SELECT k.ord,
                CASE WHEN k.sheet IS NOT NULL AND length(trim(k.sheet))>0 THEN 'Sheet'
                     WHEN k.slide > 0 THEN 'Slide'
                     WHEN k.page > 0 THEN 'Page'
                     WHEN length(trim(k.heading))>0 THEN 'Section' END AS kind,
                CASE WHEN k.sheet IS NOT NULL AND length(trim(k.sheet))>0 THEN k.sheet
                     WHEN k.slide > 0 THEN CAST(k.slide AS TEXT)
                     WHEN k.page > 0 THEN CAST(k.page AS TEXT)
                     ELSE k.heading END AS label
              FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id
              WHERE f.id=$f AND f.tier IN ('Structured','Text') AND k.ord>0
                AND (k.archive_member_path IS NULL OR k.archive_member_path='')
            )
            SELECT kind,substr(label,1,160),length(label)>160 FROM coords
            WHERE kind IS NOT NULL AND length(trim(label))>0
            GROUP BY kind,label COLLATE BINARY ORDER BY MIN(ord),kind,label COLLATE BINARY LIMIT $limit;
            """;
        read.Parameters.AddWithValue("$f", expected.Id);
        read.Parameters.AddWithValue("$limit", limit + 1);
        using SqliteDataReader coordinates = read.ExecuteReader();
        var landmarks = new List<string>(limit);
        int observed = 0;
        while (coordinates.Read())
        {
            if (observed++ == limit) return new(landmarks, Truncated: true, previous);
            string oneLine = string.Concat(coordinates.GetString(1).Select(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.LineSeparator
                    or System.Globalization.UnicodeCategory.ParagraphSeparator ? ' ' : c)).Trim();
            if (oneLine.Length > 0) landmarks.Add(coordinates.GetString(0) + ": " + oneLine
                + (coordinates.GetInt64(2) != 0 ? "…" : string.Empty));
        }
        return new(landmarks, Truncated: false, previous);
    }

    /// <summary>Cheap SQLite count for large-document workflows. Use before any
    /// operation that would otherwise materialize the whole 30k-page manual.</summary>
    public int PassageChunkCount(long fileId)
    {
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            return Convert.ToInt32(Scalar(c,
                "SELECT COUNT(*) FROM kn_chunks WHERE file_id=$f;",
                ("$f", fileId)));
        }
    }

    // Revision comparisons need readable content, not the separate
    // file/type/size/mtime fallback. The existing pin projection is unchanged.
    private const string ComparisonTierClause = " AND f.tier IN ('Text','Structured')";

    internal sealed record ComparisonRead(int FirstChunks, int SecondChunks,
        IReadOnlyList<IndexedPassage> First, IReadOnlyList<IndexedPassage> Second, bool Identical,
        bool ConflictingProjection = false);

    // The name lookups happen before this read. Reconfirm both exact revisions,
    // measure the cap, and read both sides on one SQLite snapshot.
    internal ComparisonRead? ReadComparison(IndexedFile first, IndexedFile second, int maxChunks)
    {
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            using SqliteTransaction snapshot = c.BeginTransaction(deferred: true);
            bool Matches(IndexedFile file)
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.Transaction = snapshot;
                cmd.CommandText = "SELECT source_id,path,name,hash,mtime_ticks,size FROM kn_files WHERE id=$f;";
                cmd.Parameters.AddWithValue("$f", file.Id);
                using SqliteDataReader row = cmd.ExecuteReader();
                return row.Read() && file == new IndexedFile(file.Id, row.GetString(0), row.GetString(1),
                    row.GetString(2), row.GetString(3), row.GetInt64(4), row.GetInt64(5));
            }

            if (!Matches(first) || !Matches(second)) return null;
            if (string.Equals(first.Hash, second.Hash, StringComparison.OrdinalIgnoreCase))
                return new(0, 0, [], [], Identical: true);

            int Count(long id)
            {
                using SqliteCommand cmd = c.CreateCommand();
                cmd.Transaction = snapshot;
                cmd.CommandText = "SELECT COUNT(*) FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id"
                    + " WHERE f.id=$f AND k.ord>0" + ComparisonTierClause + ";";
                cmd.Parameters.AddWithValue("$f", id);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }

            int firstChunks = Count(first.Id), secondChunks = Count(second.Id);
            if (firstChunks > maxChunks || secondChunks > maxChunks)
                return new(firstChunks, secondChunks, [], [], Identical: false);
            IReadOnlyList<IndexedPassage> oldPassages = ReadPassages(c, snapshot, first.Id, comparison: true, out bool oldConflict);
            if (oldConflict) return new(firstChunks, secondChunks, [], [], Identical: false, ConflictingProjection: true);
            IReadOnlyList<IndexedPassage> newPassages = ReadPassages(c, snapshot, second.Id, comparison: true, out bool newConflict);
            return newConflict
                ? new(firstChunks, secondChunks, [], [], Identical: false, ConflictingProjection: true)
                : new(firstChunks, secondChunks, oldPassages, newPassages, Identical: false);
        }
    }

    /// <summary>The text of one indexed file as passages (overlapping chunks are merged back).</summary>
    public IReadOnlyList<IndexedPassage> GetPassages(long fileId)
    {
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            return ReadPassages(c, null, fileId, comparison: false);
        }
    }

    // The regular and staged PDF writers both reserve ordinal zero for the
    // synthetic file-name chunk; a document heading is never an internal discriminator.
    private static IReadOnlyList<IndexedPassage> ReadPassages(SqliteConnection connection,
        SqliteTransaction? snapshot, long fileId, bool comparison) =>
        ReadPassages(connection, snapshot, fileId, comparison, out _);

    private static IReadOnlyList<IndexedPassage> ReadPassages(SqliteConnection connection,
        SqliteTransaction? snapshot, long fileId, bool comparison, out bool conflicting)
    {
        conflicting = false;
        var result = new List<IndexedPassage>();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = snapshot;
        cmd.CommandText = @"SELECT k.text,k.heading,k.page,k.sheet,k.cell_range,k.slide,k.char_offset,k.archive_member_path,k.ord
FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id WHERE f.id=$f AND k.ord>0"
            + (comparison ? ComparisonTierClause : string.Empty) + " ORDER BY k.ord;";
        cmd.Parameters.AddWithValue("$f", fileId);
        using SqliteDataReader r = cmd.ExecuteReader();
        DocumentPosition? groupPos = null;
        var merged = new StringBuilder();
        long groupStart = 0, expectedOrdinal = 1;
        Span<char> overlapBuffer = stackalloc char[256];
        void Flush() { if (groupPos != null && merged.Length > 0) result.Add(new IndexedPassage(merged.ToString(), groupPos)); groupPos = null; merged.Clear(); }
        while (r.Read())
        {
            string text = r.GetString(0);
            var pos = new DocumentPosition(r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(6))
            {
                ArchiveMemberPath = ArchiveMemberPathStorage.Decode(r.IsDBNull(7) ? null : r.GetString(7))
            };
            if (comparison && (pos.CharOffset < 0 || pos.CharOffset > long.MaxValue - text.Length
                || r.GetInt64(8) != expectedOrdinal++))
            {
                conflicting = true;
                return [];
            }
            bool continues = groupPos != null && SamePlace(groupPos, pos) && pos.CharOffset >= groupStart && pos.CharOffset <= groupStart + merged.Length;
            if (!continues)
            {
                Flush();
                groupPos = pos; groupStart = pos.CharOffset; merged.Append(text);
                continue;
            }
            int skip = (int)Math.Min(text.Length, groupStart + merged.Length - pos.CharOffset);
            if (comparison && skip > 0)
            {
                // A position is not proof of matching bytes. Compare the entire
                // UTF-16 overlap before joining; a contradiction admits neither side.
                int start = (int)(pos.CharOffset - groupStart);
                for (int checkedChars = 0; checkedChars < skip;)
                {
                    int take = Math.Min(skip - checkedChars, overlapBuffer.Length);
                    merged.CopyTo(start + checkedChars, overlapBuffer, take);
                    if (!overlapBuffer[..take].SequenceEqual(text.AsSpan(checkedChars, take)))
                    {
                        conflicting = true;
                        return [];
                    }
                    checkedChars += take;
                }
            }
            merged.Append(text, skip, text.Length - skip);
        }
        Flush();
        return result;
    }

    private static bool SamePlace(DocumentPosition a, DocumentPosition b) =>
        a.Page == b.Page && a.Sheet == b.Sheet && a.CellRange == b.CellRange && a.Slide == b.Slide && a.Heading == b.Heading &&
        a.ArchiveMemberPath.AsSpan().SequenceEqual(b.ArchiveMemberPath.AsSpan());

    /// <summary>Up to <paramref name="max"/> chunks of the chosen sources, in file order, as hits with a "scan" match label. Bounded; for whole-corpus checks.</summary>
    public IReadOnlyList<KnowledgeHit> ScanChunks(IReadOnlyCollection<string>? sourceIds, int max)
    {
        if (max <= 0 || sourceIds is { Count: 0 }) return Array.Empty<KnowledgeHit>();
        EnsureSchema();
        var hits = new List<KnowledgeHit>();
        lock (_gate)
        {
            using SqliteConnection c = Open();
            RegisterProjectionExtensionComparison(c);
            using SqliteCommand cmd = c.CreateCommand();
            // duplicate_of names an earlier observation, not a permanent
            // exclusion: its canonical file may have since been deleted,
            // replaced, or withheld. Use one live body from the same source
            // and digest with the same projection extension, preferring a canonical
            // body before applying LIMIT. Equal bytes can have different citations.
            cmd.CommandText = @"SELECT k.id,k.text,k.heading,k.page,k.sheet,k.cell_range,k.slide,k.char_offset,f.path,f.name,k.archive_member_path,f.previous_indexed_version,k.ord,f.tier
FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id
WHERE k.ord>0 AND (f.duplicate_of IS NULL OR NOT EXISTS (
    SELECT 1 FROM kn_searchable_files prior
    WHERE prior.source_id=f.source_id AND prior.hash=f.hash AND prior.id<>f.id
      AND kn_same_projection_extension(prior.name,f.name)
      AND (prior.duplicate_of IS NULL OR prior.id<f.id)
      AND EXISTS (SELECT 1 FROM kn_chunks prior_body WHERE prior_body.file_id=prior.id AND prior_body.ord>0)))"
                + AppendSourceRestriction(cmd, sourceIds, "f") + " ORDER BY f.id,k.ord LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", max);
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                var pos = new DocumentPosition(r.IsDBNull(3) ? null : r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetInt32(6), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(7))
                {
                    ArchiveMemberPath = ArchiveMemberPathStorage.Decode(r.IsDBNull(10) ? null : r.GetString(10))
                };
                hits.Add(new KnowledgeHit(r.GetInt64(0), r.GetString(8), r.GetString(9), r.GetString(1), pos, 1.0, "scan")
                {
                    IsPreviousIndexedVersion = r.GetInt64(11) != 0,
                    IndexedChunkOrdinal = r.GetInt64(12),
                    IndexedDocumentTier = r.IsDBNull(13) ? null : r.GetString(13)
                });
            }
        }
        return hits;
    }

    // ------------------------------------------------------------------------------------------------------ search

    private static readonly Regex IdentifierPattern = new(
        @"(?<![A-Za-z0-9])(0x[0-9A-Fa-f]{2,}x?|[A-Za-z][A-Za-z0-9]*[_\-.][A-Za-z0-9][A-Za-z0-9_\-.]*|[PCBU][0-9A-Fa-f]{4}(?:-[0-9A-Fa-f]{2})?|[A-Za-z]{2,}\d{3,}|[A-Z]{2,5}\d{1,2}|\d+[A-Za-z_][A-Za-z0-9_]*)(?![A-Za-z0-9])",
        RegexOptions.Compiled);
    private static readonly Regex FileNameLike = new(@"\.(asc|dbc|blf|cdd|a2l|arxml|odx|pdf|docx?|docm|dotx|dotm|xlsx?|xlsm|xlsb|xltx|pptx?|pptm|potx|odt|ods|odp|rtf|eml|msg|epub|html?|csv|tsv|txt|md|json|ya?ml|toml|ini|cfg|xml|log|zip|7z|esl|eslx|xscr|vbs|vba|bas|cls|py|js|ts|cs|java|go|rs|c|h|cpp|hpp|sh|ps1|bat|cmd|sql|m|ahk|can|cin|st|lua|tcl|ipynb|hex|s19|mf4|mdf|dll|exe)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Quoted = new("\"([^\"]{2,})\"", RegexOptions.Compiled);

    /// <summary>The identifiers (codes, parameters, DTCs, quoted phrases) a query asks for exactly.</summary>
    public static IReadOnlyList<string> ExactTerms(string query)
    {
        var terms = new List<string>();
        string rest = Quoted.Replace(query, " ");
        // A single-token filename in a longer question scopes the search; it
        // is not evidence for the subject. Preserve multiword quoted content
        // even when its last word looks like a filename.
        bool isQuestion = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length >= 4;
        foreach (Match m in Quoted.Matches(query))
        {
            string term = m.Groups[1].Value.Trim();
            bool quotedFile = isQuestion && !term.Any(char.IsWhiteSpace) && FileNameLike.IsMatch(term);
            if (term.Length > 0 && !quotedFile)
                terms.Add(term);
        }
        foreach (Match m in IdentifierPattern.Matches(rest))
            if (!(isQuestion && FileNameLike.IsMatch(m.Value.TrimEnd('.')))) terms.Add(m.Value);
        return terms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Phrase(string term) => "\"" + term.Replace("\"", "\"\"") + "\"";

    // The word tokenizer keeps '.' inside tokens (file names, versions), so a word that ends a sentence
    // is indexed with its full stop. Ask for both forms.
    private static string[] SentenceForms(string word)
    {
        string bare = word.TrimEnd('.');
        return bare.Length < 2 ? [word] : [bare, bare + "."];
    }

    public IReadOnlyList<KnowledgeHit> Search(string query, KnowledgeSearchMode mode = KnowledgeSearchMode.Auto, int topK = 10,
        IReadOnlyCollection<string>? sourceIds = null, CancellationToken ct = default) =>
        SearchCore(query, mode, topK, sourceIds, ct, namedFile: null);

    private IReadOnlyList<KnowledgeHit> SearchCore(string query, KnowledgeSearchMode mode, int topK,
        IReadOnlyCollection<string>? sourceIds, CancellationToken ct, NamedFileSelection? namedFile)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || sourceIds is { Count: 0 } || topK <= 0)
            return Array.Empty<KnowledgeHit>();
        EnsureSchema();
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<KnowledgeHit> Current(IReadOnlyList<KnowledgeHit> hits)
        {
            ct.ThrowIfCancellationRequested();
            return hits;
        }
        IReadOnlyList<string> exactTerms = ExactTerms(query);
        bool keywordOnly = mode == KnowledgeSearchMode.Keyword;
        if (keywordOnly) mode = KnowledgeSearchMode.Auto;
        bool semanticPossible = !keywordOnly && _embedder is { IsAvailable: true };

        if (mode == KnowledgeSearchMode.Auto)
        {
            if (exactTerms.Count > 0)
            {
                var exact = SearchExact(exactTerms, topK, sourceIds, ct, namedFile);
                ct.ThrowIfCancellationRequested();
                if (exact.Count > 0) return exact;       // identifiers win: no semantic noise around an exact code
            }
            mode = semanticPossible ? KnowledgeSearchMode.Hybrid : KnowledgeSearchMode.Lexical;
            // Automatic search may use a local reranker without an embedder.
            // An explicit Keyword fallback must not invoke any retrieval model.
            if (!keywordOnly && !semanticPossible && CanRerank())
            {
                int lexPool = Math.Max(topK, RerankCandidateCount(topK));
                return Current(Rerank(query, SearchLexical(query, lexPool, sourceIds, "lexical", ct, namedFile), topK, exactTerms, ct));
            }
        }
        switch (mode)
        {
            case KnowledgeSearchMode.Exact:
                return Current(SearchExact(exactTerms.Count > 0 ? exactTerms : new[] { query.Trim() }, topK, sourceIds, ct, namedFile));
            case KnowledgeSearchMode.Lexical:
                return Current(SearchLexical(query, topK, sourceIds, "lexical", ct, namedFile));
            case KnowledgeSearchMode.Semantic:
                return Current(SearchSemantic(query, topK, sourceIds, ct, namedFile));
            default:
            {
                bool rerank = CanRerank();
                int pool = rerank ? Math.Max(topK, RerankCandidateCount(topK)) : topK;
                var lexical = SearchLexical(query, Math.Max(topK * 3, pool), sourceIds, "lexical", ct, namedFile);
                ct.ThrowIfCancellationRequested();
                var semantic = SearchSemantic(query, Math.Max(topK * 3, pool), sourceIds, ct, namedFile);
                var fused = Fuse(pool, lexical, semantic);
                return Current(rerank ? Rerank(query, fused, topK, exactTerms, ct) : fused.Take(topK).ToList());
            }
        }
    }

    internal const int RerankMaxCandidates = 48;
    private const int RerankBatch = 8;

    /// <summary>N = max(k*4, 24), capped at 48.</summary>
    internal static int RerankCandidateCount(int topK) => Math.Min(RerankMaxCandidates, Math.Max(topK * 4, 24));

    private bool CanRerank()
    {
        try { return _reranker is { IsAvailable: true } && !GamingActive(); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Cross-encoder pass over the fused candidates. Provider failures, Gaming activation or incomplete scores fall back
    /// to the fused order. Caller cancellation stops the search rather than publishing a fallback. Hits that contain a queried identifier as a whole token are never demoted below
    /// hits that do not.
    /// </summary>
    private IReadOnlyList<KnowledgeHit> Rerank(string query, IReadOnlyList<KnowledgeHit> fused, int topK,
        IReadOnlyList<string> exactTerms, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (fused.Count < 2 || _reranker == null) return fused.Take(topK).ToList();
        try
        {
            int n = Math.Min(fused.Count, RerankCandidateCount(topK));
            var scores = new float?[n];
            for (int start = 0; start < n; start += RerankBatch)
            {
                ct.ThrowIfCancellationRequested();
                if (GamingActive()) return fused.Take(topK).ToList();
                int len = Math.Min(RerankBatch, n - start);
                var docs = new string[len];
                for (int i = 0; i < len; i++) docs[i] = fused[start + i].Text;
                IReadOnlyList<float?> batch = _reranker.TryScoreBatch(query, docs);
                ct.ThrowIfCancellationRequested();
                if (GamingActive() || batch.Count != len) return fused.Take(topK).ToList();
                for (int i = 0; i < len; i++) scores[start + i] = batch[i];
            }
            // A candidate the model could not score keeps its fused position relative to the others, after the scored ones.
            var order = Enumerable.Range(0, n)
                .OrderByDescending(i => scores[i].HasValue && float.IsFinite(scores[i]!.Value))
                .ThenByDescending(i => scores[i].HasValue && float.IsFinite(scores[i]!.Value) ? scores[i]!.Value : float.MinValue)
                .ThenBy(i => i)
                .Select(i => scores[i].HasValue && float.IsFinite(scores[i]!.Value)
                    ? fused[i] with { Relevance = scores[i]!.Value }
                    : fused[i]);
            IEnumerable<KnowledgeHit> ranked = order;
            if (exactTerms.Count > 0)
                ranked = ranked.Where(h => HasWholeToken(h.Text, exactTerms)).Concat(ranked.Where(h => !HasWholeToken(h.Text, exactTerms)));
            return ranked.Concat(fused.Skip(n)).Take(topK).ToList();
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return fused.Take(topK).ToList();
        }
    }

    private static bool HasWholeToken(string text, IReadOnlyList<string> terms)
    {
        foreach (string term in terms)
        {
            int at = 0;
            while ((at = text.IndexOf(term, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                bool leftOk = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
                int end = at + term.Length;
                bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
                if (leftOk && rightOk) return true;
                at++;
            }
        }
        return false;
    }

    private static IReadOnlyList<KnowledgeHit> Fuse(int topK, params IReadOnlyList<KnowledgeHit>[] lists)
    {
        const double k = 60;
        var score = new Dictionary<long, double>();
        var first = new Dictionary<long, KnowledgeHit>();
        foreach (var list in lists)
            for (int rank = 0; rank < list.Count; rank++)
            {
                KnowledgeHit h = list[rank];
                score[h.ChunkId] = score.GetValueOrDefault(h.ChunkId) + 1.0 / (k + rank + 1);
                first.TryAdd(h.ChunkId, h);
            }
        return score.OrderByDescending(p => p.Value).Take(topK).Select(p => first[p.Key] with { Score = p.Value, Match = "hybrid" }).ToList();
    }

    private IReadOnlyList<KnowledgeHit> SearchExact(IReadOnlyList<string> terms, int topK, IReadOnlyCollection<string>? sources,
        CancellationToken ct, NamedFileSelection? namedFile)
    {
        ct.ThrowIfCancellationRequested();
        var hits = new Dictionary<long, KnowledgeHit>();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection c = Open();
            foreach (string term in terms)
            {
                ct.ThrowIfCancellationRequested();
                if (_hasFts5)
                {
                    Collect(c, "SELECT rowid, bm25(kn_fts,1.0,3.0) FROM kn_fts WHERE kn_fts MATCH $q ORDER BY 2 LIMIT $n;", Phrase(term), topK * 3, sources, hits, "exact", 2.0, ct, namedFile);
                    if (term.Length >= 3)
                        Collect(c, "SELECT rowid, bm25(kn_tri) FROM kn_tri WHERE kn_tri MATCH $q ORDER BY 2 LIMIT $n;", Phrase(term), topK * 3, sources, hits, "exact", 1.0, ct, namedFile);
                }
                else CollectScan(c, term, topK * 3, sources, hits, ct, namedFile);
            }
        }
        ct.ThrowIfCancellationRequested();
        var ranked = hits.Values.OrderByDescending(h => h.Score).ToList();
        if (terms.Count == 1)
        {
            // Search still shows filename, heading and similar-code matches.
            // Promote actual cited text within the bounded FTS/scan candidate
            // pool before the outer result limit can hide it.
            var evidence = new List<KnowledgeHit>();
            var related = new List<KnowledgeHit>();
            foreach (KnowledgeHit hit in ranked)
            {
                ct.ThrowIfCancellationRequested();
                if (DocumentExactEvidence.IsPassage(hit) && DocumentExactEvidence.ContainsWholeTerm(hit.Text, terms[0]))
                    evidence.Add(hit);
                else
                    related.Add(hit);
            }
            return evidence.Concat(related).Take(topK).ToList();
        }
        if (terms.Count > 1 && terms.Count <= topK)
        {
            // Corpus-frequency skew must not hide the less frequent second
            // invoice/revision/code in a comparison. Each term had its own
            // pre-LIMIT FTS query above; preserve its best evidenced passage
            // before filling the remaining slots by normal ranking.
            var balanced = new List<KnowledgeHit>();
            var chosen = new HashSet<long>();
            foreach (string term in terms)
            {
                ct.ThrowIfCancellationRequested();
                KnowledgeHit? candidate = ranked.FirstOrDefault(h => DocumentExactEvidence.IsPassage(h)
                    && DocumentExactEvidence.ContainsWholeTerm(h.Text, term));
                if (candidate != null && chosen.Add(candidate.ChunkId))
                    balanced.Add(candidate);
            }
            balanced.AddRange(ranked.Where(h => chosen.Add(h.ChunkId)));
            return balanced.Take(topK).ToList();
        }
        return ranked.Take(topK).ToList();
    }

    private IReadOnlyList<KnowledgeHit> SearchLexical(string query, int topK, IReadOnlyCollection<string>? sources, string label,
        CancellationToken ct, NamedFileSelection? namedFile)
    {
        ct.ThrowIfCancellationRequested();
        string[] words = Regex.Matches(query, @"[\p{L}\p{N}_\-.]{2,}").Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (words.Length == 0) return Array.Empty<KnowledgeHit>();
        var hits = new Dictionary<long, KnowledgeHit>();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection c = Open();
            if (_hasFts5)
                Collect(c, "SELECT rowid, bm25(kn_fts,1.0,3.0) FROM kn_fts WHERE kn_fts MATCH $q ORDER BY 2 LIMIT $n;", string.Join(" OR ", words.SelectMany(SentenceForms).Distinct(StringComparer.OrdinalIgnoreCase).Select(Phrase)), topK, sources, hits, label, 1.0, ct, namedFile);
            else foreach (string w in words) CollectScan(c, w, topK, sources, hits, ct, namedFile);
        }
        ct.ThrowIfCancellationRequested();
        return hits.Values.OrderByDescending(h => h.Score).Take(topK).ToList();
    }

    private IReadOnlyList<KnowledgeHit> SearchSemantic(string query, int topK, IReadOnlyCollection<string>? sources, CancellationToken ct, NamedFileSelection? namedFile)
    {
        ct.ThrowIfCancellationRequested();
        var switchable = _embedder as SwitchableEmbedder;
        object? selection = switchable?.SelectionStamp;
        IRetrievalEmbeddingProvider? provider = switchable is not null ? switchable.AvailablePinnedProvider()
            : _embedder is { IsAvailable: true } available ? available : null;
        if (provider is null) return Array.Empty<KnowledgeHit>();
        var identity = provider.Identity;
        float threshold = provider.RelevanceThreshold;
        bool ProviderStillCurrent() => provider.IsAvailable && provider.Identity == identity
            && (switchable is null || (ReferenceEquals(switchable.SelectionStamp, selection)
                && switchable.IsSelectedProvider(provider) && ReferenceEquals(switchable.SelectionStamp, selection)));

        ct.ThrowIfCancellationRequested();
        if (!ProviderStillCurrent()) return Array.Empty<KnowledgeHit>();
        float[]? q = provider.TryEmbed(query);
        ct.ThrowIfCancellationRequested();
        if (q == null || q.Length != identity.Dimensions || !q.All(float.IsFinite) ||
            !ProviderStillCurrent()) return Array.Empty<KnowledgeHit>();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!ProviderStillCurrent())
                return Array.Empty<KnowledgeHit>();
            using SqliteConnection c = Open();
            // Global accelerators are not scoped to the admitted file version.
            var accelerated = namedFile is null ? TryAnnSearch(c, q, topK, sources, identity.StableKey, threshold, ct) : null;
            ct.ThrowIfCancellationRequested();
            if (!ProviderStillCurrent()) return Array.Empty<KnowledgeHit>();
            if (accelerated != null) return accelerated;
            string? revision = TryReadExactSemanticRevision(c);
            if (revision == null) return Array.Empty<KnowledgeHit>();
            var best = VectorScores(c, q, topK, sources, identity.StableKey, threshold, ct, namedFile: namedFile);
            if (!ProviderStillCurrent())
                return Array.Empty<KnowledgeHit>();
            BeforeExactSemanticHydrationForTests?.Invoke();
            var hits = new Dictionary<long, KnowledgeHit>();
            HydrateExactSemanticBatch(c, best, sources, hits, ct, namedFile);
            // Ranking and hydration use separate SQLite statements. A different index connection
            // can commit vector/membership changes between them even while this _gate is held.
            ct.ThrowIfCancellationRequested();
            if (revision != TryReadExactSemanticRevision(c) ||
                !ProviderStillCurrent())
                return Array.Empty<KnowledgeHit>();
            return hits.Values.OrderByDescending(h => h.Score).ThenBy(h => h.ChunkId).ToList();
        }
    }

    private static string? TryReadExactSemanticRevision(SqliteConnection connection)
    {
        try { return AnnRevision(connection); }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException)
        {
            // An unverifiable vector view cannot supply semantic hits; hybrid retains lexical results.
            return null;
        }
    }

    private const int ExactSemanticHydrationBatchSize = 64;

    private static void HydrateExactSemanticBatch(SqliteConnection connection,
        IReadOnlyList<(long Id, double Score)> ranked, IReadOnlyCollection<string>? sources,
        Dictionary<long, KnowledgeHit> hits, CancellationToken ct, NamedFileSelection? namedFile)
    {
        ct.ThrowIfCancellationRequested();
        if (ranked.Count == 0) return;

        using SqliteCommand command = connection.CreateCommand();
        // Keep the small, ranked ID slice as the outer loop. Only the same
        // indexed chunks and searchable file versions as per-ID hydration are read.
        command.CommandText = "SELECT " + HydrationColumns + ",requested.key "
            + "FROM json_each($ranked) requested CROSS JOIN kn_chunks k ON k.id=requested.value "
            + "CROSS JOIN kn_searchable_files f ON f.id=k.file_id WHERE 1=1"
            + AppendNamedFileRestriction(command, namedFile, "f") + ";";
        var idsParameter = command.Parameters.Add("$ranked", SqliteType.Text);
        for (int first = 0; first < ranked.Count;)
        {
            ct.ThrowIfCancellationRequested();
            int length = Math.Min(ExactSemanticHydrationBatchSize, ranked.Count - first);
            var ids = new long[length];
            for (int i = 0; i < length; i++) ids[i] = ranked[first + i].Id;
            idsParameter.Value = System.Text.Json.JsonSerializer.Serialize(ids);
            var hydrated = new KnowledgeHit?[length];
            using (SqliteDataReader reader = command.ExecuteReader())
            {
                Func<bool> next = reader.Read;
                while (DocumentSearchReadFence.ReadCurrent(next, ct))
                {
                    int offset = reader.GetInt32(16);
                    var hit = ranked[first + offset];
                    if (sources is null || sources.Contains(reader.GetString(9)))
                        hydrated[offset] = ReadHydratedHit(reader, hit.Id, hit.Score, "semantic");
                }
            }

            // Observe ranked order without requiring SQLite to sort or
            // materialize the text projection before returning its first row.
            foreach (KnowledgeHit? hit in hydrated)
            {
                ct.ThrowIfCancellationRequested();
                if (hit is null) continue;
                if (hits.TryGetValue(hit.ChunkId, out KnowledgeHit? known))
                    hits[hit.ChunkId] = known with { Score = known.Score + hit.Score };
                else hits.Add(hit.ChunkId, hit);
            }
            first += length;
        }
    }

    private static double Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = a.Length, i = 0, width = Vector<float>.Count;
        var acc = Vector<float>.Zero;
        for (; i <= n - width; i += width)
            acc += new Vector<float>(a.Slice(i, width)) * new Vector<float>(b.Slice(i, width));
        double sum = Vector.Dot(acc, Vector<float>.One);
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    private void Collect(SqliteConnection c, string sql, string match, int limit, IReadOnlyCollection<string>? sources,
        Dictionary<long, KnowledgeHit> hits, string label, double boost, CancellationToken ct, NamedFileSelection? namedFile)
    {
        ct.ThrowIfCancellationRequested();
        var ranked = new List<(long id, double bm25)>();
        try
        {
            using SqliteCommand cmd = c.CreateCommand();
            string table = sql.Contains("FROM kn_tri ", StringComparison.Ordinal)
                ? "kn_tri" : "kn_fts";
            // Before ranking LIMIT, constrain both selected folders and eligible
            // extraction versions. Otherwise stale archive hits can displace live ones.
            sql = sql.Replace("SELECT rowid,", "SELECT " + table + ".rowid,", StringComparison.Ordinal)
                .Replace("FROM " + table + " WHERE",
                    "FROM " + table + " JOIN kn_chunks kscope ON kscope.id=" + table
                    + ".rowid JOIN kn_searchable_files fscope ON fscope.id=kscope.file_id WHERE",
                    StringComparison.Ordinal);
            string where = AppendSourceRestriction(cmd, sources, "fscope") + AppendNamedFileRestriction(cmd, namedFile, "fscope");
            sql = sql.Replace(" ORDER BY 2", where + " ORDER BY 2", StringComparison.Ordinal);
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$q", match); cmd.Parameters.AddWithValue("$n", limit);
            ct.ThrowIfCancellationRequested();
            using SqliteDataReader r = cmd.ExecuteReader();
            Func<bool> next = r.Read;
            while (DocumentSearchReadFence.ReadCurrent(next, ct))
                ranked.Add((r.GetInt64(0), r.GetDouble(1)));
        }
        catch (SqliteException)
        {
            ct.ThrowIfCancellationRequested();
            return; // An unparsable MATCH string never breaks a non-cancelled search.
        }
        if (ranked.Count == 0) return;
        // Reuse the same prepared SQLite lookup for this ranked batch. Keep
        // hydration order and the per-hit cancellation and scope checks.
        using SqliteCommand hydration = CreateHydrationCommand(c, namedFile);
        foreach ((long id, double bm25) in ranked)
            Hydrate(c, id, boost * (1.0 + Math.Min(Math.Max(-bm25, 0), 50) / 50.0), label, sources, hits, ct,
                namedFile, hydration);   // bm25() is negative: lower = better
    }

    private void CollectScan(SqliteConnection c, string term, int limit, IReadOnlyCollection<string>? sources,
        Dictionary<long, KnowledgeHit> hits, CancellationToken ct, NamedFileSelection? namedFile)
    {
        ct.ThrowIfCancellationRequested();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "SELECT k.id FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id "
            + "WHERE k.text LIKE $q ESCAPE '\\'"
            + AppendSourceRestriction(cmd, sources, "f") + AppendNamedFileRestriction(cmd, namedFile, "f") + " LIMIT $n;";
        cmd.Parameters.AddWithValue("$q", "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        cmd.Parameters.AddWithValue("$n", limit);
        var ids = new List<long>();
        ct.ThrowIfCancellationRequested();
        using (SqliteDataReader r = cmd.ExecuteReader())
        {
            Func<bool> next = r.Read;
            while (DocumentSearchReadFence.ReadCurrent(next, ct)) ids.Add(r.GetInt64(0));
        }
        foreach (long id in ids) Hydrate(c, id, 1.0, "exact", sources, hits, ct, namedFile);
    }

    private static string AppendSourceRestriction(
        SqliteCommand command, IReadOnlyCollection<string>? sources, string fileAlias)
    {
        if (sources == null) return string.Empty;
        string[] ids = sources.Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return " AND 1=0";
        // SQLite's per-statement variable limit makes one-parameter-per-folder
        // fail at scale (historically at >900 sources, even in all-sources mode).
        // A single parameterized JSON array keeps arbitrary identifiers safe
        // (quotes, backslashes, Unicode), and evaluates the scope INSIDE SQL
        // before FTS LIMIT or semantic ranking, never after hydration.
        // FTS5-capable bundled SQLite also includes the JSON table functions.
        command.Parameters.AddWithValue("$allowedSourceIds", JsonSerializer.Serialize(ids));
        return " AND " + fileAlias
            + ".source_id IN (SELECT value FROM json_each($allowedSourceIds))";
    }

    private const string HydrationColumns = "k.text,k.heading,k.page,k.sheet,k.cell_range,k.slide,k.char_offset,f.path,f.name,f.source_id,k.archive_member_path,f.previous_indexed_version,f.id,f.hash,k.ord,f.tier";

    private static SqliteCommand CreateHydrationCommand(SqliteConnection connection, NamedFileSelection? namedFile)
    {
        SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT " + HydrationColumns
            + " FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id WHERE k.id=$i"
            + AppendNamedFileRestriction(command, namedFile, "f") + ";";
        command.Parameters.Add("$i", SqliteType.Integer);
        return command;
    }

    private void Hydrate(SqliteConnection c, long chunkId, double score, string label, IReadOnlyCollection<string>? sources,
        Dictionary<long, KnowledgeHit> hits, CancellationToken ct, NamedFileSelection? namedFile = null,
        SqliteCommand? reusable = null)
    {
        ct.ThrowIfCancellationRequested();
        if (hits.TryGetValue(chunkId, out KnowledgeHit? known)) { hits[chunkId] = known with { Score = known.Score + score }; return; }
        using SqliteCommand? owned = reusable is null ? CreateHydrationCommand(c, namedFile) : null;
        SqliteCommand cmd = reusable ?? owned!;
        cmd.Parameters["$i"].Value = chunkId;
        ct.ThrowIfCancellationRequested();
        using SqliteDataReader r = cmd.ExecuteReader();
        if (!DocumentSearchReadFence.ReadCurrent(r.Read, ct)) return;
        if (sources != null && !sources.Contains(r.GetString(9))) return;
        hits[chunkId] = ReadHydratedHit(r, chunkId, score, label);
    }

    private static KnowledgeHit ReadHydratedHit(SqliteDataReader r, long chunkId, double score, string label)
    {
        var pos = new DocumentPosition(r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
            r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(6))
        {
            ArchiveMemberPath = ArchiveMemberPathStorage.Decode(r.IsDBNull(10) ? null : r.GetString(10))
        };
        return new KnowledgeHit(chunkId, r.GetString(7), r.GetString(8), r.GetString(0), pos, score, label)
        {
            IsPreviousIndexedVersion = r.GetInt64(11) != 0,
            IndexedSourceId = r.GetString(9),
            IndexedFileId = r.GetInt64(12),
            IndexedFileHash = r.GetString(13),
            IndexedChunkOrdinal = r.GetInt64(14),
            IndexedDocumentTier = r.IsDBNull(15) ? null : r.GetString(15)
        };
    }
}
