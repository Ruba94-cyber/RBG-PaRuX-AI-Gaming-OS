using System.Collections.Concurrent;
using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

public sealed record KnowledgeJobStatus(string SourceId, string State, IndexProgress? Progress, string? Error, DateTime UpdatedUtc)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ControlRevision { get; init; }
    internal Guid? IndexAdmissionRevision { get; init; }
    internal bool ProblemReviewEligible { get; init; }
}

/// <summary>Lets the context engine ask the knowledge index without a constructor change (set once at start-up).</summary>
public static class KnowledgeContextProvider
{
    public static KnowledgeJobService? Current { get; set; }

    /// <summary>Position-bearing hits for chat, or null when Standard may fall back to the classic store.</summary>
    public static IReadOnlyList<KnowledgeHit>? TrySearch(string query, int topK, IReadOnlyCollection<string>? sourceIds = null,
        CancellationToken cancellationToken = default) =>
        SearchForChat(query, topK, sourceIds, cancellationToken).Hits;

    internal static (IReadOnlyList<KnowledgeHit>? Hits, bool KeywordOnly) SearchForChat(
        string query, int topK, IReadOnlyCollection<string>? sourceIds = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KnowledgeJobService? service = Current;
        // Observe the default once so a Classic fallback cannot re-interpret
        // a turn that began with the person's explicit keyword-only choice.
        bool keywordOnly = (service?.Settings ?? KnowledgeSettingsStore.Shared).Get()
            .EffectiveMode(null) == KnowledgeRetrievalModes.Keyword;
        bool corporate = CorporateMode.IsActive;
        IReadOnlyList<KnowledgeHit>? NoPositionedAnswer() => corporate ? Array.Empty<KnowledgeHit>() : null;
        try
        {
            // Corporate cannot fall back to classic chunks with no position/revision evidence.
            if (service == null || !service.HasData)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (NoPositionedAnswer(), keywordOnly);
            }
            IReadOnlyList<KnowledgeHit> hits = service.Index.Search(query,
                keywordOnly ? KnowledgeSearchMode.Keyword : KnowledgeSearchMode.Auto,
                topK, service.ScopedSourceIds(sourceIds), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return (hits.Count == 0 ? NoPositionedAnswer() : hits, keywordOnly);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (NoPositionedAnswer(), keywordOnly);
        }
    }
}

/// <summary>
/// Runs index jobs for the folders the person registered in the existing RAG source list (no second folder list). One job per
/// source, pausable and cancellable, at below-normal priority with an optional throttle so small PCs stay responsive.
/// Reads documents only; the index lives in the user's data root.
/// </summary>
public sealed partial class KnowledgeJobService : IDisposable
{
    private readonly RagStore _sources;
    private readonly KnowledgeSettingsStore _settings;
    private readonly EmbeddingService? _embeddings;
    private readonly IOcrEngine _ocr;
    private readonly IdleModelUnloader? _unloader;
    private readonly RerankerService? _reranker;
    private readonly IdleModelUnloader? _rerankerUnloader;
    private sealed class FolderJob(Func<bool> gamingActive, bool isWatchedRefresh)
    {
        public Guid Revision { get; } = Guid.NewGuid();
        public CancellationTokenSource Cts { get; } = new();
        public IndexControl Control { get; } = new(gamingActive);
        public bool IsWatchedRefresh { get; } = isWatchedRefresh;
        public FolderProblemScope? Registration { get; init; }
        public IReadOnlySet<string>? WatchedFilePaths { get; init; }
        public Task Task { get; set; } = System.Threading.Tasks.Task.CompletedTask;
        public Task? CancellationNotifications { get; private set; }
        public bool Finishing { get; set; }

        // Called under the ownership gate. CancelAsync signals immediately but runs any
        // registered callbacks outside the gate; worker retirement keeps the CTS alive.
        public void RequestStop()
        {
            if (!Finishing) CancellationNotifications ??= Cts.CancelAsync();
        }
    }

    // Admission and status ownership only. Decoder, hashing, SQLite and waits never run under this gate.
    private readonly object _folderJobGate = new();
    private readonly ConcurrentDictionary<string, FolderJob> _jobs = new();
    private volatile bool _disposed;
    private sealed class DeletionReservation(string? sourceId)
    {
        public string? SourceId { get; } = sourceId;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Covers(string id) => SourceId == null || StringComparer.Ordinal.Equals(SourceId, id);
    }
    private volatile DeletionReservation? _indexDeletion;
    private int _sourceRegistrationEpoch;
    internal TimeSpan DeletionStopTimeout { get; set; } = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, KnowledgeJobStatus> _status = new();

    public KnowledgeIndex Index { get; }
    public IRetrievalEmbeddingProvider? Embedder { get; }
    public IRetrievalRerankerProvider? Reranker { get; }
    public KnowledgeSettingsStore Settings => _settings;
    public KnowledgeEmbedderCatalog Embedders { get; }

    public KnowledgeJobService(RagStore sources, KnowledgeSettingsStore? settings = null, EmbeddingService? embeddings = null,
        KnowledgeIndex? index = null, IOcrEngine? ocr = null, IRetrievalEmbeddingProvider? embedder = null,
        IRetrievalRerankerProvider? reranker = null, KnowledgeEmbedderCatalog? embedderCatalog = null,
        RerankerService? rerankerService = null)
    {
        _sources = sources;
        _settings = settings ?? KnowledgeSettingsStore.Shared;
        _embeddings = embeddings;
        _ocr = ocr ?? new WindowsOcrEngine();
        // The person's search-method choice can switch the embedder off without uninstalling it.
        Embedders = embedderCatalog ?? new KnowledgeEmbedderCatalog(embedder == null ? Array.Empty<IRetrievalEmbeddingProvider>() : new[] { embedder });
        // Off only when every workspace is keyword-only; the embedder choice is resolved on each call.
        Embedder = Embedders.IsEmpty ? null : new SwitchableEmbedder(() => Embedders.Resolve(_settings.Get().EmbedderId)!,
            () => !_settings.Get().EmbeddingNeeded(), () => _settings.EmbeddingSelectionStamp);
        Reranker = reranker;
        Index = index ?? CreateIndex(PaRuXDataRoot.Combine("knowledge", "knowledge.db"), Embedder, BuildOptions(), reranker);
        if (embeddings != null)
            _unloader = new IdleModelUnloader(embeddings, () => CurrentPlan().IdleUnload);
        _reranker = rerankerService;
        if (_reranker != null)
            _rerankerUnloader = new IdleModelUnloader(_reranker, () => CurrentPlan().IdleUnload);
    }

    /// <summary>
    /// The only opportunistic low-memory reclaim action available to Corporate:
    /// dispose OUR idle ONNX retrieval sessions, not documents, indexes or system
    /// processes. Do not interfere with active indexing or in-flight ONNX calls.
    /// A later query transparently reloads exactly the same installed models.
    /// </summary>
    internal static bool MayReclaimIdleRetrieval(bool corporate, bool indexingBusy) =>
        corporate && !indexingBusy;

    public int ReleaseIdleRetrievalModelsForMemoryPressure()
    {
        if (!MayReclaimIdleRetrieval(CorporateMode.IsActive,
                !_jobs.IsEmpty))
            return 0;
        int released = Index.ReleaseAnn() ? 1 : 0;
        if (_embeddings?.UnloadIfIdle(TimeSpan.Zero) == true) released++;
        if (_reranker?.UnloadIfIdle(TimeSpan.Zero) == true) released++;
        return released;
    }

    public void Dispose()
    {
        List<Task> pending;
        lock (_folderJobGate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = _jobs.Values.Select(job => job.Task).ToList();
            if (_activeRecoveryTick is { } tick) pending.Add(tick.Task);
            if (_indexDeletion is { } deletion) pending.Add(deletion.Completion.Task);
            foreach (FolderJob job in _jobs.Values) job.RequestStop();
        }
        StopAutoRecovery();
        lock (_reembedGate)
        {
            if (_reembedTask is { IsCompleted: false } reembed) pending.Add(reembed);
            _reembedCts?.Cancel();
        }
        _unloader?.Dispose();
        _rerankerUnloader?.Dispose();
        if (pending.All(task => task.IsCompleted)) Index.Dispose();
        else _ = DisposeIndexAfterJobsAsync(pending);
    }

