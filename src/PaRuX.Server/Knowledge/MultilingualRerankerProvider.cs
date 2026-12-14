using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Multilingual cross-encoder (mmarco-mMiniLMv2-L12, int8 ONNX) used to re-rank document-search candidates. The previous reranker was trained
/// on English only and demoted the right passage when question and evidence were in different languages (Italian question, English file).
/// Pair layout of XLM-R models: "&lt;s&gt; query &lt;/s&gt;&lt;/s&gt; passage &lt;/s&gt;". Never throws: returns null scores when the engine is
/// missing or a call fails; <see cref="FallbackRerankerProvider"/> then uses the legacy English reranker.
/// </summary>
public sealed class MultilingualRerankerProvider : IRetrievalRerankerProvider, IUnloadableModel, IDisposable
{
    public const string ProviderId = "onnx-multilingual-mmarco-crossencoder";
    private const int MaxTokensPerSide = 256;
    private const int BatchSize = 8;

    public static RetrievalRerankerIdentity DefaultIdentity { get; } = new(ProviderId, "cross-encoder/mmarco-mMiniLMv2-L12-H384-v1", "int8-avx512-1427fd6", "none");

    private readonly string _root;
    private readonly object _gate = new();
    private readonly IdleModelUnloader _unloader;
    private InferenceSession? _session;
    private UnigramTokenizer? _tokenizer;
    private string? _residentDirectory;
    private string[] _inputNames = Array.Empty<string>();
    private bool _loadAttempted;
    private int _loadFailures;
    private long _loadFailedTicks;
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource? _switchDrain;
    private TaskCompletionSource<bool>? _coldLoad;
    private static readonly TimeSpan PackDrainBudget = TimeSpan.FromSeconds(5);
    private sealed record NativeEngine(InferenceSession Session, UnigramTokenizer Tokenizer, string[] InputNames);
    private int _inFlight;
    private bool _closed;
    private long _lastUsedTicks = DateTime.UtcNow.Ticks;

