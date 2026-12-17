using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

/// <summary>
/// Local cross-encoder reranking engine - closes Model Roles' RERANKER role, previously reported
/// as `PaRuX.Contracts.ModelRoleCatalog.NotImplementedRoles` because no local engine backed it at
/// all. Pure ONNX Runtime + Microsoft.ML.Tokenizers, the same architecture as EmbeddingService
/// (no external process, no Python), so RagStore can add a genuine "retrieve broad, then rerank
/// precisely" second pass.
///
/// Model: cross-encoder/ms-marco-MiniLM-L-6-v2, via its ONNX export mirror
/// Xenova/ms-marco-MiniLM-L-6-v2 - a small (~80MB), widely used, real sequence-classification
/// cross-encoder, same "resolve/main/onnx/model.onnx" layout EmbeddingService already downloads
/// its own model from.
///
/// Honest disclosure, not hidden: unlike EmbeddingService's exact tensor names (verified live
/// against a real downloaded model before that feature was written), this checkpoint's sandbox
/// has huggingface.co blocked (confirmed live - a HEAD request during this exact checkpoint
/// returned a real 403), so the ONNX graph's actual output name could not be confirmed the same
/// way here. Sequence-classification ONNX exports overwhelmingly use "logits" as their sole
/// output, by transformers/optimum's own export convention - TryScore resolves the output
/// defensively (falls back to the graph's first output if "logits" isn't present, and reads the
/// first scalar via Tensor&lt;float&gt;.First() so it doesn't care about the exact output rank)
/// rather than hard-failing on a name mismatch. This needs one real load+inference check on the
/// Windows dev machine (which can actually reach huggingface.co) before being field-proven - same
/// disclosed-gap class as this session's other network-blocked features (DPO/Unsloth+CUDA, the
/// llama-server release-asset download).
///
/// Sentence-pair tokenization is NOT guessed: BertTokenizer.BuildInputsWithSpecialTokens /
/// CreateTokenTypeIdsFromSequences were confirmed via a real, isolated run (a hand-built vocab,
/// not the production model) to produce [CLS] query [SEP] document [SEP] with token_type_ids 0
/// over the [CLS]+query+[SEP] span and 1 over the document+[SEP] span - exactly BERT's standard
/// sentence-pair layout, and the same real API this project's other BERT-tokenizer consumer
/// (EmbeddingService) already depends on for the single-sequence case.
///
/// Graceful degradation is load-bearing here too: every public method returns null instead of
/// throwing when the engine isn't installed, hasn't loaded, or a single inference fails, so
/// RagStore's reranking pass is always optional - callers fall back to the existing
/// embedding+keyword ranking exactly as it worked before this feature existed.
/// </summary>
public sealed class RerankerService : IDisposable, PaRuX.Server.Knowledge.IUnloadableModel
{
    // Per-side (query, document) truncation - matches EmbeddingService's own truncate-not-fail
    // policy for inputs longer than the model's real max sequence length.
    private const int MaxTokensPerSequence = 256;

    private readonly string _runtimeRoot;
    private readonly Action? _inferenceReady;
    private readonly object _loadGate = new();
    private InferenceSession? _session;
    private BertTokenizer? _tokenizer;
    private string? _outputName;
    private string? _residentDirectory;
    private bool _loadAttempted;
    private int _loadFailures;
    private long _loadFailedTicks;
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource? _switchDrain;
    private TaskCompletionSource<bool>? _coldLoad;
    private static readonly TimeSpan PackDrainBudget = TimeSpan.FromSeconds(5);
    private sealed record NativeEngine(InferenceSession Session, BertTokenizer Tokenizer, string OutputName);
    private long _lastUsedTicks = DateTime.UtcNow.Ticks;
    private int _inFlight;
    private bool _closed;

    public bool IsLoaded => !Volatile.Read(ref _closed) && Volatile.Read(ref _session) is not null;
    public DateTime LastUsedUtc => new(Interlocked.Read(ref _lastUsedTicks), DateTimeKind.Utc);