    private async Task DisposeIndexAfterJobsAsync(List<Task> pending)
    {
        // A decoder or provider can outlive shutdown briefly. Do not release the index
        // under it, or block Dispose indefinitely waiting for a synchronous decoder.
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Knowledge jobs did not shut down cleanly: " + ex.GetType().Name); }
        try { Index.Dispose(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Knowledge index did not dispose cleanly: " + ex.GetType().Name); }
    }

    /// <summary>The resource plan the current settings and this PC resolve to.</summary>
    public KnowledgeResourcePlan CurrentPlan() =>
        KnowledgeResourcePlan.Resolve(_settings.Get(), KnowledgeResourcePlan.DetectTotalRam(), KnowledgeResourcePlan.DetectDedicatedGpu(), Environment.ProcessorCount);

    /// <summary>Index options for the current settings: profile limits, thread cap and OCR only when the person opted in.</summary>
    public KnowledgeIndexOptions BuildOptions()
    {
        KnowledgeSettings settings = _settings.Get();
        KnowledgeResourcePlan plan = CurrentPlan();
        if (_embeddings != null) _embeddings.ThreadLimit = plan.EmbeddingThreads;
        return new KnowledgeIndexOptions
        {
            Plan = plan,
            EmbedBatchSize = plan.EmbedBatchSize,
            Limits = ExtractionLimits.Default with { Ocr = settings.OcrEnabled ? _ocr : null, OcrLanguage = settings.OcrLanguage }
        };
    }

    /// <summary>The default index. The embedder is what makes Semantic/Hybrid search work: without it the index is lexical-only
    /// (found in the Corporate Lite measurement run: 0 semantic hits for 50 queries).</summary>
    public static KnowledgeIndex CreateIndex(string dbPath, IRetrievalEmbeddingProvider? embedder, KnowledgeIndexOptions? options = null,
        IRetrievalRerankerProvider? reranker = null) =>
        new(dbPath, options ?? new KnowledgeIndexOptions { ThrottleMilliseconds = 5 }, embedder, reranker);

    public bool HasData
    {
        get
        {
            try
            {
                // One scoped, indexed SQLite EXISTS instead of two COUNT queries
                // and a new connection for each folder in a large company corpus.
                // Existence checks all registered sources; the separate retrieval gate still
                // excludes disabled ones. Preserve this distinction without loading display statistics.
                return Index.HasAnyIndexedChunks(_sources.ListSourceIds(enabledOnly: false));
            }
            catch (Exception) { return false; }
        }
    }

    public IReadOnlyCollection<string> EnabledSourceIds() => _sources.ListEnabledSourceIds();

    internal bool IsEnabledSource(string sourceId) =>
        IsExplicitSearchSourceId(sourceId) && _sources.IsEnabledSource(sourceId);

    private sealed record PinnedSourceRead<T>(T? Value) where T : class;

    internal T? WithPinnedDocumentSource<T>(string sourceId, Func<T> read) where T : class =>
        IsExplicitSearchSourceId(sourceId)
            ? _sources.WithEnabledDocumentSources(
                ids => new PinnedSourceRead<T>(ids.Contains(sourceId, StringComparer.Ordinal) ? read() : null), CancellationToken.None)?.Value
            : null;

    // Existing pins still name one exact selected source each. The shared
    // snapshot is a withdrawal fence, not authority to search other folders.
    internal T? WithPinnedDocumentBatch<T>(Func<IReadOnlyDictionary<string, WorkspacePinRegistration>, Func<bool>, T?> read) where T : class =>
        _sources.WithEnabledDocumentPinBatch((rows, isCurrent) =>
        {
            var enabled = rows.Where(row => IsExplicitSearchSourceId(row.Id)).ToDictionary(row => row.Id, StringComparer.Ordinal);
            return read(enabled, isCurrent);
        }, CancellationToken.None);

    /// <summary>The chosen sources that exist and are enabled; every enabled source when none are chosen.</summary>
    public IReadOnlyCollection<string> ScopedSourceIds(IReadOnlyCollection<string>? chosen)
    {
        IReadOnlyCollection<string> enabled = EnabledSourceIds();
        if (chosen == null || chosen.Count == 0) return enabled;
        // A large explicit scope may hold thousands of IDs. A HashSet
        // avoids a quadratic linear-list membership scan on every Chat turn.
        var selected = new HashSet<string>(chosen, StringComparer.Ordinal);
        return enabled.Where(selected.Contains).ToList();
    }

    // Keep the full Chat retrieval (including an optional exact overview)
    // inside one reviewed source interval. The callback runs without the
    // registry lock; an enabled-source transition retires its result.
    internal IReadOnlyList<KnowledgeHit>? WithChatDocumentSources(IReadOnlyCollection<string>? chosen,
        Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, string>, IReadOnlyList<KnowledgeHit>> search, CancellationToken ct)
    {
        var selected = chosen is { Count: > 0 } ? new HashSet<string>(chosen, StringComparer.Ordinal) : null;
        return _sources.WithEnabledDocumentSearch(search, ct, selected);
    }

    // Metadata only: the exact same enabled source gate and searchable-file view as Document Chat.
    // Scope must be intentional so an empty/invalid explicit selection cannot become all folders.
    internal string GetDocumentChatReadiness(string scope, IReadOnlyCollection<string> ids)
    {
        if (scope == "all")
        {
            if (ids.Count != 0) return "invalid_scope";
        }
        else if (scope != "selected" || ids.Count is < 1 or > 64 ||
            ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 200 || id.Any(char.IsControl)) ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            return "invalid_scope";

        IReadOnlyCollection<string> allowed = ScopedSourceIds(scope == "all" ? null : ids);
        if (scope == "selected" && allowed.Count != ids.Count) return "scope_unavailable";
        if (allowed.Count == 0) return "no_sources";
        return Index.HasAnyIndexedChunks(allowed) ? "ready" : "not_indexed";
    }

    internal static bool IsExplicitSearchSourceId(string? sourceId) =>
        sourceId is { Length: > 0 and <= 200 } && !string.IsNullOrWhiteSpace(sourceId)
        && string.Equals(sourceId, sourceId.Trim(), StringComparison.Ordinal) && !sourceId.Any(char.IsControl);

    internal IReadOnlyList<KnowledgeHit>? SearchEnabledSources(string query, KnowledgeSearchMode mode, int topK, CancellationToken ct)
        => _sources.WithEnabledDocumentSearch(ids => Index.Search(query, mode, Math.Clamp(topK, 1, 50), ids, ct), ct);

    /// <summary>Single-source lookup; null means that exact scope cannot be used,
    /// never that the caller should fall back to the full index.</summary>
    internal IReadOnlyList<KnowledgeHit>? SearchSingleSource(string sourceId, string query, KnowledgeSearchMode mode, int topK,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsExplicitSearchSourceId(sourceId)) return null;
        return _sources.WithExactDocumentSource<IReadOnlyList<KnowledgeHit>>(sourceId,
            folder => SearchInsideRegisteredFolder(sourceId, folder, query, mode, topK, ct), ct);
    }

    internal IReadOnlyList<KnowledgeHit>? SearchReviewedSource(string sourceId, string registration, string query,
        KnowledgeSearchMode mode, int topK, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsExplicitSearchSourceId(sourceId)) return null;
        return _sources.WithReviewedDocumentSource<IReadOnlyList<KnowledgeHit>>(sourceId, registration,
            folder => SearchInsideRegisteredFolder(sourceId, folder, query, mode, topK, ct), ct);
    }

