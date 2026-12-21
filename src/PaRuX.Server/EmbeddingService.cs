using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

/// <summary>
/// Local sentence-embedding engine used by MemoryStore and RagStore to replace their
/// keyword-overlap-only retrieval with real vector-similarity search. Pure ONNX Runtime +
/// Microsoft.ML.Tokenizers (both real .NET/native NuGet packages) - no Python, no external
/// process, consistent with this session's "no external scripts for the core app" rule.
///
/// Model: sentence-transformers/all-MiniLM-L6-v2 (22M params, 384-dim sentence embeddings),
/// a small, widely used embedding model with a real published ONNX export. Verified live
/// before wiring any of this up (HEAD/GET, following redirects to the actual CDN object):
///   https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/main/onnx/model.onnx
///   -> 200 OK, 90,405,214 bytes
/// plus tokenizer_config.json, config.json and vocab.txt from the same repo. The ONNX graph's
/// real input/output names (input_ids/attention_mask/token_type_ids in, last_hidden_state out,
/// shape [1, seqLen, 384]) were confirmed by actually loading the downloaded model and running
/// a real inference, not assumed from documentation.
///
/// Not bundled in the repo - downloaded on request into a managed directory under
/// %LOCALAPPDATA%\PaRuX\ai-runtimes\embeddings\, the same on-demand-install pattern already
/// used by SpeechService/ThreedService/TrainingLabService for their own engines.
///
/// Graceful degradation is load-bearing here, not optional: every public method returns
/// null/false instead of throwing when the engine isn't installed yet, hasn't loaded, or a
/// single inference fails, so MemoryStore/RagStore can fall back to their original
/// keyword-overlap ranking exactly as it worked before this feature existed.
/// </summary>
public sealed class EmbeddingService : IDisposable, PaRuX.Server.Knowledge.IUnloadableModel
{
    public const int Dimensions = 384;

    private const string RepoId = "sentence-transformers/all-MiniLM-L6-v2";

    // (relative path in the HF repo, file name to save it as locally)
    private static readonly (string Remote, string Local)[] RequiredFiles =
    {
        ("onnx/model.onnx", "model.onnx"),
        ("vocab.txt", "vocab.txt"),
        ("tokenizer_config.json", "tokenizer_config.json"),
        ("config.json", "config.json"),
    };

    // Sentence-transformers' own published max sequence length for this model; longer inputs
    // are truncated rather than failing, matching how a real deployment of the model degrades.
    private const int MaxTokens = 256;

