using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Multilingual sentence embeddings for document search (intfloat/multilingual-e5-small, int8 ONNX, 384 dimensions, MIT licence).
/// The previous default (all-MiniLM-L6-v2) was trained mostly on English: an Italian question found the right English passage as
/// its first hit in only 14% of the measured cases, against 57% for this model (and 60% against 90% for Italian over Italian).
///
/// e5 models need a role prefix: "query: " for the question, "passage: " for every indexed text. The retrieval layer already separates
/// the two (TryEmbed for questions, TryEmbedBatch for passages), so the prefix is added here and nothing above changes.
///
/// Behaviour contract shared with the other providers: never throws, returns null when the engine is missing or a call fails
/// (callers then fall back to keyword search), loads on first use and releases its memory after a period without requests.
/// Files live under ai-runtimes/embeddings-e5 and are verified against pinned SHA-256 digests before they are accepted.
/// </summary>
public sealed class MultilingualE5EmbeddingProvider : IRetrievalEmbeddingProvider, IUnloadableModel, IDisposable
{
    public const string ProviderId = "onnx-multilingual-e5-small";
    public const int Dimensions = 384;
    private const int MaxTokens = 512;
    private const int BatchSize = 8;

    public static RetrievalEmbeddingIdentity DefaultIdentity { get; } = new(
        ProviderId, "intfloat/multilingual-e5-small", "xenova-int8-761b726", Dimensions, "e5-query-passage-prefixes");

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

    public MultilingualE5EmbeddingProvider() : this(DefaultRoot) { }

    internal MultilingualE5EmbeddingProvider(string runtimeRoot)
    {
        _root = runtimeRoot;
        // A Corporate PC gives the memory back sooner; a desktop keeps the model warm for a few minutes between questions.
        _unloader = new IdleModelUnloader(this, () => CorporateMode.IsActive ? TimeSpan.FromSeconds(120) : TimeSpan.FromMinutes(10));
    }