    /// <summary>
    /// Return ONLY the reranker's own native ONNX buffers after the last inference
    /// completed; never interrupt an in-flight document search or touch other apps.
    /// Later searches lazily reload the exact same ONNX model and tokenizer.
    /// </summary>
    public bool UnloadIfIdle(TimeSpan idle)
    {
        lock (_loadGate)
        {
            if (_closed || _switchDrain != null || _session is null || Volatile.Read(ref _inFlight) != 0 ||
                DateTime.UtcNow - LastUsedUtc < idle)
                return false;
            _session.Dispose();
            _session = null;
            _tokenizer = null;
            _outputName = null;
            _residentDirectory = null;
            _loadAttempted = false;
            return true;
        }
    }

    public RerankerService() : this(DefaultRuntimeRoot)
    {
    }

    /// <summary>Internal so tests can point this at an empty temp directory to exercise the
    /// "engine not installed" fallback path deterministically, matching EmbeddingServiceTests'
    /// own convention.</summary>
    internal RerankerService(string runtimeRoot, Action? inferenceReady = null)
    {
        _runtimeRoot = runtimeRoot;
        _inferenceReady = inferenceReady;
    }

    private static string DefaultRuntimeRoot => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "ai-runtimes", "reranker");

    private string PackWorkspace => Path.Combine(_runtimeRoot, ".parux-packs");
    private const PinnedRetrievalPackStage.Engine PackEngine = PinnedRetrievalPackStage.Engine.MiniLmReranker;
    private string LastErrorPath => Path.Combine(_runtimeRoot, "last-install-error.txt");

    public bool IsInstalled
    {
        get
        {
            if (Volatile.Read(ref _closed)) return false;
            try { return ResolveInstalledDirectory(verifyPins: false) != null; }
            catch (Exception ex) when (IsPackReadFailure(ex)) { return false; }
        }
    }

    private string? ResolveInstalledDirectory(bool verifyPins = true)
    {
        string folder = _runtimeRoot;
        if (Directory.Exists(PackWorkspace) || File.Exists(PackWorkspace) ||
            new DirectoryInfo(PackWorkspace).LinkTarget != null)
        {
            var store = PackStore(PackWorkspace);
            folder = (verifyPins ? store.ResolveAsync(_shutdown.Token).GetAwaiter().GetResult().GenerationDirectory :
                store.ObserveInstalledDirectory()) ?? _runtimeRoot;
        }
        return File.Exists(Path.Combine(folder, "model.onnx")) && File.Exists(Path.Combine(folder, "vocab.txt")) ? folder : null;
    }

    private static bool IsPackReadFailure(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
            NotSupportedException or OperationCanceledException;

    public RerankerEngineStatus GetStatus()
    {
        bool installed = IsInstalled;
        bool loaded = installed && (CorporateMode.IsActive ? IsLoaded : TryEnsureLoaded());
        return new RerankerEngineStatus
        {
            Installed = installed,
            // Corporate status must not reload a reclaimed reranker into RAM.
            Loaded = loaded,
            LastError = loaded ? null : SafeRead(LastErrorPath)  // an installed engine that cannot load must say why
        };
    }

    /// <summary>Real, on-demand install: downloads the ONNX model + vocab from the repo above.
    /// Explicitly requested, never automatic - same policy as EmbeddingService.</summary>
    public async Task<string> InstallEngineAsync(IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed), this);
        OfflinePolicy.ThrowIfBlocked("the model download", SettingsOverrideForTests);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = lifetime.Token;
        PinnedRetrievalPackStage? stage = null;
        TaskCompletionSource? drain = null;
        bool nativeOwnershipTransferred = false;
        try
        {
            token.ThrowIfCancellationRequested();
            string workspace = PackWorkspace;
            RequireLocalWorkspaceAncestry(workspace);
            if (!Directory.Exists(workspace))
            {
                Directory.CreateDirectory(workspace);
                RequireLocalWorkspaceAncestry(workspace);
                if (!LocalFileProtection.RestrictToCurrentUser(workspace))
                    throw new IOException("The reranking pack workspace could not be protected.");
            }
            stage = PreparePackForTests != null
                ? await PreparePackForTests(workspace, token).ConfigureAwait(false)
                : await PinnedRetrievalPackStage.PrepareAsync(workspace, PackEngine, null, progress, token)
                    .ConfigureAwait(false);
            var store = PackStore(workspace);
            var observed = await store.ResolveAsync(token).ConfigureAwait(false);
            string id = await store.PublishAsync(stage, token).ConfigureAwait(false);
            string candidateFolder = await store.ResolveCandidateAsync(id, token).ConfigureAwait(false);
            lock (_loadGate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_switchDrain != null) throw new InvalidOperationException("The reranking engine is switching.");
                _switchDrain = drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_inFlight == 0) drain.TrySetResult();
            }

            await EmbeddingPackReplacement.RunAsync(drain.Task, PackDrainBudget, RetireServing,
                () =>
                {
                    try { return OpenNative(candidateFolder, token); }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        throw new InvalidOperationException("The verified reranking pack could not start. The previous pack remains selected.");
                    }
                },
                async candidate =>
                {
                    OfflinePolicy.ThrowIfBlocked("the reranking pack activation", SettingsOverrideForTests);
                    await store.ActivateAsync(id, observed.Selection, token, commit =>
                    {
                        lock (_loadGate)
                        {
                            token.ThrowIfCancellationRequested();
                            ObjectDisposedException.ThrowIf(_closed, this);
                            OfflinePolicy.ThrowIfBlocked("the reranking pack activation", SettingsOverrideForTests);
                            commit();
                            _session = candidate.Session;
                            _tokenizer = candidate.Tokenizer;
                            _outputName = candidate.OutputName;
                            _residentDirectory = candidateFolder;
                            _loadAttempted = true;
                            _loadFailures = 0;
                            nativeOwnershipTransferred = true;
                        }
                    }).ConfigureAwait(false);
                    if (!nativeOwnershipTransferred)
                        throw new InvalidOperationException("The reranking pack commit did not bind the candidate.");
                },
                candidate =>
                {
                    if (!nativeOwnershipTransferred) candidate.Session.Dispose();
                }, token).ConfigureAwait(false);
            try { File.Delete(LastErrorPath); } catch { }
            return "The verified reranking pack is active and its engine loaded.";
        }
        catch (Exception ex)
        {
            if (!Volatile.Read(ref _closed))
            {
                string detail = ex is OfflineBlockedException ? ex.Message :
                    "The reranking engine was not switched. The previously selected pack was retained.";
                try { await File.WriteAllTextAsync(LastErrorPath, detail, ct).ConfigureAwait(false); } catch { }
            }
            if (ex is OfflineBlockedException or OperationCanceledException or ObjectDisposedException) throw;
            if (ex is ModelIntegrityException)
                throw new ModelIntegrityException("The private reranking pack failed its pinned integrity check.");
            // Do not surface private generation paths or native constructor details through the API.
            throw new InvalidOperationException("The reranking engine was not switched. The previously selected pack was retained.");
        }
        finally
        {
            lock (_loadGate)
            {
                if (drain != null && ReferenceEquals(_switchDrain, drain)) _switchDrain = null;
            }
            try { stage?.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("An reranking pack stage could not be safely cleaned.");
            }
        }

        void RetireServing()
        {
            InferenceSession? retired;
            lock (_loadGate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_inFlight != 0) throw new InvalidOperationException("The reranking engine did not drain.");
                retired = _session;
                _session = null;
                _tokenizer = null;
                _outputName = null;
                _residentDirectory = null;
                _loadAttempted = false;
                _loadFailures = 0;
            }
            retired?.Dispose();
        }
    }

    private static void RequireLocalWorkspaceAncestry(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new InvalidDataException("A local reranking pack workspace is required.");
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
        {
            if (directory.LinkTarget != null || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A linked reranking pack workspace is not allowed.");
        }
    }

    internal KnowledgeSettingsStore? SettingsOverrideForTests { get; set; }
    internal Func<string, CancellationToken, Task<PinnedRetrievalPackStage>>? PreparePackForTests { get; set; }
    internal Func<string, RetrievalPackGenerationStore>? PackStoreForTests { get; set; }
    private RetrievalPackGenerationStore PackStore(string workspace) =>
        PackStoreForTests?.Invoke(workspace) ?? new RetrievalPackGenerationStore(workspace, PackEngine);


    /// <summary>Relevance score for one (query, document) pair - higher is more relevant. Null if
    /// the engine isn't installed/loadable, either input is empty, or inference otherwise fails.
    /// Callers MUST treat null as "skip reranking, keep the original order", never as an error.</summary>
    public float? TryScore(string? query, string? document) => TryScore(query, document, CancellationToken.None);

    private float? TryScore(string? query, string? document, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(document)) return null;
        lock (_loadGate)
        {
            ct.ThrowIfCancellationRequested();
            if (_switchDrain != null || !InferenceIdleAdmission.TryEnter(_loadGate, ref _inFlight, ref _closed))
                return null;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            bool loaded = TryEnsureLoaded(ct);
            ct.ThrowIfCancellationRequested();
            if (!loaded) return null;
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            _inferenceReady?.Invoke(); // Deterministic test seam after the loaded session is protected.
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<int> idsA = _tokenizer!.EncodeToIds(query, addSpecialTokens: false);
            IReadOnlyList<int> idsB = _tokenizer!.EncodeToIds(document, addSpecialTokens: false);
            if (idsA.Count > MaxTokensPerSequence) idsA = idsA.Take(MaxTokensPerSequence).ToList();
            if (idsB.Count > MaxTokensPerSequence) idsB = idsB.Take(MaxTokensPerSequence).ToList();

            IReadOnlyList<int> combined = _tokenizer.BuildInputsWithSpecialTokens(idsA, idsB);
            IReadOnlyList<int> tokenTypeIds = _tokenizer.CreateTokenTypeIdsFromSequences(idsA, idsB);
            int n = combined.Count;

            var inputIds = new DenseTensor<long>(new[] { 1, n });
            var attentionMask = new DenseTensor<long>(new[] { 1, n });
            var typeIds = new DenseTensor<long>(new[] { 1, n });
            for (int i = 0; i < n; i++)
            {
                inputIds[0, i] = combined[i];
                attentionMask[0, i] = 1;
                typeIds[0, i] = tokenTypeIds[i];
            }

            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
                NamedOnnxValue.CreateFromTensor("attention_mask", attentionMask),
                NamedOnnxValue.CreateFromTensor("token_type_ids", typeIds)
            };

            ct.ThrowIfCancellationRequested();
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session!.Run(inputs);
            ct.ThrowIfCancellationRequested();
            DisposableNamedOnnxValue output = outputs.FirstOrDefault(o => o.Name == _outputName) ?? outputs.First();
            Tensor<float> logits = output.AsTensor<float>();
            return logits.Length > 0 ? logits.First() : null;
        }
        catch
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            // An idle unloader cannot dispose the session until the last
            // inference has fully completed, even when a score failed.
            // Publish the completion time before an idle check can observe the last lease released.
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            FinishBorrow();
        }
    }

    /// <summary>Scores every document against the query and returns the top results by score
    /// descending, capped at topK (default: all of them). Documents the engine fails to score
    /// (null from TryScore) are dropped rather than guessed at with a fabricated score - a caller
    /// that gets fewer results back than it sent in should treat that as a partial-degradation
    /// signal, not silently trust a padded ranking.</summary>
    public List<RerankResult> Rerank(string query, IReadOnlyList<string> documents, int? topK = null,
        CancellationToken ct = default) => RankDocuments(query, documents, topK, TryScore, ct);

    internal static List<RerankResult> RankDocuments(string query, IReadOnlyList<string> documents, int? topK,
        Func<string?, string?, CancellationToken, float?> scoreDocument, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scored = new List<RerankResult>();
        for (int i = 0; i < documents.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string document = documents[i];
            ct.ThrowIfCancellationRequested();
            float? score = scoreDocument(query, document, ct);
            // A synchronous score already in progress may settle; it does not
            // authorize the next document or a partial response after cancellation.
            ct.ThrowIfCancellationRequested();
            if (score.HasValue) scored.Add(new RerankResult { Index = i, Document = document, Score = score.Value });
        }
        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        List<RerankResult> result = topK.HasValue && topK.Value >= 0 ? scored.Take(topK.Value).ToList() : scored;
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static NativeEngine OpenNative(string directory, CancellationToken cancellationToken)
    {
        var tokenizer = BertTokenizer.Create(Path.Combine(directory, "vocab.txt"));
        OnnxRuntimeTelemetryGuard.Process.EnsureDisabled(cancellationToken);
        var session = new InferenceSession(Path.Combine(directory, "model.onnx"));
        try
        {
            string output = session.OutputMetadata.Keys.FirstOrDefault(k => k == "logits")
                ?? session.OutputMetadata.Keys.FirstOrDefault()
                ?? throw new InvalidDataException("The reranking model has no output.");
            return new(session, tokenizer, output);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private bool TryEnsureLoaded() => TryEnsureLoaded(CancellationToken.None);

    private bool TryEnsureLoaded(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource<bool>? completion = null;
        string? resident = null;
        bool owner = false;
        lock (_loadGate)
        {
            ct.ThrowIfCancellationRequested();
            if (_closed) return false;
            if (_session != null && _tokenizer != null) resident = _residentDirectory;
            else if (_switchDrain != null) return false;
            else if (_coldLoad is { } existing) completion = existing;
            else
            {
                if (_loadAttempted && !OnnxLoadRetryPolicy.MayRetry(_loadFailures, _loadFailedTicks, DateTime.UtcNow))
                    return false;
                if (!InferenceIdleAdmission.TryEnter(_loadGate, ref _inFlight, ref _closed)) return false;
                _coldLoad = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _loadAttempted = true;
                owner = true;
            }
        }
        if (resident != null)
        {
            try
            {
                return string.Equals(resident, ResolveInstalledDirectory(verifyPins: false), StringComparison.Ordinal);
            }
            catch (Exception ex) when (IsPackReadFailure(ex)) { return false; }
        }
        if (completion == null) return false;
        if (!owner) return completion.Task.WaitAsync(ct).GetAwaiter().GetResult();

        NativeEngine? candidate = null;
        bool loaded = false;
        try
        {
            string? directory = ResolveInstalledDirectory();
            if (directory == null)
            {
                lock (_loadGate) _loadAttempted = false;
                return false;
            }
            _shutdown.Token.ThrowIfCancellationRequested();
            // The admitted cold load is shared, so the service owns it.
            // A cancelled caller still skips its score after it settles.
            candidate = OpenNative(directory, _shutdown.Token);
            lock (_loadGate)
            {
                if (_closed || _switchDrain != null) return false;
                _session = candidate.Session;
                _tokenizer = candidate.Tokenizer;
                _outputName = candidate.OutputName;
                _residentDirectory = directory;
                _loadFailures = 0;
                loaded = true;
            }
            try { File.Delete(LastErrorPath); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            lock (_loadGate)
            {
                _loadFailures++;
                _loadFailedTicks = DateTime.UtcNow.Ticks;
            }
            if (!Volatile.Read(ref _closed))
                try { File.WriteAllText(LastErrorPath, "Failed to verify or load the active reranking engine (" + ex.GetType().Name + ")."); } catch { }
            return false;
        }
        finally
        {
            try { if (!loaded) candidate?.Session.Dispose(); }
            finally
            {
                lock (_loadGate)
                {
                    _coldLoad = null;
                    completion.TrySetResult(loaded);
                }
                FinishBorrow();
            }
        }
    }

    private void FinishBorrow()
    {
        bool dispose;
        lock (_loadGate)
        {
            dispose = InferenceIdleAdmission.ExitForShutdown(_loadGate, ref _inFlight, ref _closed);
            if (_inFlight == 0) _switchDrain?.TrySetResult();
        }
        if (dispose) DisposeClosedGeneration();
    }

    private static string? SafeRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch { return null; }
    }

    public void Dispose()
    {
        bool dispose = InferenceIdleAdmission.Close(_loadGate, ref _inFlight, ref _closed);
        _shutdown.Cancel();
        if (dispose) DisposeClosedGeneration();
    }

    private void DisposeClosedGeneration()
    {
        InferenceSession? retired;
        lock (_loadGate)
        {
            retired = _session;
            _session = null;
            _tokenizer = null;
            _outputName = null;
            _residentDirectory = null;
            _loadAttempted = false;
        }
        // Never dispose under the admission lock or while an inference still borrows this generation.
        retired?.Dispose();
    }
}