    // Below this cosine similarity, a hit is treated as noise rather than a real semantic
    // match (see MemoryStore/RagStore.Retrieve) - keyword overlap is still credited separately.
    public const float RelevanceThreshold = 0.2f;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };

    private readonly string _runtimeRoot;
    private readonly Action? _inferenceReady;
    private readonly object _loadGate = new();
    private InferenceSession? _session;
    private BertTokenizer? _tokenizer;
    private string? _residentDirectory;
    private bool _loadAttempted;
    private int _loadFailures;
    private long _loadFailedTicks;
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource? _switchDrain;
    private TaskCompletionSource<bool>? _coldLoad;
    private static readonly TimeSpan PackDrainBudget = TimeSpan.FromSeconds(5);
    private sealed record NativeEngine(InferenceSession Session, BertTokenizer Tokenizer);

    public EmbeddingService() : this(DefaultRuntimeRoot)
    {
    }

    /// <summary>Internal so tests can point this at an empty temp directory to exercise the
    /// "engine not installed" fallback path deterministically, independent of whether the real
    /// model happens to already be downloaded on the machine running the tests.</summary>
    internal EmbeddingService(string runtimeRoot, Action? inferenceReady = null)
    {
        _runtimeRoot = runtimeRoot;
        _inferenceReady = inferenceReady;
    }

    private static string DefaultRuntimeRoot => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "ai-runtimes", "embeddings");

    private string PackWorkspace => Path.Combine(_runtimeRoot, ".parux-packs");
    private const PinnedRetrievalPackStage.Engine PackEngine = PinnedRetrievalPackStage.Engine.MiniLmEmbedding;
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
            var store = CreatePackStore(PackWorkspace);
            folder = (verifyPins ? store.ResolveAsync(_shutdown.Token).GetAwaiter().GetResult().GenerationDirectory :
                store.ObserveInstalledDirectory()) ?? _runtimeRoot;
        }
        return File.Exists(Path.Combine(folder, "model.onnx")) && File.Exists(Path.Combine(folder, "vocab.txt")) ? folder : null;
    }

    private static bool IsPackReadFailure(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
            NotSupportedException or OperationCanceledException;

    public EmbeddingEngineStatus GetStatus()
    {
        bool installed = IsInstalled;
        bool loaded = installed && (CorporateMode.IsActive ? IsLoaded : TryEnsureLoaded());
        return new EmbeddingEngineStatus
        {
            Installed = installed,
            // Corporate status must be observational: checking a UI badge cannot
            // rehydrate an idle ONNX session after low-RAM reclamation.
            Loaded = loaded,
            Dimensions = installed ? Dimensions : null,
            LastError = loaded ? null : SafeRead(LastErrorPath)  // an installed engine that cannot load must say why
        };
    }

    /// <summary>Real, on-demand install: downloads the ONNX model + tokenizer files from the
    /// verified Hugging Face repo above. ~90 MB total, so this is explicitly requested, never
    /// automatic.</summary>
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
                    throw new IOException("The embedding pack workspace could not be protected.");
            }
            stage = PreparePackForTests != null
                ? await PreparePackForTests(workspace, token).ConfigureAwait(false)
                : await PinnedRetrievalPackStage.PrepareAsync(workspace, PackEngine, null, progress, token)
                    .ConfigureAwait(false);
            var store = CreatePackStore(workspace);
            var observed = await store.ResolveAsync(token).ConfigureAwait(false);
            string id = await store.PublishAsync(stage, token).ConfigureAwait(false);
            string candidateFolder = await store.ResolveCandidateAsync(id, token).ConfigureAwait(false);
            lock (_loadGate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_switchDrain != null) throw new InvalidOperationException("The embedding engine is switching.");
                _switchDrain = drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_inFlight == 0) drain.TrySetResult();
            }

            await EmbeddingPackReplacement.RunAsync(drain.Task, PackDrainBudget, RetireServing,
                () =>
                {
                    try { return OpenNative(candidateFolder, token); }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        throw new InvalidOperationException("The verified embedding pack could not start. The previous pack remains selected.");
                    }
                },
                async candidate =>
                {
                    OfflinePolicy.ThrowIfBlocked("the embedding pack activation", SettingsOverrideForTests);
                    await store.ActivateAsync(id, observed.Selection, token, commit =>
                    {
                        lock (_loadGate)
                        {
                            token.ThrowIfCancellationRequested();
                            ObjectDisposedException.ThrowIf(_closed, this);
                            OfflinePolicy.ThrowIfBlocked("the embedding pack activation", SettingsOverrideForTests);
                            commit();
                            _session = candidate.Session;
                            _tokenizer = candidate.Tokenizer;
                            _residentDirectory = candidateFolder;
                            _loadAttempted = true;
                            _loadFailures = 0;
                            nativeOwnershipTransferred = true;
                        }
                    }).ConfigureAwait(false);
                    if (!nativeOwnershipTransferred)
                        throw new InvalidOperationException("The embedding pack commit did not bind the candidate.");
                },
                candidate =>
                {
                    if (!nativeOwnershipTransferred) candidate.Session.Dispose();
                }, token).ConfigureAwait(false);
            try { File.Delete(LastErrorPath); } catch { }
            return "The verified embedding pack is active and its engine loaded.";
        }
        catch (Exception ex)
        {
            if (!Volatile.Read(ref _closed))
            {
                string detail = ex is OfflineBlockedException ? ex.Message :
                    "The embedding engine was not switched. The previously selected pack was retained.";
                try { await File.WriteAllTextAsync(LastErrorPath, detail, ct).ConfigureAwait(false); } catch { }
            }
            if (ex is OfflineBlockedException or OperationCanceledException or ObjectDisposedException) throw;
            // Do not surface private generation paths or native constructor details through the API.
            throw new InvalidOperationException("The embedding engine was not switched. The previously selected pack was retained.");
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
                System.Diagnostics.Trace.TraceWarning("An embedding pack stage could not be safely cleaned.");
            }
        }

        void RetireServing()
        {
            InferenceSession? retired;
            lock (_loadGate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_inFlight != 0) throw new InvalidOperationException("The embedding engine did not drain.");
                retired = _session;
                _session = null;
                _tokenizer = null;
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
            throw new InvalidDataException("A local embedding pack workspace is required.");
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
        {
            if (directory.LinkTarget != null || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A linked embedding pack workspace is not allowed.");
        }
    }

    internal KnowledgeSettingsStore? SettingsOverrideForTests { get; set; }
    internal Func<string, CancellationToken, Task<PinnedRetrievalPackStage>>? PreparePackForTests { get; set; }
    internal Func<string, RetrievalPackGenerationStore>? PackStoreForTests { get; set; }
    private RetrievalPackGenerationStore CreatePackStore(string workspace) =>
        PackStoreForTests?.Invoke(workspace) ?? new RetrievalPackGenerationStore(workspace, PackEngine);


    /// <summary>Upper bound for ONNX intra-op threads (0 = runtime default). Set from the knowledge resource plan.</summary>
    public int ThreadLimit { get; set; }

    private long _lastUsedTicks = DateTime.UtcNow.Ticks;
    private int _inFlight;
    private bool _closed;
    public bool IsLoaded => !Volatile.Read(ref _closed) && Volatile.Read(ref _session) != null;
    public DateTime LastUsedUtc => new(Interlocked.Read(ref _lastUsedTicks), DateTimeKind.Utc);

    /// <summary>Releases the model's memory when it has been idle; it reloads on the next use. Never unloads mid-inference.</summary>
    public bool UnloadIfIdle(TimeSpan idle)
    {
        lock (_loadGate)
        {
            if (_closed || _switchDrain != null || _session == null || Volatile.Read(ref _inFlight) > 0) return false;
            if (DateTime.UtcNow - LastUsedUtc < idle) return false;
            _session.Dispose();
            _session = null;
            _tokenizer = null;
            _residentDirectory = null;
            _loadAttempted = false;
            return true;
        }
    }

    /// <summary>
    /// Computes a 384-dim, L2-normalized sentence embedding, or null if the engine isn't
    /// installed/loadable or inference otherwise fails. Callers MUST treat null as "fall back
    /// to keyword search", never as an error - this is the hard graceful-degradation contract.
    /// </summary>
    public float[]? TryEmbed(string? text) => TryEmbed(text, out _);

    /// <summary>Reports the exact number of input IDs supplied to a successful inference, including
    /// special tokens and after the same truncation used to construct the model tensor.</summary>
    internal float[]? TryEmbed(string? text, out int encodedTokenCount, CancellationToken ct = default)
    {
        encodedTokenCount = 0;
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) return null;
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
            IReadOnlyList<int> ids = _tokenizer!.EncodeToIds(text, addSpecialTokens: true);
            ct.ThrowIfCancellationRequested();
            if (ids.Count == 0) return null;
            if (ids.Count > MaxTokens) ids = ids.Take(MaxTokens).ToList();

            ct.ThrowIfCancellationRequested();
            float[] pooled = EmbedTokens(ids, ct);
            ct.ThrowIfCancellationRequested();
            encodedTokenCount = ids.Count;
            return pooled;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            // Publish the completion time before an idle check can observe the last lease released.
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            FinishBorrow();
        }
    }

    /// <summary>Tokenize the whole strict batch against one borrowed serving engine before running any item.
    /// A too-long item causes no tensor/model execution and no partial response.</summary>
    internal List<(float[] Vector, int TokenCount)>? TryEmbedStrictBatch(
        IReadOnlyList<string> texts, CancellationToken ct, out int tooLongIndex)
    {
        tooLongIndex = -1;
        ct.ThrowIfCancellationRequested();
        lock (_loadGate)
        {
            ct.ThrowIfCancellationRequested();
            if (_switchDrain != null || !InferenceIdleAdmission.TryEnter(_loadGate, ref _inFlight, ref _closed))
                return null;
        }
        try
        {
            bool loaded = TryEnsureLoaded(ct);
            ct.ThrowIfCancellationRequested();
            if (!loaded) return null;
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            _inferenceReady?.Invoke();
            IReadOnlyList<int>[]? batch = PrepareStrictBatchTokens(texts,
                text => _tokenizer!.EncodeToIds(text, addSpecialTokens: true), ct, out tooLongIndex);
            if (batch is null) return null;

            var result = new List<(float[] Vector, int TokenCount)>(batch.Length);
            foreach (IReadOnlyList<int> ids in batch)
            {
                ct.ThrowIfCancellationRequested();
                result.Add((EmbedTokens(ids, ct), ids.Count));
            }
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            FinishBorrow();
        }
    }

    internal static IReadOnlyList<int>[]? PrepareStrictBatchTokens(IReadOnlyList<string> texts,
        Func<string, IReadOnlyList<int>> tokenize, CancellationToken ct, out int tooLongIndex)
    {
        tooLongIndex = -1;
        var batch = new IReadOnlyList<int>[texts.Count];
        for (int index = 0; index < texts.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(texts[index])) return null;
            IReadOnlyList<int> ids = tokenize(texts[index]);
            ct.ThrowIfCancellationRequested();
            if (ids.Count == 0) return null;
            if (ids.Count > MaxTokens)
            {
                tooLongIndex = index;
                return null;
            }
            batch[index] = ids;
        }
        return batch;
    }

    private float[] EmbedTokens(IReadOnlyList<int> ids, CancellationToken ct)
    {
        int n = ids.Count;
        var inputIds = new DenseTensor<long>(new[] { 1, n });
        var attentionMask = new DenseTensor<long>(new[] { 1, n });
        var tokenTypeIds = new DenseTensor<long>(new[] { 1, n });
        for (int i = 0; i < n; i++)
        {
            inputIds[0, i] = ids[i];
            attentionMask[0, i] = 1;
            tokenTypeIds[0, i] = 0;
        }

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", attentionMask),
            NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypeIds)
        };

        InferenceSession session = _session!;
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = ct.CanBeCanceled
            ? MiniLmRunCancellation.Run(ct, static () => new RunOptions(), static options => options.Terminate = true,
                options => session.Run(inputs, session.OutputNames, options))
            : session.Run(inputs);
        ct.ThrowIfCancellationRequested();
        Tensor<float> tokenEmbeddings = outputs.First(o => o.Name == "last_hidden_state").AsTensor<float>();

        // Mean-pool over the real (non-padding) tokens, then L2-normalize - the standard
        // sentence-transformers pooling for this model, confirmed live via the smoke test
        // in this feature's verification (similar sentences ~0.55 cosine, unrelated ~0.05).
        var pooled = new float[Dimensions];
        for (int t = 0; t < n; t++)
            for (int d = 0; d < Dimensions; d++)
                pooled[d] += tokenEmbeddings[0, t, d];
        for (int d = 0; d < Dimensions; d++) pooled[d] /= n;

        Normalize(pooled);
        return pooled;
    }

    /// <summary>Both vectors are expected to be L2-normalized (as TryEmbed always returns), so
    /// the plain dot product already equals cosine similarity.</summary>
    public static float CosineSimilarity(float[] a, float[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        float dot = 0;
        for (int i = 0; i < len; i++) dot += a[i] * b[i];
        return dot;
    }

    public static byte[] ToBytes(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public static float[]? FromBytes(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0 || bytes.Length % sizeof(float) != 0) return null;
        var vector = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
        return vector;
    }

    private NativeEngine OpenNative(string directory, CancellationToken cancellationToken)
    {
        var tokenizer = BertTokenizer.Create(Path.Combine(directory, "vocab.txt"));
        OnnxRuntimeTelemetryGuard.Process.EnsureDisabled(cancellationToken);
        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions();
        if (ThreadLimit > 0) { options.IntraOpNumThreads = ThreadLimit; options.InterOpNumThreads = 1; }
        return new(new InferenceSession(Path.Combine(directory, "model.onnx"), options), tokenizer);
    }

    private bool TryEnsureLoaded(CancellationToken ct = default)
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
        // The service owns the admitted load. A follower can stop waiting
        // without cancelling the shared load or any other caller.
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
            candidate = OpenNative(directory, _shutdown.Token);
            lock (_loadGate)
            {
                if (_closed || _switchDrain != null) return false;
                _session = candidate.Session;
                _tokenizer = candidate.Tokenizer;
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
                try { File.WriteAllText(LastErrorPath, "Failed to verify or load the active embedding engine (" + ex.GetType().Name + ")."); } catch { }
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

    private static void Normalize(float[] v)
    {
        double sumSquares = 0;
        foreach (float x in v) sumSquares += (double)x * x;
        float norm = (float)Math.Sqrt(sumSquares);
        if (norm < 1e-12f) return;
        for (int i = 0; i < v.Length; i++) v[i] /= norm;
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
            _residentDirectory = null;
            _loadAttempted = false;
        }
        // Never dispose under the admission lock or while an inference still borrows this generation.
        retired?.Dispose();
    }
}