    private static string DefaultRoot => Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "embeddings-e5");
    private string PackWorkspace => Path.Combine(_root, ".parux-packs");
    private const PinnedRetrievalPackStage.Engine PackEngine = PinnedRetrievalPackStage.Engine.MultilingualE5;
    private string LastErrorPath => Path.Combine(_root, "last-install-error.txt");

    public RetrievalEmbeddingIdentity Identity => DefaultIdentity;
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

    /// <summary>Cosine floor below which a hit is noise. Calibrated on 30 unambiguous questions over the evaluation corpus (int8 model):
    /// the weakest correct passage scored 0.495 (10th percentile 0.561, median 0.666), while the typical unrelated passage among the top 100
    /// scored 0.43 (median). 0.45 removes the noise without losing a correct passage; ranking and the reranker do the rest.</summary>
    public float RelevanceThreshold => 0.45f;

    /// <summary>Status for the UI and the package smoke test. With <paramref name="probe"/> one real embedding is computed first, so a model that is present but cannot run is reported.</summary>
    public object GetStatus(bool probe = false)
    {
        int? probeDimensions = probe ? TryEmbed("probe")?.Length : null;
        string? selected = null;
        if (!Volatile.Read(ref _closed))
            try { selected = ResolveInstalledDirectory(verifyPins: false); }
            catch (Exception ex) when (IsPackReadFailure(ex)) { }
        bool loaded = selected != null && IsLoaded &&
            string.Equals(selected, Volatile.Read(ref _residentDirectory), StringComparison.Ordinal);
        return new { installed = selected != null, loaded, dimensions = Dimensions, model = Identity.ModelId, probeDimensions, lastError = SafeRead(LastErrorPath) };
    }

    public float[]? TryEmbed(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return MultilingualRetrievalBatch.Run<float[]?>(1, 1, TryBorrow, TryEnsureLoaded,
            (_, _) => Embed(new[] { "query: " + text }), FinishBorrow)[0];
    }

    public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
        MultilingualRetrievalBatch.Run<float[]?>(texts.Count, BatchSize, TryBorrow, TryEnsureLoaded,
            (start, count) =>
            {
                var slice = new List<string>(count);
                for (int i = start; i < start + count; i++) slice.Add("passage: " + (texts[i] ?? string.Empty));
                return Embed(slice);
            }, FinishBorrow);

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
                    throw new IOException("The multilingual embedding pack workspace could not be protected.");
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
                if (_switchDrain != null) throw new InvalidOperationException("The multilingual embedding engine is switching.");
                _switchDrain = drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_inFlight == 0) drain.TrySetResult();
            }

            await EmbeddingPackReplacement.RunAsync(drain.Task, PackDrainBudget, RetireServing,
                () =>
                {
                    try { return OpenNative(candidateFolder, token); }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        throw new InvalidOperationException("The verified multilingual embedding pack could not start. The previous pack remains selected.");
                    }
                },
                async candidate =>
                {
                    OfflinePolicy.ThrowIfBlocked("the multilingual embedding pack activation", SettingsOverrideForTests);
                    await store.ActivateAsync(id, observed.Selection, token, commit =>
                    {
                        lock (_gate)
                        {
                            token.ThrowIfCancellationRequested();
                            ObjectDisposedException.ThrowIf(_closed, this);
                            OfflinePolicy.ThrowIfBlocked("the multilingual embedding pack activation", SettingsOverrideForTests);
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
                        throw new InvalidOperationException("The multilingual embedding pack commit did not bind the candidate.");
                },
                candidate =>
                {
                    if (!nativeOwnershipTransferred) candidate.Session.Dispose();
                }, token).ConfigureAwait(false);
            try { File.Delete(LastErrorPath); } catch { }
            return "The verified multilingual embedding pack is active and its engine loaded.";
        }
        catch (Exception ex)
        {
            if (!Volatile.Read(ref _closed))
            {
                string detail = ex is OfflineBlockedException ? ex.Message :
                    "The multilingual embedding engine was not switched. The previously selected pack was retained.";
                try { await File.WriteAllTextAsync(LastErrorPath, detail, ct).ConfigureAwait(false); } catch { }
            }
            if (ex is OfflineBlockedException or OperationCanceledException or ObjectDisposedException) throw;
            if (ex is ModelIntegrityException)
                throw new ModelIntegrityException("The private multilingual embedding pack failed its pinned integrity check.");
            // Do not surface private generation paths or native constructor details through the API.
            throw new InvalidOperationException("The multilingual embedding engine was not switched. The previously selected pack was retained.");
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
                System.Diagnostics.Trace.TraceWarning("A multilingual embedding pack stage could not be safely cleaned.");
            }
        }

        void RetireServing()
        {
            InferenceSession? retired;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_inFlight != 0) throw new InvalidOperationException("The multilingual embedding engine did not drain.");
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
            throw new InvalidDataException("A local multilingual embedding pack workspace is required.");
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
        {
            if (directory.LinkTarget != null || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A linked multilingual embedding pack workspace is not allowed.");
        }
    }

    internal KnowledgeSettingsStore? SettingsOverrideForTests { get; set; }
    internal Func<string, CancellationToken, Task<PinnedRetrievalPackStage>>? PreparePackForTests { get; set; }
    internal Func<string, RetrievalPackGenerationStore>? PackStoreForTests { get; set; }
    private RetrievalPackGenerationStore CreatePackStore(string workspace) =>
        PackStoreForTests?.Invoke(workspace) ?? new RetrievalPackGenerationStore(workspace, PackEngine);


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

    private float[]?[] Embed(IReadOnlyList<string> texts)
    {
        var output = new float[]?[texts.Count];
        try
        {
            var ids = texts.Select(t => _tokenizer!.Encode(t, MaxTokens)).ToArray();
            int batch = ids.Length, width = ids.Max(a => a.Length);
            var inputIds = new DenseTensor<long>(new[] { batch, width });
            var mask = new DenseTensor<long>(new[] { batch, width });
            var types = new DenseTensor<long>(new[] { batch, width });
            for (int b = 0; b < batch; b++)
                for (int t = 0; t < width; t++)
                {
                    bool real = t < ids[b].Length;
                    inputIds[b, t] = real ? ids[b][t] : _tokenizer!.PadId;
                    mask[b, t] = real ? 1 : 0;
                }
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
                NamedOnnxValue.CreateFromTensor("attention_mask", mask)
            };
            if (_inputNames.Contains("token_type_ids")) inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", types));
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> run = _session!.Run(inputs);
            Tensor<float> hidden = run.First().AsTensor<float>();
            Span<double> pooled = stackalloc double[Dimensions];
            for (int b = 0; b < batch; b++)
            {
                pooled.Clear();
                int real = ids[b].Length;
                bool finite = true;
                for (int t = 0; t < real && finite; t++)
                    for (int d = 0; d < Dimensions; d++)
                    {
                        float value = hidden[b, t, d];
                        if (!float.IsFinite(value)) { finite = false; break; }
                        pooled[d] += value;
                    }
                if (!finite) continue;

                // Dividing by the unmasked token count cancels out in L2 normalization.
                // Keep both the sum and norm in double: finite float activations can
                // overflow a float sum or be too small to normalize with a fixed cutoff.
                double squaredNorm = 0;
                foreach (double value in pooled) squaredNorm += value * value;
                if (squaredNorm <= 0 || !double.IsFinite(squaredNorm)) continue;
                double norm = Math.Sqrt(squaredNorm);
                var embedding = new float[Dimensions];
                for (int d = 0; d < Dimensions; d++) embedding[d] = (float)(pooled[d] / norm);
                output[b] = embedding;
            }
            return output;
        }
        catch (Exception)
        {
            return new float[]?[texts.Count];       // keyword search takes over; never an error for the caller
        }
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
                try { File.WriteAllText(LastErrorPath, "Failed to load the active multilingual embedding engine (" + ex.GetType().Name + ")."); } catch { }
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