    public MultilingualRerankerProvider() : this(Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "rerank-mmarco")) { }

    internal MultilingualRerankerProvider(string runtimeRoot)
    {
        _root = runtimeRoot;
        _unloader = new IdleModelUnloader(this, () => CorporateMode.IsActive ? TimeSpan.FromSeconds(120) : TimeSpan.FromMinutes(10));
    }

    private string PackWorkspace => Path.Combine(_root, ".parux-packs");
    private const PinnedRetrievalPackStage.Engine PackEngine = PinnedRetrievalPackStage.Engine.MultilingualMmarco;
    private string LastErrorPath => Path.Combine(_root, "last-install-error.txt");

    public RetrievalRerankerIdentity Identity => DefaultIdentity;
    public bool IsAvailable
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
        string folder = _root;
        if (Directory.Exists(PackWorkspace) || File.Exists(PackWorkspace) ||
            new DirectoryInfo(PackWorkspace).LinkTarget != null)
        {
            var store = CreatePackStore(PackWorkspace);
            folder = (verifyPins ? store.ResolveAsync(_shutdown.Token).GetAwaiter().GetResult().GenerationDirectory :
                store.ObserveInstalledDirectory()) ?? _root;
        }
        return File.Exists(Path.Combine(folder, "model.onnx")) && File.Exists(Path.Combine(folder, "tokenizer.json")) ? folder : null;
    }

    private static bool IsPackReadFailure(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
            NotSupportedException or OperationCanceledException;

    public bool IsLoaded => !Volatile.Read(ref _closed) && Volatile.Read(ref _session) != null;
    public DateTime LastUsedUtc => new(Interlocked.Read(ref _lastUsedTicks), DateTimeKind.Utc);

    public object GetStatus(bool probe = false)
    {
        float? probeScore = probe ? TryScoreBatch("probe", new[] { "probe" })[0] : null;
        string? selected = null;
        if (!Volatile.Read(ref _closed))
            try { selected = ResolveInstalledDirectory(verifyPins: false); }
            catch (Exception ex) when (IsPackReadFailure(ex)) { }
        bool loaded = selected != null && IsLoaded &&
            string.Equals(selected, Volatile.Read(ref _residentDirectory), StringComparison.Ordinal);
        return new { installed = selected != null, loaded, model = Identity.ModelId, probeScore, lastError = SafeRead(LastErrorPath) };
    }

    /// <summary>Downloads the pinned files (refused when strict offline / Corporate mode forbids the network).</summary>
    public async Task<string> InstallAsync(IProgress<string>? progress, CancellationToken ct)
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
                    throw new IOException("The multilingual reranking pack workspace could not be protected.");
            }
            stage = PreparePackForTests != null
                ? await PreparePackForTests(workspace, token).ConfigureAwait(false)
                : await PinnedRetrievalPackStage.PrepareAsync(workspace, PackEngine, null, progress, token)
                    .ConfigureAwait(false);
            var store = CreatePackStore(workspace);
            var observed = await store.ResolveAsync(token).ConfigureAwait(false);
            string id = await store.PublishAsync(stage, token).ConfigureAwait(false);
            string candidateFolder = await store.ResolveCandidateAsync(id, token).ConfigureAwait(false);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_switchDrain != null) throw new InvalidOperationException("The multilingual reranking engine is switching.");
                _switchDrain = drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_inFlight == 0) drain.TrySetResult();
            }

            await EmbeddingPackReplacement.RunAsync(drain.Task, PackDrainBudget, RetireServing,
                () =>
                {
                    try { return OpenNative(candidateFolder, token); }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        throw new InvalidOperationException("The verified multilingual reranking pack could not start. The previous pack remains selected.");
                    }
                },
                async candidate =>
                {
                    OfflinePolicy.ThrowIfBlocked("the multilingual reranking pack activation", SettingsOverrideForTests);
                    await store.ActivateAsync(id, observed.Selection, token, commit =>
                    {
                        lock (_gate)
                        {
                            token.ThrowIfCancellationRequested();
                            ObjectDisposedException.ThrowIf(_closed, this);
                            OfflinePolicy.ThrowIfBlocked("the multilingual reranking pack activation", SettingsOverrideForTests);
                            commit();
                            _session = candidate.Session;
                            _tokenizer = candidate.Tokenizer;
                            _inputNames = candidate.InputNames;
                            _residentDirectory = candidateFolder;
                            _loadAttempted = true;
                            _loadFailures = 0;
                            nativeOwnershipTransferred = true;
                        }
                    }).ConfigureAwait(false);
                    if (!nativeOwnershipTransferred)
                        throw new InvalidOperationException("The multilingual reranking pack commit did not bind the candidate.");
                },
                candidate =>
                {
                    if (!nativeOwnershipTransferred) candidate.Session.Dispose();
                }, token).ConfigureAwait(false);
            try { File.Delete(LastErrorPath); } catch { }
            return "The verified multilingual reranking pack is active and its engine loaded.";
        }
        catch (Exception ex)
        {
            if (!Volatile.Read(ref _closed))
            {
                string detail = ex is OfflineBlockedException ? ex.Message :
                    "The multilingual reranking engine was not switched. The previously selected pack was retained.";
                try { await File.WriteAllTextAsync(LastErrorPath, detail, ct).ConfigureAwait(false); } catch { }
            }
            if (ex is OfflineBlockedException or OperationCanceledException or ObjectDisposedException) throw;
            if (ex is ModelIntegrityException)
                throw new ModelIntegrityException("The private multilingual reranking pack failed its pinned integrity check.");
            // Do not surface private generation paths or native constructor details through the API.
            throw new InvalidOperationException("The multilingual reranking engine was not switched. The previously selected pack was retained.");
        }
        finally
        {
            lock (_gate)
            {
                if (drain != null && ReferenceEquals(_switchDrain, drain)) _switchDrain = null;
            }
            try { stage?.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("A multilingual reranking pack stage could not be safely cleaned.");
            }
        }

        void RetireServing()
        {
            InferenceSession? retired;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_inFlight != 0) throw new InvalidOperationException("The multilingual reranking engine did not drain.");
                retired = _session;
                _session = null;
                _tokenizer = null;
                _inputNames = Array.Empty<string>();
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
            throw new InvalidDataException("A local multilingual reranking pack workspace is required.");
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
        {
            if (directory.LinkTarget != null || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A linked multilingual reranking pack workspace is not allowed.");
        }
    }

    internal KnowledgeSettingsStore? SettingsOverrideForTests { get; set; }
    internal Func<string, CancellationToken, Task<PinnedRetrievalPackStage>>? PreparePackForTests { get; set; }
    internal Func<string, RetrievalPackGenerationStore>? PackStoreForTests { get; set; }
    private RetrievalPackGenerationStore CreatePackStore(string workspace) =>
        PackStoreForTests?.Invoke(workspace) ?? new RetrievalPackGenerationStore(workspace, PackEngine);


    public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents)
    {
        if (string.IsNullOrWhiteSpace(query)) return new float?[documents.Count];
        return MultilingualRetrievalBatch.Run<float?>(documents.Count, BatchSize, TryBorrow, TryEnsureLoaded,
            (start, count) =>
            {
                var slice = new List<string>(count);
                for (int i = start; i < start + count; i++) slice.Add(documents[i] ?? string.Empty);
                return Score(query, slice);
            }, FinishBorrow);
    }

    private float?[] Score(string query, IReadOnlyList<string> docs)
    {
        var output = new float?[docs.Count];
        try
        {
            int[] q = _tokenizer!.Encode(query, MaxTokensPerSide);                    // <s> q </s>
            var pairs = new int[docs.Count][];
            for (int b = 0; b < docs.Count; b++)
            {
                int[] d = _tokenizer.Encode(docs[b], MaxTokensPerSide);              // <s> d </s>
                var ids = new int[q.Length + d.Length];                              // <s> q </s> </s> d </s>
                Array.Copy(q, ids, q.Length);
                ids[q.Length] = _tokenizer.EosId;
                Array.Copy(d, 1, ids, q.Length + 1, d.Length - 1);
                pairs[b] = ids;
            }
            int width = pairs.Max(a => a.Length);
            var inputIds = new DenseTensor<long>(new[] { pairs.Length, width });
            var mask = new DenseTensor<long>(new[] { pairs.Length, width });
            for (int b = 0; b < pairs.Length; b++)
                for (int t = 0; t < width; t++)
                {
                    bool real = t < pairs[b].Length;
                    inputIds[b, t] = real ? pairs[b][t] : _tokenizer.PadId;
                    mask[b, t] = real ? 1 : 0;
                }
            var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("input_ids", inputIds), NamedOnnxValue.CreateFromTensor("attention_mask", mask) };
            if (_inputNames.Contains("token_type_ids")) inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new[] { pairs.Length, width })));
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> run = _session!.Run(inputs);
            float[] logits = run.First().AsTensor<float>().ToArray();
            if (logits.Length != docs.Count) return output;
            for (int b = 0; b < logits.Length; b++) output[b] = float.IsFinite(logits[b]) ? logits[b] : null;
            return output;
        }
        catch (Exception) { return new float?[docs.Count]; }
    }

    private static NativeEngine OpenNative(string directory, CancellationToken cancellationToken)
    {
        var tokenizer = UnigramTokenizer.Load(Path.Combine(directory, "tokenizer.json"));
        OnnxRuntimeTelemetryGuard.Process.EnsureDisabled(cancellationToken);
        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
            InterOpNumThreads = 1
        };
        var session = new InferenceSession(Path.Combine(directory, "model.onnx"), options);
        try { return new(session, tokenizer, session.InputMetadata.Keys.ToArray()); }
        catch { session.Dispose(); throw; }
    }

    private bool TryEnsureLoaded()
    {
        TaskCompletionSource<bool>? completion = null;
        string? resident = null;
        bool owner = false;
        lock (_gate)
        {
            if (_closed) return false;
            if (_session != null && _tokenizer != null) resident = _residentDirectory;
            else if (_switchDrain != null) return false;
            else if (_coldLoad is { } existing) completion = existing;
            else
            {
                if (_loadAttempted && !OnnxLoadRetryPolicy.MayRetry(_loadFailures, _loadFailedTicks, DateTime.UtcNow))
                    return false;
                if (!InferenceIdleAdmission.TryEnter(_gate, ref _inFlight, ref _closed)) return false;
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
        if (!owner) return completion.Task.GetAwaiter().GetResult();

        NativeEngine? candidate = null;
        bool loaded = false;
        try
        {
            string? directory = ResolveInstalledDirectory();
            if (directory == null)
            {
                lock (_gate) _loadAttempted = false;
                return false;
            }
            _shutdown.Token.ThrowIfCancellationRequested();
            candidate = OpenNative(directory, _shutdown.Token);
            lock (_gate)
            {
                if (_closed || _switchDrain != null) return false;
                _session = candidate.Session;
                _tokenizer = candidate.Tokenizer;
                _inputNames = candidate.InputNames;
                _residentDirectory = directory;
                _loadFailures = 0;
                loaded = true;
            }
            try { File.Delete(LastErrorPath); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _loadFailures++;
                _loadFailedTicks = DateTime.UtcNow.Ticks;
            }
            if (!Volatile.Read(ref _closed))
                try { File.WriteAllText(LastErrorPath, "Failed to load the active multilingual reranking engine (" + ex.GetType().Name + ")."); } catch { }
            return false;
        }
        finally
        {
            try { if (!loaded) candidate?.Session.Dispose(); }
            finally
            {
                lock (_gate)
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
        lock (_gate)
        {
            dispose = InferenceIdleAdmission.ExitForShutdown(_gate, ref _inFlight, ref _closed);
            if (_inFlight == 0) _switchDrain?.TrySetResult();
        }
        if (dispose) DisposeClosedGeneration();
    }

    private void ReleaseLocked()
    {
        _session?.Dispose();
        _session = null;
        _tokenizer = null;
        _residentDirectory = null;
        _inputNames = Array.Empty<string>();
    }

    public bool UnloadIfIdle(TimeSpan idle)
    {
        lock (_gate)
        {
            if (_closed || _switchDrain != null || _session == null || Volatile.Read(ref _inFlight) > 0 || DateTime.UtcNow - LastUsedUtc < idle) return false;
            ReleaseLocked();
            _loadAttempted = false;
            return true;
        }
    }

    private static string? SafeRead(string path) { try { return File.Exists(path) ? File.ReadAllText(path) : null; } catch (Exception) { return null; } }
    private bool TryBorrow()
    {
        lock (_gate)
            return _switchDrain == null && InferenceIdleAdmission.TryEnter(_gate, ref _inFlight, ref _closed);
    }

    public void Dispose()
    {
        bool ownsCleanup = InferenceIdleAdmission.Close(_gate, ref _inFlight, ref _closed);
        _unloader.Dispose();
        _shutdown.Cancel();
        if (ownsCleanup) DisposeClosedGeneration();
    }

    private void DisposeClosedGeneration()
    {
        InferenceSession? retired;
        lock (_gate)
        {
            retired = _session;
            _session = null;
            _tokenizer = null;
            _residentDirectory = null;
            _inputNames = Array.Empty<string>();
            _loadAttempted = false;
        }
        retired?.Dispose();
    }
}

/// <summary>Uses the multilingual reranker when installed and able to score every candidate, otherwise the legacy English one.</summary>
public sealed class FallbackRerankerProvider : IRetrievalRerankerProvider
{
    private readonly MultilingualRerankerProvider _primary;
    private readonly IRetrievalRerankerProvider _fallback;
    public FallbackRerankerProvider(MultilingualRerankerProvider primary, IRetrievalRerankerProvider fallback) { _primary = primary; _fallback = fallback; }
    public RetrievalRerankerIdentity Identity => _primary.IsAvailable ? _primary.Identity : _fallback.Identity;
    public bool IsAvailable => _primary.IsAvailable || _fallback.IsAvailable;
    public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents)
    {
        if (_primary.IsAvailable)
        {
            IReadOnlyList<float?> scores = _primary.TryScoreBatch(query, documents);
            if (scores.Count == documents.Count && scores.All(s => s.HasValue)) return scores;
        }
        return _fallback.TryScoreBatch(query, documents);
    }
}