    private IReadOnlyList<KnowledgeHit>? SearchInsideRegisteredFolder(string sourceId, string folder, string query,
        KnowledgeSearchMode mode, int topK, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(folder)) return null;
        var hits = Index.Search(query, mode, Math.Clamp(topK, 1, 50), [sourceId], ct);
        foreach (var hit in hits)
        {
            // A retained projection from a different registered root must not be published.
            if (!RagStore.IsDocumentProjectionInside(folder, hit.FilePath)) return null;
        }
        return hits;
    }

    // Progress<T> posts callbacks asynchronously; a late callback can overwrite
    // a terminal job state. Indexing reports sequentially, so publish inline.
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    // Manual Start remains idempotent. A watcher needs to know whether a fresh
    // scan was actually admitted, rather than counting a running scan as new.
    public bool Start(string sourceId) => TryStartFolder(sourceId, isWatchedRefresh: false) != WatchedFolderStart.Rejected;

    internal WatchedFolderStart TryStartWatchedFolder(string sourceId) => TryStartFolder(sourceId, isWatchedRefresh: true);

    internal WatchedFolderStart TryStartWatchedFolderWithFileHints(string sourceId, WatchedFolderFileHints? hints)
    {
        if (hints is null) return TryStartWatchedFolder(sourceId);
        return _sources.WithIndexFolderRegistration<WatchedStart>(sourceId, (folder, registration, reset) =>
        {
            if (!hints.MatchesSelection(sourceId, folder, registration)
                || SensitivePathPolicy.EvaluateFolder(folder).Verdict == SensitiveVerdict.Blocked) return null;
            lock (_folderJobGate)
            {
                if (_disposed || IsDeleting(sourceId)) return null;
                return new(hints.Admit(sourceId, folder, registration, reset, exactPaths =>
                {
                    if (_jobs.ContainsKey(sourceId)) return WatchedFolderStart.Busy;
                    QueueFolderUnderGate(sourceId, folder, isWatchedRefresh: true,
                        new FolderProblemScope(registration, reset), exactPaths);
                    return WatchedFolderStart.Started;
                }));
            }
        }, CancellationToken.None)?.Outcome ?? WatchedFolderStart.Rejected;
    }

    private sealed record WatchedStart(WatchedFolderStart Outcome);

    internal ReviewedDocumentIndexProof? ReviewFolderIndex(string id, KnowledgeJobStatus? displayed, CancellationToken ct)
    {
        if (!IsExplicitSearchSourceId(id)) return null;
        return _sources.WithIndexFolderRegistration<ReviewedDocumentIndexProof>(id, (_, registration, resetGeneration) =>
        {
            lock (_folderJobGate)
            {
                if (_disposed || IsDeleting(id) || _jobs.ContainsKey(id) || !ReferenceEquals(Status(id), displayed)) return null;
                return new(registration, IndexStateStamp(registration, resetGeneration, displayed));
            }
        }, ct);
    }

    private sealed record FolderProblemScope(string Registration, long ResetGeneration);

    internal ReviewedDocumentIssues? ReviewFolderProblems(string id, ReviewedDocumentIndexProof review, CancellationToken ct)
    {
        if (!IsExplicitSearchSourceId(id) || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(review.Registration)
            || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(review.StateStamp)) return null;

        KnowledgeIndex.ProblemRun? Observe() => _sources.WithIndexFolderRegistration<KnowledgeIndex.ProblemRun>(
            id, (_, registration, resetGeneration) =>
            {
                lock (_folderJobGate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_disposed || IsDeleting(id) || _jobs.ContainsKey(id)
                        || Status(id) is not { State: "done", ProblemReviewEligible: true, IndexAdmissionRevision: Guid revision } terminal
                        || review.Registration != registration || review.StateStamp != IndexStateStamp(registration, resetGeneration, terminal))
                        return null;
                    return new(registration, resetGeneration, revision);
                }
            }, ct);

        KnowledgeIndex.ProblemRun? exact = Observe();
        if (exact is null) return null;
        ReviewedDocumentIssues? result = Index.ReviewProblems(id, exact, ct);
        return result is not null && Observe() == exact ? result : null;
    }

    private readonly Guid _reviewedIndexEpoch = Guid.NewGuid();

    private string IndexStateStamp(string registration, long resetGeneration, KnowledgeJobStatus? status)
    {
        string payload = FormattableString.Invariant(
            $"parux-reviewed-folder-index-v1/{_reviewedIndexEpoch:D}/{registration}/{resetGeneration}/{status?.IndexAdmissionRevision ?? Guid.Empty:D}");
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(payload)));
    }

    internal ReviewedDocumentIndexReceipt? StartReviewedFolderIndex(string id, ReviewedDocumentIndexProof review, CancellationToken ct)
    {
        if (!IsExplicitSearchSourceId(id) || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(review.Registration)
            || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(review.StateStamp)) return null;
        return _sources.WithIndexFolderRegistration<ReviewedDocumentIndexReceipt>(id, (folder, registration, resetGeneration) =>
        {
            if (!string.Equals(review.Registration, registration, StringComparison.Ordinal)
                || SensitivePathPolicy.EvaluateFolder(folder).Verdict == SensitiveVerdict.Blocked) return null;
            lock (_folderJobGate)
            {
                ct.ThrowIfCancellationRequested();
                if (_disposed || IsDeleting(id) || _jobs.ContainsKey(id)
                    || !string.Equals(review.StateStamp, IndexStateStamp(registration, resetGeneration, Status(id)), StringComparison.Ordinal))
                    return null;
                FolderJob job = QueueFolderUnderGate(id, folder, isWatchedRefresh: false, new FolderProblemScope(registration, resetGeneration));
                return new(registration, job.Revision);
            }
        }, ct);
    }

    private WatchedFolderStart TryStartFolder(string sourceId, bool isWatchedRefresh)
    {
        while (true)
        {
            if (_disposed || IsDeleting(sourceId)) return WatchedFolderStart.Rejected;
            int sourceEpoch = Volatile.Read(ref _sourceRegistrationEpoch);
            RagSourceDto? source = _sources.ListSources().Find(s => s.Id == sourceId);
            if (source == null) return WatchedFolderStart.Rejected;
            bool blocked = SensitivePathPolicy.EvaluateFolder(source.FolderPath).Verdict == SensitiveVerdict.Blocked;
            // Bind diagnostics only when the legacy admission snapshot names the exact
            // registry observation. An old or unbound run may still index as before.
            FolderProblemScope? problems = _sources.WithIndexFolderRegistration<FolderProblemScope>(sourceId,
                (folder, registration, reset) => folder == source.FolderPath
                    && registration == ReviewedDocumentSearchScope.Fingerprint(sourceId, folder, source.AddedUtc)
                    ? new(registration, reset) : null, CancellationToken.None);

            lock (_folderJobGate)
            {
                if (_disposed || IsDeleting(sourceId)) return WatchedFolderStart.Rejected;
                // Reload only if a registry mutation raced the snapshot. Never admit a stale
                // folder after unregister, while still allowing different sources to start.
                if (sourceEpoch != _sourceRegistrationEpoch) continue;
                if (_jobs.ContainsKey(sourceId)) return WatchedFolderStart.Busy;
                if (blocked)
                {
                    _status[sourceId] = new KnowledgeJobStatus(sourceId, "failed", null, "blocked_sensitive_path", DateTime.UtcNow);
                    return WatchedFolderStart.Rejected;
                }

                QueueFolderUnderGate(sourceId, source.FolderPath, isWatchedRefresh, problems);
                return WatchedFolderStart.Started;
            }
        }
    }

    private FolderJob QueueFolderUnderGate(string sourceId, string folder, bool isWatchedRefresh, FolderProblemScope? problems,
        IReadOnlySet<string>? watchedFilePaths = null)
    {
        var job = new FolderJob(() => GamingActive(), isWatchedRefresh)
        {
            Registration = problems, WatchedFilePaths = watchedFilePaths
        };
        _jobs[sourceId] = job;
        _status[sourceId] = new KnowledgeJobStatus(sourceId, "running", null, null, DateTime.UtcNow)
            { ControlRevision = job.Revision, IndexAdmissionRevision = job.Revision };
        job.Task = Task.Run(() => RunFolderJobAsync(sourceId, folder, job, problems));
        return job;
    }

    private async Task RunFolderJobAsync(string sourceId, string folder, FolderJob job, FolderProblemScope? problems)
    {
        IndexProgress? lastProgress = null;
        var progress = new InlineProgress<IndexProgress>(p =>
        {
            lastProgress = p;
            // Only the owner publishes its terminal state, together with retiring the reservation.
            if (p.State is "done" or "cancelled") return;
            lock (_folderJobGate)
                if (ReferenceEquals(_jobs.GetValueOrDefault(sourceId), job))
                    _status[sourceId] = new KnowledgeJobStatus(sourceId, p.State, p, null, DateTime.UtcNow) { ControlRevision = job.Revision, IndexAdmissionRevision = job.Revision };
        });
        KnowledgeJobStatus final;
        try
        {
            CancellationToken ct = job.Cts.Token;
            ct.ThrowIfCancellationRequested();
            Index.UpdateOptions(BuildOptions());
            IndexProgress result = await (problems is not null
                ? Index.IndexFolderWithProblemReviewAsync(sourceId, folder, progress, job.Control, job.IsWatchedRefresh, ct,
                    new(problems.Registration, problems.ResetGeneration, job.Revision), job.WatchedFilePaths)
                : job.IsWatchedRefresh
                    ? Index.IndexWatchedFolderAsync(sourceId, folder, progress, job.Control, ct)
                    : Index.IndexFolderAsync(sourceId, folder, progress, job.Control, ct)).ConfigureAwait(false);
            final = new KnowledgeJobStatus(sourceId, result.State, result, null, DateTime.UtcNow);
        }
        catch (OperationCanceledException) { final = new KnowledgeJobStatus(sourceId, "cancelled", null, null, DateTime.UtcNow); }
        catch (Exception ex) when (KnowledgeIndex.IsIndexDiskFull(ex))
        {
            // Do not write to the full database to report this error. Committed documents and
            // completed PDF batches remain available; a fresh Start can use the checkpoints.
            final = new KnowledgeJobStatus(sourceId, "failed",
                lastProgress is null ? null : lastProgress with { State = "failed" },
                "index_disk_full", DateTime.UtcNow);
        }
        catch (Exception ex) { final = new KnowledgeJobStatus(sourceId, "failed", null, ex.GetType().Name, DateTime.UtcNow); }

        Task? cancellationNotifications;
        lock (_folderJobGate)
        {
            job.Finishing = true;
            cancellationNotifications = job.CancellationNotifications;
        }
        if (cancellationNotifications != null)
        {
            try { await cancellationNotifications.ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Folder indexing cancellation callback failed: " + ex.GetType().Name); }
        }
        lock (_folderJobGate)
        {
            if (ReferenceEquals(_jobs.GetValueOrDefault(sourceId), job))
            {
                _status[sourceId] = final with { IndexAdmissionRevision = job.Revision,
                    ProblemReviewEligible = problems is not null && final.State == "done" && !job.Cts.IsCancellationRequested };
                _jobs.TryRemove(sourceId, out _);
            }
            job.Cts.Dispose();
        }
        if (final.State == "done" && !_disposed)
            KickAutoRecovery();   // documents indexed while the model could not run are repaired once it can
    }

    // ---------------------------------------------------------------------------------------- retrieval mode and re-embed

    /// <summary>The search a workspace gets right now: its chosen mode, degraded honestly to keyword when no usable vectors exist.</summary>
    public KnowledgeEffectiveSearch ResolveSearch(string? workspace)
    {
        string requested = _settings.Get().EffectiveMode(workspace);
        if (requested == KnowledgeRetrievalModes.Keyword) return new(KnowledgeSearchMode.Keyword, requested, requested, null);
        if (Embedder is not { IsAvailable: true })
            return new(KnowledgeSearchMode.Keyword, KnowledgeRetrievalModes.Keyword, requested, "The search model is not installed or is switched off, so keyword search is used.");
        if (requested == KnowledgeRetrievalModes.Embedding)
            return Index.HasCurrentVectors()
                ? new(KnowledgeSearchMode.Semantic, requested, requested, null)
                : new(KnowledgeSearchMode.Keyword, KnowledgeRetrievalModes.Keyword, requested, "No passage has a vector from the chosen search model yet; re-embed the index. Keyword search is used meanwhile.");
        return new(KnowledgeSearchMode.Auto, requested, requested, null);
    }

    private readonly object _reembedGate = new();
    private CancellationTokenSource? _reembedCts;
    private Guid _reembedRevision;
    private Task? _reembedTask;
    private volatile KnowledgeReembedStatus _reembed = new("idle", 0, 0, 0, 0, 0, null, false, DateTime.UtcNow);

    public KnowledgeReembedStatus ReembedStatus => _reembed;
    public bool ReembedRunning { get { lock (_reembedGate) return _reembedTask is { IsCompleted: false }; } }

    /// <summary>Starts the bounded background re-embed. False with a reason when it cannot start; true when started or already running.</summary>
    public bool StartReembed(out string? refusal) => StartReembedCore(false, out refusal);

    private bool StartReembedCore(bool automatic, out string? refusal)
    {
        refusal = null;
        lock (_reembedGate)
        {
            if (_disposed) { refusal = "disposed"; return false; }
            if (_indexDeletion != null) { refusal = "knowledge_index_busy"; return false; }
            if (automatic && !_jobs.IsEmpty) { refusal = "indexing"; return false; }
            Task? predecessor = null;
            if (_reembedTask is { IsCompleted: false } running)
            {
                // A second automatic request, or any request while the person's own run is going, is the same single job.
                if (automatic || !_reembedAutomatic) return true;
                // The person asked for the full re-embed while the automatic repair runs: the repair yields (it is cancelled
                // between batches, nothing is lost) and the full run follows it, so there is still never more than one job.
                _reembedCts?.Cancel();
                predecessor = running;
            }
            if (GamingActive()) { refusal = "gaming_active"; return false; }
            if (Embedder is not { IsAvailable: true }) { refusal = "no_embedder"; return false; }
            Index.UpdateOptions(BuildOptions());
            var cts = new CancellationTokenSource();
            _reembedCts = cts;
            _reembedRevision = Guid.NewGuid();
            _reembedAutomatic = automatic;
            _reembed = new KnowledgeReembedStatus("running", 0, 0, 0, 0, 0, null, false, DateTime.UtcNow, automatic);
            void Publish(KnowledgeReembedStatus status)
            {
                // A manual run can supersede an automatic run while the old one unwinds.
                lock (_reembedGate)
                {
                    if (ReferenceEquals(_reembedCts, cts)) _reembed = status;
                }
            }
            var progress = new InlineProgress<KnowledgeReembedProgress>(p =>
                Publish(new KnowledgeReembedStatus("running", p.Processed, p.Updated, p.Failed, p.Total, 0, null, false, DateTime.UtcNow, automatic)));
            _reembedTask = Task.Run(async () =>
            {
                if (predecessor != null) { try { await predecessor.ConfigureAwait(false); } catch (Exception) { } }
                try
                {
                    string? deferral = null;
                    bool MayContinueBatch()
                    {
                        if (!GamingActive()) return true;
                        deferral = "gaming";
                        return false;
                    }

                    Func<CancellationToken, Task<bool>>? beforeBatch = automatic ? async ct =>
                    {
                        deferral = await RecoveryGateAsync(ct).ConfigureAwait(false);
                        return deferral is null;
                    } : null;
                    // The gate above may delay and the index may wait for a read. Reobserve
                    // resources after that work, just before a background provider invocation.
                    // Ordinary resource pressure does not cancel an already admitted batch.
                    bool MayStartAutomaticBatch()
                    {
                        deferral = RecoveryDeferral();
                        return deferral is null;
                    }

                    KnowledgeReembedResult r = await Index.ReembedAsync(progress, KnowledgeIndex.DefaultReembedLimit,
                        cts.Token, missingOnly: automatic, stopAfterEmptyBatches: automatic ? 2 : 0,
                        beforeBatch, MayContinueBatch, automatic ? MayStartAutomaticBatch : null).ConfigureAwait(false);
                    string state = r.Cancelled ? "cancelled" : r.RecoveredFromCorruption ? "recovered"
                        : deferral is not null ? "deferred" : r.ProviderChanged ? "superseded" : r.Remaining > 0 ? "partial" : "done";
                    Publish(new KnowledgeReembedStatus(state, r.Processed, r.Updated, r.Failed, r.Processed, r.Remaining,
                        state == "deferred" ? deferral == "gaming" ? "gaming_active" : deferral : null,
                        r.RecoveredFromCorruption, DateTime.UtcNow, automatic));
                    if (automatic) OnAutoRecoveryFinished(r, deferral, cts.IsCancellationRequested);
                    else if (deferral is null && !r.ProviderChanged) OnManualReembedFinished(r);
                }
                catch (Exception ex)
                {
                    Publish(new KnowledgeReembedStatus("failed", 0, 0, 0, 0, 0, ex.GetType().Name, false, DateTime.UtcNow, automatic));
                    if (automatic) OnAutoRecoveryFailed();
                }
                finally
                {
                    lock (_reembedGate)
                    {
                        if (ReferenceEquals(_reembedCts, cts)) _reembedCts = null;
                    }
                    cts.Dispose();
                }
            });
            return true;
        }
    }

    private bool _reembedAutomatic;

    /// <summary>The Gaming hard-off signal (the persisted marker); replaceable so tests need not touch the real marker file.</summary>
    internal Func<bool> GamingActive { get; set; } = GamingHardOffWatch.MarkerActive;

    private int _benchmarkRunning;
    public bool TryBeginBenchmark() => Interlocked.CompareExchange(ref _benchmarkRunning, 1, 0) == 0;
    public void EndBenchmark() => Interlocked.Exchange(ref _benchmarkRunning, 0);

    internal KnowledgeReembedStatus ObserveReviewedReembed()
    {
        lock (_reembedGate)
        {
            return !_disposed && _reembedTask is { IsCompleted: false } && _reembedCts is { IsCancellationRequested: false }
                && _reembed.State == "running" && _reembedRevision != Guid.Empty
                ? _reembed with { ControlRevision = _reembedRevision } : _reembed;
        }
    }

    public bool CancelReembed() => CancelReembedCore(null);
    internal bool CancelReviewedReembed(Guid revision) => revision != Guid.Empty && CancelReembedCore(revision);

    private bool CancelReembedCore(Guid? revision)
    {
        lock (_reembedGate)
        {
            if (_reembedTask is not { IsCompleted: false } || _reembedCts is not { } cts || _reembed.State != "running"
                || (revision.HasValue && (_disposed || cts.IsCancellationRequested || revision != _reembedRevision))) return false;
            if (_reembedAutomatic) NoteAutoRecoveryCancelledByPerson();   // a person's Cancel is respected: no automatic restart
            cts.Cancel();
            return true;
        }
    }

    /// <summary>Test/shutdown helper: waits for the re-embed job to finish.</summary>
    public async Task WaitForReembedAsync(TimeSpan timeout)
    {
        Task? t; lock (_reembedGate) t = _reembedTask;
        if (t != null) await Task.WhenAny(t, Task.Delay(timeout)).ConfigureAwait(false);
    }

    public KnowledgeJobStatus? Status(string sourceId) => _status.TryGetValue(sourceId, out var s) ? s : null;
    public OcrAvailability OcrAvailability() => _ocr.CheckAvailability();

    public bool Pause(string id) => ControlFolderJob(id, job => job.Control.Pause());
    public bool Resume(string id) => ControlFolderJob(id, job => job.Control.Resume());
    public bool Cancel(string id) => ControlFolderJob(id, job => job.RequestStop());
    internal ReviewedDocumentIndexProof? ReviewFolderControl(string id, KnowledgeJobStatus? displayed, CancellationToken ct)
    {
        if (!IsExplicitSearchSourceId(id) || displayed is not { State: "running" or "paused", ControlRevision: Guid revision })
            return null;
        return _sources.WithIndexFolderRegistration<ReviewedDocumentIndexProof>(id, (_, registration, reset) =>
        {
            lock (_folderJobGate)
            {
                ct.ThrowIfCancellationRequested();
                return TryGetReviewedControlJob(id, registration, reset, revision) is not null
                    && Status(id) is { } current && current.ControlRevision == revision
                    && current.State == displayed.State
                    ? new(registration, IndexStateStamp(registration, reset, current)) : null;
            }
        }, ct);
    }

    internal bool ControlReviewedFolder(string id, ReviewedDocumentIndexControl request, CancellationToken ct)
    {
        if (!IsExplicitSearchSourceId(id) || request.Revision == Guid.Empty
            || request.Action is not ("pause" or "resume" or "stop") || request.Review is not { } review
            || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(review.Registration)
            || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(review.StateStamp)) return false;
        return _sources.WithIndexFolderRegistration<object>(id, (_, registration, reset) =>
        {
            lock (_folderJobGate)
            {
                ct.ThrowIfCancellationRequested();
                KnowledgeJobStatus? displayed = Status(id);
                if (TryGetReviewedControlJob(id, registration, reset, request.Revision) is not { } job
                    || displayed?.ControlRevision != request.Revision || review.Registration != registration
                    || review.StateStamp != IndexStateStamp(registration, reset, displayed)
                    || (request.Action == "pause" && displayed.State != "running")
                    || (request.Action == "resume" && displayed.State != "paused")
                    || (request.Action == "stop" && displayed.State is not ("running" or "paused")))
                    return null;
                if (request.Action == "pause") job.Control.Pause();
                else if (request.Action == "resume") job.Control.Resume();
                else job.RequestStop();
                return job;
            }
        }, ct) is not null;
    }

    // Caller holds the registry observation and then the folder job gate.
    private FolderJob? TryGetReviewedControlJob(string id, string registration, long reset, Guid revision) =>
        !_disposed && !IsDeleting(id) && _jobs.TryGetValue(id, out FolderJob? job) && !job.Finishing
            && !job.Cts.IsCancellationRequested && job.Revision == revision
            && job.Registration is { } scope && scope.Registration == registration
            && scope.ResetGeneration == reset ? job : null;

    internal bool CancelRun(string id, Guid revision) => ControlFolderJob(id, job => job.RequestStop(), revision);

    internal bool PauseRun(string id, Guid revision) =>
        ControlFolderJob(id, job => job.Control.Pause(), revision, refuseStopping: true);
    internal bool ResumeRun(string id, Guid revision) =>
        ControlFolderJob(id, job => job.Control.Resume(), revision, refuseStopping: true);

    private bool ControlFolderJob(string id, Action<FolderJob> control, Guid? expectedRevision = null,
        bool refuseStopping = false)
    {
        lock (_folderJobGate)
        {
            if (_disposed || !_jobs.TryGetValue(id, out FolderJob? job) || job.Finishing
                || !KnowledgeIndexRunControl.MatchesCurrent(expectedRevision, job.Revision)
                || (refuseStopping && job.Cts.IsCancellationRequested)) return false;
            control(job);
            return true;
        }
    }

    /// <summary>Removes one folder's indexed data only after its worker is confirmed stopped.</summary>
    public SecureDeletionResult Remove(string sourceId) => DeleteWhenQuiescent(sourceId);

    /// <summary>Scrubs the indexed source and unregisters its folder under one deletion reservation.</summary>
    internal void UnregisterSource(string sourceId) => DeleteWhenQuiescent(sourceId, unregister: true);

    /// <summary>Removes all indexed data and registrations only after all index writers are confirmed stopped.</summary>
    public SecureDeletionResult DeleteEverything() => DeleteWhenQuiescent(null);

    internal bool IsDeleting(string sourceId) => _indexDeletion?.Covers(sourceId) == true;

    private SecureDeletionResult DeleteWhenQuiescent(string? sourceId, bool unregister = false)
    {
        var reservation = new DeletionReservation(sourceId);
        var pending = new List<Task>();
        lock (_folderJobGate)
        {
            // SQLite scrub is index-wide. Serialize deletion requests, not unrelated ingestion jobs.
            if (_disposed || _indexDeletion != null) throw new KnowledgeIndexBusyException();
            _indexDeletion = reservation;
        }
        try
        {
            // No new re-embed can enter after publishing the reservation. Drain an already
            // admitted index-wide writer without cancelling the person's separate request.
            lock (_reembedGate)
                if (_reembedTask is { IsCompleted: false } reembed) pending.Add(reembed);
            lock (_folderJobGate)
            {
                if (_activeRecoveryTick is { } tick) pending.Add(tick.Task);
                foreach (var owned in _jobs)
                {
                    if (!reservation.Covers(owned.Key)) continue;
                    owned.Value.RequestStop();
                    pending.Add(owned.Value.Task);
                }
            }

            Task drain = Task.WhenAll(pending);
            try
            {
                if (!drain.Wait(DeletionStopTimeout)) throw new KnowledgeIndexBusyException();
            }
            catch (AggregateException) when (drain.IsCompleted)
            {
                // A faulted/cancelled worker is quiescent; the wait does not need it to succeed.
            }

            if (sourceId != null)
            {
                SecureDeletionResult result;
                try { result = Index.RemoveSource(sourceId); }
                catch (Exception ex) when (unregister && IsStorageFailure(ex))
                {
                    throw new KnowledgeSourceRemovalIncompleteException(indexScrubbed: false, ex);
                }
                _status.TryRemove(sourceId, out _);
                if (unregister)
                {
                    try { _sources.RemoveSource(sourceId); }
                    catch (Exception ex) when (IsStorageFailure(ex))
                    {
                        throw new KnowledgeSourceRemovalIncompleteException(indexScrubbed: true, ex);
                    }
                }
                return result;
            }
            SecureDeletionResult all = Index.DeleteEverything();
            _sources.RemoveAllSources();
            _status.Clear();
            return all;
        }
        finally
        {
            lock (_folderJobGate)
            {
                // A source snapshot captured before a registry-changing delete must be reloaded.
                if (sourceId == null || unregister) unchecked { _sourceRegistrationEpoch++; }
                _indexDeletion = null;
                reservation.Completion.SetResult();
            }
        }
    }

    private static bool IsStorageFailure(Exception ex) =>
        ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException;
}

