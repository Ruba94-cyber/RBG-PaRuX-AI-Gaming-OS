using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using PaRuX.Contracts;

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
    private bool _loadAttempted;
    private int _loadFailures;
    private long _loadFailedTicks;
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
            if (_closed || _session is null || Volatile.Read(ref _inFlight) != 0 ||
                DateTime.UtcNow - LastUsedUtc < idle)
                return false;
            _session.Dispose();
            _session = null;
            _tokenizer = null;
            _outputName = null;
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

    private string ModelPath => Path.Combine(_runtimeRoot, "model.onnx");
    private string VocabPath => Path.Combine(_runtimeRoot, "vocab.txt");
    private string LastErrorPath => Path.Combine(_runtimeRoot, "last-install-error.txt");

    public bool IsInstalled => File.Exists(ModelPath) && File.Exists(VocabPath);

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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed), this);
        Directory.CreateDirectory(_runtimeRoot);
        try
        {
            // Strict offline / Corporate refuses before any request; every file is checked against its pinned digest at a
            // fixed revision and discarded (fail closed) on mismatch before it can be loaded.
            await Downloader.DownloadAsync(PaRuX.Server.Knowledge.PinnedModelManifest.RerankerMsMarcoMiniLm, _runtimeRoot, progress, ct);

            lock (_loadGate)
            {
                ct.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                _session?.Dispose(); _session = null; _tokenizer = null; _outputName = null; _loadAttempted = false;
            }
            if (!TryEnsureLoaded()) throw new InvalidOperationException("Downloaded files did not load as a valid reranker engine.");

            try { File.Delete(LastErrorPath); } catch { /* best effort */ }
            return "Reranker engine installed at " + _runtimeRoot;
        }
        catch (Exception ex)
        {
            if (!Volatile.Read(ref _closed))
                try { await File.WriteAllTextAsync(LastErrorPath, ex.Message, ct); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>Replaceable in tests (fake HTTP handler / isolated settings).</summary>
    internal PaRuX.Server.Knowledge.PinnedModelDownloader Downloader { get; set; } = new();

    /// <summary>Relevance score for one (query, document) pair - higher is more relevant. Null if
    /// the engine isn't installed/loadable, either input is empty, or inference otherwise fails.
    /// Callers MUST treat null as "skip reranking, keep the original order", never as an error.</summary>
    public float? TryScore(string? query, string? document)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(document)) return null;
        if (!InferenceIdleAdmission.TryEnter(_loadGate, ref _inFlight, ref _closed)) return null;
        try
        {
            if (!TryEnsureLoaded()) return null;
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            _inferenceReady?.Invoke(); // Deterministic test seam after the loaded session is protected.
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

            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session!.Run(inputs);
            DisposableNamedOnnxValue output = outputs.FirstOrDefault(o => o.Name == _outputName) ?? outputs.First();
            Tensor<float> logits = output.AsTensor<float>();
            return logits.Length > 0 ? logits.First() : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            // An idle unloader cannot dispose the session until the last
            // inference has fully completed, even when a score failed.
            // Publish the completion time before an idle check can observe the last lease released.
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            if (InferenceIdleAdmission.ExitForShutdown(_loadGate, ref _inFlight, ref _closed))
                DisposeClosedGeneration();
        }
    }

    /// <summary>Scores every document against the query and returns the top results by score
    /// descending, capped at topK (default: all of them). Documents the engine fails to score
    /// (null from TryScore) are dropped rather than guessed at with a fabricated score - a caller
    /// that gets fewer results back than it sent in should treat that as a partial-degradation
    /// signal, not silently trust a padded ranking.</summary>
    public List<RerankResult> Rerank(string query, IReadOnlyList<string> documents, int? topK = null)
    {
        var scored = new List<RerankResult>();
        for (int i = 0; i < documents.Count; i++)
        {
            float? score = TryScore(query, documents[i]);
            if (score.HasValue) scored.Add(new RerankResult { Index = i, Document = documents[i], Score = score.Value });
        }
        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        return topK.HasValue && topK.Value >= 0 ? scored.Take(topK.Value).ToList() : scored;
    }

    private bool TryEnsureLoaded()
    {
        lock (_loadGate)
        {
            if (_closed) return false;
            if (_session != null && _tokenizer != null) return true;
            if (!IsInstalled) return false;
            if (_loadAttempted && !OnnxLoadRetryPolicy.MayRetry(_loadFailures, _loadFailedTicks, DateTime.UtcNow)) return false; // bounded retry after a cool-down
            _loadAttempted = true;
            try
            {
                _tokenizer = BertTokenizer.Create(VocabPath);
                _session = new InferenceSession(ModelPath);
                _outputName = _session.OutputMetadata.Keys.FirstOrDefault(k => k == "logits")
                    ?? _session.OutputMetadata.Keys.FirstOrDefault();
                _loadFailures = 0;
                try { File.Delete(LastErrorPath); } catch (Exception) { /* best effort */ }
                return true;
            }
            catch (Exception ex)
            {
                _loadFailures++; _loadFailedTicks = DateTime.UtcNow.Ticks;
                try { File.WriteAllText(LastErrorPath, "Failed to load reranker engine: " + ex.GetType().Name + ": " + ex.Message + (ex.InnerException is null ? "" : " | " + ex.InnerException.Message)); } catch { /* best effort */ }
                _session?.Dispose();
                _session = null;
                _tokenizer = null;
                return false;
            }
        }
    }

    private static string? SafeRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch { return null; }
    }

    public void Dispose()
    {
        if (InferenceIdleAdmission.Close(_loadGate, ref _inFlight, ref _closed))
            DisposeClosedGeneration();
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
            _loadAttempted = false;
        }
        // Never dispose under the admission lock or while an inference still borrows this generation.
        retired?.Dispose();
    }
}
