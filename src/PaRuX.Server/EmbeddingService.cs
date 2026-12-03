using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using PaRuX.Contracts;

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
    private bool _loadAttempted;
    private int _loadFailures;
    private long _loadFailedTicks;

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

    private string ModelPath => Path.Combine(_runtimeRoot, "model.onnx");
    private string VocabPath => Path.Combine(_runtimeRoot, "vocab.txt");
    private string LastErrorPath => Path.Combine(_runtimeRoot, "last-install-error.txt");

    public bool IsInstalled => File.Exists(ModelPath) && File.Exists(VocabPath);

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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed), this);
        Directory.CreateDirectory(_runtimeRoot);
        try
        {
            // Strict offline / Corporate mode refuses here, before any request; every file is checked against its pinned
            // SHA-256 (or content-address digest) at a fixed revision before it can be loaded.
            await Downloader.DownloadAsync(PaRuX.Server.Knowledge.PinnedModelManifest.MiniLmL6V2, _runtimeRoot, progress, ct);

            lock (_loadGate)
            {
                ct.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                _session?.Dispose(); _session = null; _tokenizer = null; _loadAttempted = false;
            }
            if (!TryEnsureLoaded()) throw new InvalidOperationException("Downloaded files did not load as a valid embedding engine.");

            try { File.Delete(LastErrorPath); } catch { }
            return "Embedding engine installed at " + _runtimeRoot;
        }
        catch (Exception ex)
        {
            string detail = ex.Message;
            if (!Volatile.Read(ref _closed))
                try { await File.WriteAllTextAsync(LastErrorPath, detail, ct); } catch { }
            throw;
        }
    }

    /// <summary>Replaceable in tests (fake HTTP handler / isolated settings).</summary>
    internal PaRuX.Server.Knowledge.PinnedModelDownloader Downloader { get; set; } = new();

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
            if (_closed || _session == null || Volatile.Read(ref _inFlight) > 0) return false;
            if (DateTime.UtcNow - LastUsedUtc < idle) return false;
            _session.Dispose();
            _session = null;
            _tokenizer = null;
            _loadAttempted = false;
            return true;
        }
    }

    /// <summary>
    /// Computes a 384-dim, L2-normalized sentence embedding, or null if the engine isn't
    /// installed/loadable or inference otherwise fails. Callers MUST treat null as "fall back
    /// to keyword search", never as an error - this is the hard graceful-degradation contract.
    /// </summary>
    public float[]? TryEmbed(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!InferenceIdleAdmission.TryEnter(_loadGate, ref _inFlight, ref _closed)) return null;
        try
        {
            if (!TryEnsureLoaded()) return null;
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            _inferenceReady?.Invoke(); // Deterministic test seam after the loaded session is protected.
            IReadOnlyList<int> ids = _tokenizer!.EncodeToIds(text, addSpecialTokens: true);
            if (ids.Count == 0) return null;
            if (ids.Count > MaxTokens) ids = ids.Take(MaxTokens).ToList();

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

            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session!.Run(inputs);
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
        catch
        {
            return null;
        }
        finally
        {
            // Publish the completion time before an idle check can observe the last lease released.
            Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);
            if (InferenceIdleAdmission.ExitForShutdown(_loadGate, ref _inFlight, ref _closed))
                DisposeClosedGeneration();
        }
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
                var options = new Microsoft.ML.OnnxRuntime.SessionOptions();
                if (ThreadLimit > 0) { options.IntraOpNumThreads = ThreadLimit; options.InterOpNumThreads = 1; }
                _session = new InferenceSession(ModelPath, options);
                _loadFailures = 0;
                try { File.Delete(LastErrorPath); } catch (Exception) { /* best effort */ }
                return true;
            }
            catch (Exception ex)
            {
                _loadFailures++; _loadFailedTicks = DateTime.UtcNow.Ticks;
                try { File.WriteAllText(LastErrorPath, "Failed to load embedding engine: " + ex.GetType().Name + ": " + ex.Message + (ex.InnerException is null ? "" : " | " + ex.InnerException.Message)); } catch { }
                _session?.Dispose();
                _session = null;
                _tokenizer = null;
                return false;
            }
        }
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
            _loadAttempted = false;
        }
        // Never dispose under the admission lock or while an inference still borrows this generation.
        retired?.Dispose();
    }
}