internal sealed class KnowledgeIndexBusyException : InvalidOperationException
{
    internal const string UserMessage = "The knowledge index is busy. Try again after the current work finishes.";
    public KnowledgeIndexBusyException() : base(UserMessage) { }
}

internal sealed class KnowledgeSourceRemovalIncompleteException(bool indexScrubbed, Exception inner)
    : IOException(indexScrubbed
        ? "The index was removed, but source unregistration could not be confirmed. Retry to finish removal."
        : "Indexed source removal could not be confirmed. The source registration was retained; retry to finish removal.", inner)
{
    internal string Code => indexScrubbed ? "knowledge_source_unregister_incomplete" : "knowledge_source_index_scrub_incomplete";
}

internal static class KnowledgeSourceRemovalResponses
{
    internal static IResult Run(Func<IResult> remove)
    {
        try { return remove(); }
        catch (KnowledgeIndexBusyException)
        {
            return Results.Conflict(new { error = KnowledgeIndexBusyException.UserMessage, code = "knowledge_index_busy" });
        }
        catch (KnowledgeSourceRemovalIncompleteException ex)
        {
            System.Diagnostics.Trace.TraceWarning("Knowledge source removal incomplete: " + ex.Code);
            return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}

public sealed record KnowledgeReembedStatus(string State, int Processed, int Updated, int Failed, int Total, int Remaining, string? Error,
    bool RecoveredFromCorruption, DateTime UpdatedUtc, bool Automatic = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ControlRevision { get; init; }
}

public sealed class KnowledgeRetrievalUpdate
{
    public string? Workspace { get; set; }
    public string? Mode { get; set; }
    public string? EmbedderId { get; set; }
}

public sealed class KnowledgeBenchmarkRequest
{
    public int? Documents { get; set; }
    public int? Seed { get; set; }
}

public sealed class KnowledgeSettingsUpdate
{
    public bool? OcrEnabled { get; set; }
    public string? OcrLanguage { get; set; }
    public bool? StrictOffline { get; set; }
    public string? SearchMethod { get; set; }
    public string? Profile { get; set; }
}

public static class KnowledgeEndpoints
{
    private static object DescribePlan(KnowledgeJobService svc, string? workspace, bool reviewReembed = false)
    {
        KnowledgeSettings s = svc.Settings.Get();
        KnowledgeEffectiveSearch effective = svc.ResolveSearch(workspace);
        KnowledgeEmbeddingState state = svc.Index.EmbeddingState();
        return new
        {
            workspace = KnowledgeRetrievalModes.WorkspaceKey(workspace),
            modes = KnowledgeRetrievalModes.All,
            requestedMode = effective.RequestedMode, effectiveMode = effective.EffectiveMode, degradedReason = effective.DegradedReason,
            embedders = svc.Embedders.Options(s.EmbedderId),
            rerankerInstalled = svc.Reranker is { IsAvailable: true },
            embedding = new { state.EmbedderAvailable, state.TotalChunks, state.Current, state.Stale, state.Missing, needsReembed = state.NeedsReembed },
            reembed = reviewReembed ? svc.ObserveReviewedReembed() : svc.ReembedStatus,
            ann = svc.Index.AnnStatus(svc.EnabledSourceIds()),
            recovery = svc.RecoveryStatus,
            offlineBlocked = OfflinePolicy.IsBlocked(svc.Settings)
        };
    }

    internal static void MapReviewedReembedRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/knowledge/retrieval/plan",
            (string? workspace, bool? reviewReembed, KnowledgeJobService svc, HttpContext http) =>
            {
                bool reviewed = reviewReembed == true && DesktopOwnerRouteExtensions.IsDesktopOwner(http);
                if (reviewed) http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(DescribePlan(svc, workspace, reviewed));
            });
        app.MapPost("/api/v1/knowledge/reembed/cancel-reviewed",
            (Guid revision, KnowledgeJobService svc, HttpContext http) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return svc.CancelReviewedReembed(revision)
                    ? Results.NoContent() : Results.Conflict(new { error = "That re-embedding run changed or ended." });
            }).RequireDesktopOwner();
    }

    public static void MapKnowledgeEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/knowledge/chat-readiness", (HttpContext http, KnowledgeJobService svc) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var scope = http.Request.Query["scope"];
            var ids = http.Request.Query["id"];
            if (scope.Count != 1 || ids.Count > 64)
                return Results.BadRequest(new { state = "invalid_scope" });
            try
            {
                string state = svc.GetDocumentChatReadiness(scope[0] ?? "", ids.Select(id => id ?? "").ToArray());
                return state == "invalid_scope"
                    ? Results.BadRequest(new { state })
                    : Results.Ok(new { state });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or System.Text.Json.JsonException)
            {
                return Results.Json(new { state = "unknown" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireDesktopOwner();
        app.MapGet("/api/v1/knowledge/search", (string q, string? mode, int? k, string? workspace, bool? returnedDocumentGroups, bool? positionProof,
            HttpContext http, KnowledgeJobService svc, WebKnowledgeSources web, CancellationToken ct) =>
        {
            ct.ThrowIfCancellationRequested();
            http.Response.Headers.CacheControl = "no-store";
            var m = Enum.TryParse(mode, true, out KnowledgeSearchMode parsed) ? parsed : KnowledgeSearchMode.Auto;
            // An explicit mode is honoured; "auto" (the default) follows the workspace's chosen retrieval mode.
            if (string.IsNullOrWhiteSpace(mode) || m == KnowledgeSearchMode.Auto) m = svc.ResolveSearch(workspace).Mode;
            return svc.SearchEnabledSources(q ?? string.Empty, m, k ?? 10, ct) is { } hits
                ? SearchResult(hits, web, returnedDocumentGroups == true, SearchPositionProof.IsRequested(http, positionProof))
                : Results.Conflict(new { error = "The search could not confirm the enabled folder scope. Run it again, or reindex moved folders if it persists." });
        });
        // A separate route prevents an older Core from ignoring the selected source and searching everything.
        app.MapGet("/api/v1/knowledge/search-in-source", (string q, string? mode, int? k, string? sourceId, bool? returnedDocumentGroups,
            HttpContext http, KnowledgeJobService svc, WebKnowledgeSources web, CancellationToken ct) =>
        {
            ct.ThrowIfCancellationRequested();
            http.Response.Headers.CacheControl = "no-store";
            if (!KnowledgeJobService.IsExplicitSearchSourceId(sourceId) || http.Request.Query["sourceId"].Count != 1)
                return Results.BadRequest(new { error = "Choose one indexed source." });
            var m = Enum.TryParse(mode, true, out KnowledgeSearchMode parsed) && Enum.IsDefined(parsed)
                ? parsed : KnowledgeSearchMode.Auto;
            if (m == KnowledgeSearchMode.Auto) m = svc.ResolveSearch(null).Mode;
            return svc.SearchSingleSource(sourceId!, q, m, k ?? 10, ct) is { } hits
                ? SearchResult(hits, web, returnedDocumentGroups == true)
                : Results.Conflict(new { error = "That folder is no longer available for search. No other folder was searched." });
        }).RequireDesktopOwner();

        // A reviewed request must never degrade to the older ID-only route. The path
        // is not sent by the client; the Core verifies the commitment using its own registry.
        app.MapPost("/api/v1/knowledge/search-in-reviewed-source", (ReviewedDocumentSearchRequest request, bool? positionProof,
            HttpContext http, KnowledgeJobService svc, WebKnowledgeSources web, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            ct.ThrowIfCancellationRequested();
            if (!KnowledgeJobService.IsExplicitSearchSourceId(request.SourceId)
                || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(request.Registration)
                || request.Query is not { Length: > 0 and <= 4000 } || string.IsNullOrWhiteSpace(request.Query)
                || request.Limit is < 1 or > 50)
                return Results.BadRequest(new { error = "Choose one reviewed indexed folder." });
            var mode = Enum.TryParse(request.Mode, true, out KnowledgeSearchMode parsed) && Enum.IsDefined(parsed)
                ? parsed : KnowledgeSearchMode.Auto;
            if (mode == KnowledgeSearchMode.Auto) mode = svc.ResolveSearch(null).Mode;
            return svc.SearchReviewedSource(request.SourceId!, request.Registration!, request.Query,
                mode, request.Limit, ct) is { } hits
                ? SearchResult(hits, web, returnedDocumentGroups: true, positionProof: SearchPositionProof.IsRequested(http, positionProof))
                : Results.Conflict(new { error = "The reviewed folder changed. No other folder was searched." });
        }).RequireDesktopOwner();

        static IResult SearchResult(IReadOnlyList<KnowledgeHit> hits, WebKnowledgeSources web, bool returnedDocumentGroups,
            bool positionProof = false)
        {
            string?[]? tokens = returnedDocumentGroups ? ReturnedDocumentGroups.Create(hits) : null;
            return Results.Ok(hits.Select((h, i) =>
                SearchPositionProof.Project(h, web.TryGetUrl(h.FilePath), tokens?[i], positionProof)));
        }

        app.MapPost("/api/v1/knowledge/sources/{id}/index", (string id, KnowledgeJobService svc) =>
        {
            if (svc.Start(id)) return Results.Accepted();
            if (svc.IsDeleting(id)) return IndexBusy();
            return svc.Status(id)?.Error == "blocked_sensitive_path"
                ? Results.Json(new { error = "This folder holds credentials, keys or private application data and is not indexed.", code = "sensitive_blocked" }, statusCode: 403)
                : Results.NotFound(new { error = "RAG source not found" });
        }).RequireDesktopOwner();
        KnowledgeReviewedDocumentIndexEndpoints.MapStart(app);
        app.MapGet("/api/v1/knowledge/settings", (bool? probe, KnowledgeJobService svc) =>
        {
            KnowledgeSettings s = svc.Settings.Get();
            KnowledgeResourcePlan plan = svc.CurrentPlan();
            long ram = KnowledgeResourcePlan.DetectTotalRam();
            bool gpu = KnowledgeResourcePlan.DetectDedicatedGpu();
            OcrAvailability? ocr = null;
            if (probe == true)
            {
                try { ocr = svc.OcrAvailability(); }
                catch (Exception ex) when (WindowsOcrEngine.IsGamingRefusal(ex))
                {
                    // Honest state: the probe was not run because Gaming Mode is active (never cached, retry after Gaming).
                    ocr = OcrAvailability.No("Gaming Mode is active, so the OCR check is unavailable until Gaming ends.");
                }
            }
            return Results.Ok(new
            {
                ocrEnabled = s.OcrEnabled, ocrLanguage = s.OcrLanguage, strictOffline = s.StrictOffline || CorporateMode.IsActive,
                corporateOffline = CorporateMode.IsActive,
                profile = (s.Profile ?? plan.Profile).ToString(), profileIsAutomatic = s.Profile == null,
                recommendedProfile = KnowledgeResourcePlan.Recommend(ram, gpu).ToString(),
                embeddingThreads = plan.EmbeddingThreads, dutyCycle = plan.DutyCycle, memoryBudgetMb = plan.ManagedMemoryBudgetBytes >> 20,
                idleUnloadSeconds = (int)plan.IdleUnload.TotalSeconds, totalRamMb = ram >> 20, dedicatedGpu = gpu,
                ocr = ocr == null ? null : new { available = ocr.Available, reason = ocr.Reason, languages = ocr.Languages }
            });
        });
        app.MapPut("/api/v1/knowledge/settings", (KnowledgeSettingsUpdate update, KnowledgeJobService svc) =>
        {
            KnowledgeSettings s = svc.Settings.Get();
            if (update.OcrEnabled.HasValue) s.OcrEnabled = update.OcrEnabled.Value;
            if (update.OcrLanguage != null) s.OcrLanguage = update.OcrLanguage.Length == 0 ? null : update.OcrLanguage;
            if (update.StrictOffline.HasValue) s.StrictOffline = update.StrictOffline.Value;
            if (update.SearchMethod != null)
            {
                if (!KnowledgeSearchMethods.IsValid(update.SearchMethod)) return Results.BadRequest(new { error = "searchMethod must be auto or keyword." });
                s.SearchMethod = update.SearchMethod;
                // Keep the default workspace's per-workspace choice in step with the legacy toggle.
                s.WorkspaceRetrievalModes[KnowledgeRetrievalModes.DefaultWorkspace] =
                    KnowledgeSearchMethods.Normalize(update.SearchMethod) == KnowledgeSearchMethods.Keyword ? KnowledgeRetrievalModes.Keyword : KnowledgeRetrievalModes.Hybrid;
            }
            if (update.Profile != null)
            {
                if (update.Profile.Equals("auto", StringComparison.OrdinalIgnoreCase)) s.Profile = null;
                else if (Enum.TryParse(update.Profile, true, out KnowledgeProfile parsed)) s.Profile = parsed;
                else return Results.BadRequest(new { error = "profile must be auto, Eco, Balanced or Performance." });
            }
            svc.Settings.Save(s);
            svc.Index.UpdateOptions(svc.BuildOptions());
            return Results.NoContent();
        }).RequireDesktopOwner();
        // What search does right now (hybrid or keyword) and why, plus the method choices.
        app.MapGet("/api/v1/knowledge/retrieval", (KnowledgeJobService svc) =>
            Results.Ok(KnowledgeRetrieval.Describe(svc.Settings.Get().SearchMethod, svc.Embedder,
                svc.Reranker is { IsAvailable: true }, OfflinePolicy.IsBlocked(svc.Settings))));
        // Embedder picker + per-workspace retrieval mode + embedding state, in one truthful read.
        MapReviewedReembedRoutes(app);
        app.MapPut("/api/v1/knowledge/retrieval", (KnowledgeRetrievalUpdate update, KnowledgeJobService svc) =>
        {
            if (svc.ReembedRunning) return Results.Json(new { error = "A re-embed is running; cancel it or wait before changing the search model.", code = "reembed_running" }, statusCode: 409);
            KnowledgeSettings s = svc.Settings.Get();
            if (update.Mode != null)
            {
                if (!KnowledgeRetrievalModes.IsValid(update.Mode)) return Results.BadRequest(new { error = "mode must be keyword, embedding or hybrid." });
                string ws = KnowledgeRetrievalModes.WorkspaceKey(update.Workspace);
                s.WorkspaceRetrievalModes[ws] = KnowledgeRetrievalModes.Normalize(update.Mode);
                if (ws == KnowledgeRetrievalModes.DefaultWorkspace)
                    s.SearchMethod = s.WorkspaceRetrievalModes[ws] == KnowledgeRetrievalModes.Keyword ? KnowledgeSearchMethods.Keyword : KnowledgeSearchMethods.Auto;
            }
            if (update.EmbedderId != null)
            {
                KnowledgeEmbedderOption? option = svc.Embedders.Options(null).FirstOrDefault(o => string.Equals(o.Id, update.EmbedderId, StringComparison.OrdinalIgnoreCase));
                if (option == null) return Results.BadRequest(new { error = "Unknown search model." });
                if (!option.Installed) return Results.Json(new { error = "That search model is not installed.", code = "embedder_not_installed" }, statusCode: 409);
                s.EmbedderId = option.Id;
            }
            svc.Settings.Save(s);
            svc.Index.ReleaseAnn();
            return Results.Ok(DescribePlan(svc, update.Workspace));
        }).RequireDesktopOwner();
        app.MapGet("/api/v1/knowledge/reembed", (KnowledgeJobService svc) => Results.Ok(svc.ReembedStatus));
        app.MapPost("/api/v1/knowledge/reembed", (KnowledgeJobService svc) =>
        {
            if (svc.StartReembed(out string? refusal)) return Results.Accepted();
            if (refusal == "knowledge_index_busy") return IndexBusy();
            return Results.Json(new { error = refusal == "gaming_active" ? "Gaming Mode is active. Start re-embedding again after it ends." : "No search model is installed to re-embed with.", code = refusal }, statusCode: 409);
        }).RequireDesktopOwner();
        app.MapPost("/api/v1/knowledge/reembed/cancel", (KnowledgeJobService svc) => svc.CancelReembed() ? Results.NoContent() : Results.NotFound()).RequireDesktopOwner();
        // Opt-in comparison of the actual enabled local source scope. A failed
        // comparison leaves the exact path active; no corpus or queries are exported.
        app.MapGet("/api/v1/knowledge/ann", (KnowledgeJobService svc) =>
            Results.Ok(svc.Index.AnnStatus(svc.EnabledSourceIds()))).RequireDesktopOwner();
        app.MapDelete("/api/v1/knowledge/ann", (KnowledgeJobService svc) =>
        {
            svc.Index.ReleaseAnn();
            return Results.NoContent();
        }).RequireDesktopOwner();
        app.MapPost("/api/v1/knowledge/ann/compare", async (KnowledgeAnnRequest request, KnowledgeJobService svc, HttpContext http) =>
        {
            if (svc.GamingActive()) return Results.Conflict(new { error = "Gaming Mode is active." });
            if (!svc.TryBeginBenchmark()) return Results.Conflict(new { error = "A retrieval check is already running." });
            try
            {
                var sources = svc.EnabledSourceIds();
                var result = await Task.Run(() => svc.Index.CompareAnn(request.Queries, request.TopK, sources, http.RequestAborted), http.RequestAborted);
                return Results.Ok(result);
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            finally { svc.EndBenchmark(); }
        }).RequireDesktopOwner();
        // "Check retrieval quality": synthetic labelled corpus, all three modes, never real documents.
        app.MapPost("/api/v1/knowledge/benchmark", async (KnowledgeBenchmarkRequest? request, KnowledgeJobService svc, HttpContext http) =>
        {
            if (svc.GamingActive()) return Results.Json(new { error = "Gaming Mode is active; the retrieval check is unavailable until it ends.", code = "gaming_active" }, statusCode: 409);
            if (!svc.TryBeginBenchmark()) return Results.Json(new { error = "A retrieval check is already running.", code = "benchmark_running" }, statusCode: 409);
            try
            {
                var reports = await KnowledgeBenchmark.CompareModesAsync(svc.Embedder, request?.Documents ?? 60, request?.Seed ?? 7, svc.BuildOptions().Plan, http.RequestAborted);
                return Results.Ok(reports);
            }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            finally { svc.EndBenchmark(); }
        }).RequireDesktopOwner();
        app.MapPost("/api/v1/knowledge/sources/{id}/pause", (string id, KnowledgeJobService svc) => svc.Pause(id) ? Results.NoContent() : Results.NotFound()).RequireDesktopOwner();
        app.MapPost("/api/v1/knowledge/sources/{id}/resume", (string id, KnowledgeJobService svc) => svc.Resume(id) ? Results.NoContent() : Results.NotFound()).RequireDesktopOwner();
        app.MapPost("/api/v1/knowledge/sources/{id}/cancel", (string id, KnowledgeJobService svc) => svc.Cancel(id) ? Results.NoContent() : Results.NotFound()).RequireDesktopOwner();
        // A distinct route fails closed if a newer Desktop reconnects to an
        // older Core that would ignore unknown parameters on the legacy route.
        app.MapPost("/api/v1/knowledge/sources/{id}/cancel-run", (string id, Guid revision, KnowledgeJobService svc) =>
            svc.CancelRun(id, revision) ? Results.NoContent()
                : Results.Conflict(new { error = "That indexing run changed or ended. Refresh before trying again." }))
            .RequireDesktopOwner();
        app.MapPost("/api/v1/knowledge/sources/{id}/pause-run", (string id, Guid revision, KnowledgeJobService svc) =>
            svc.PauseRun(id, revision) ? Results.NoContent()
                : Results.Conflict(new { error = "That indexing run changed or ended. Refresh before trying again." }))
            .RequireDesktopOwner();
        app.MapPost("/api/v1/knowledge/sources/{id}/resume-run", (string id, Guid revision, KnowledgeJobService svc) =>
            svc.ResumeRun(id, revision) ? Results.NoContent()
                : Results.Conflict(new { error = "That indexing run changed or ended. Refresh before trying again." }))
            .RequireDesktopOwner();
        app.MapGet("/api/v1/knowledge/sources/{id}/status",
            (string id, bool? reviewIndex, KnowledgeJobService svc, HttpContext http, CancellationToken ct) =>
            {
                if (reviewIndex is not true)
                    return KnowledgeSourceStatusResponse.Create(http, id, svc.Index, svc.Status(id));
                return KnowledgeReviewedDocumentIndexEndpoints.Status(http, id, svc, ct);
            });
        static IResult IndexBusy() => Results.Conflict(new { error = KnowledgeIndexBusyException.UserMessage, code = "knowledge_index_busy" });
        app.MapDelete("/api/v1/knowledge/sources/{id}", (string id, KnowledgeJobService svc) =>
        {
            try { svc.Remove(id); return Results.NoContent(); }
            catch (KnowledgeIndexBusyException) { return IndexBusy(); }
        }).RequireDesktopOwner();
        // Secure "delete everything": index database, FTS/trigram/vector entries, WAL/SHM and the folder list. Documents are never touched.
        app.MapPost("/api/v1/knowledge/delete-everything", (KnowledgeJobService svc) =>
        {
            try
            {
                SecureDeletionResult r = svc.DeleteEverything();
                return Results.Ok(new { files = r.FilesRemoved, chunks = r.ChunksRemoved, vacuumed = r.Vacuumed, databaseFilesRemoved = r.FilesRemovedOnDisk });
            }
            catch (KnowledgeIndexBusyException) { return IndexBusy(); }
        }).RequireDesktopOwner();
    }
}

public sealed class KnowledgeAnnRequest
{
    public List<string> Queries { get; set; } = new();
    public int TopK { get; set; } = 30;
}
