using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace PaRuX.Server;

public interface IAsyncRetrievalEmbeddingProvider
{
    RetrievalEmbeddingIdentity Identity { get; }
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<float[]?>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}

public interface IAsyncRetrievalRerankerProvider
{
    RetrievalRerankerIdentity Identity { get; }
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<float?>> ScoreBatchAsync(string query, IReadOnlyList<string> documents, CancellationToken cancellationToken);
}

internal enum LlamaRetrievalMode { Embedding, Reranking }

/// <summary>
/// The local embedding / reranking engine could not be reached even after the bounded wait-and-restart attempts. The text is
/// plain language in Italian and English (never a raw connection error); callers keep their work and resume later.
/// </summary>
public sealed class RetrievalEngineUnavailableException : IOException
{
    public const string FriendlyEnglish =
        "The document search engine did not answer in time (your PC is busy). Your files are safe: what is already indexed is kept and PaRuX will continue from where it stopped.";
    public const string FriendlyItalian =
        "Il motore di ricerca dei documenti non ha risposto in tempo (il PC è occupato). I tuoi file sono al sicuro: quanto già indicizzato resta salvato e PaRuX riprenderà da dove si è fermato.";
    public const string Friendly = FriendlyItalian + " / " + FriendlyEnglish;

    public RetrievalEngineUnavailableException(Exception? inner) : base(Friendly, inner) { }
}

/// <summary>
/// Dedicated llama-server lifecycle for retrieval models. It is deliberately separate from Chat's
/// interactive llama-server process: loading an embedding/reranker must not mutate Chat state,
/// prompt cache, model lock or conversation slots. The future VRAM scheduler decides whether this
/// process may stay hot; this class owns only one model/mode process and its loopback transport.
/// </summary>
internal sealed class LlamaRetrievalServer : IAsyncDisposable, IGamingHardOffParticipant
{
    private readonly string _modelPath;
    private readonly LlamaRetrievalMode _mode;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<CancellationToken, Task<bool>> _hasCuda;
    private readonly GamingChildScope _scope;
    private Process? _process;
    private HttpClient? _http;
    private string? _baseUrl;
    private string? _apiKey;
    private int _leases;

    /// <summary>
    /// How long one /health probe may take before the server is "not answering yet". A llama-server on a busy corporate CPU
    /// (80% RAM in use, paging, antivirus scanning the model) routinely needs several seconds; the former 500 ms limit
    /// declared a live server dead and killed it in the middle of an indexing batch.
    /// </summary>
    internal TimeSpan HealthProbeTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>How long a live process that does not answer /health is waited for before it is restarted.</summary>
    internal TimeSpan LiveServerGrace { get; set; } = TimeSpan.FromSeconds(45);
    /// <summary>Waits between the bounded recovery attempts of one request (its length is the attempt count).</summary>
    internal TimeSpan[] RecoveryDelays { get; set; } = { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(15) };

    /// <summary>Requests currently using the server. While it is above zero no other caller may stop or restart the process.</summary>
    internal int ActiveLeases => Volatile.Read(ref _leases);

    /// <summary>Test seam: replaces the llama-server launch (port) so a fake child can stand in. Production never sets it.</summary>
    internal Func<int, ProcessStartInfo>? LaunchOverrideForTests { get; set; }

    public LlamaRetrievalServer(LocalAiProcessManager runtime, string modelPath, LlamaRetrievalMode mode)
        : this(modelPath, mode, () => (runtime ?? throw new ArgumentNullException(nameof(runtime))).GamingActive,
            runtime.HardOff, runtime.HasCudaHeavyGpuAsync)
    {
    }

    internal LlamaRetrievalServer(
        string modelPath,
        LlamaRetrievalMode mode,
        Func<bool> gamingActive,
        GamingHardOffRegistry? registry,
        Func<CancellationToken, Task<bool>> hasCuda)
    {
        _modelPath = Path.GetFullPath(modelPath ?? throw new ArgumentNullException(nameof(modelPath)));
        _mode = mode;
        _hasCuda = hasCuda;
        _scope = new GamingChildScope("retrieval", gamingActive, registry);
    }

    public bool ModelExists => File.Exists(_modelPath) && _modelPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    public bool StopForGaming() => _scope.StopForGaming();

    public void ReopenAfterGaming() => _scope.ReopenAfterGaming();

    /// <summary>
    /// Runs one request against the retrieval server under the Gaming token. Whatever the interruption looks like
    /// (cancelled token, killed child, closed pipe, stale ticket) the caller gets the one typed Gaming error; a cancel
    /// by the caller itself is never rewritten.
    /// </summary>
    internal Task<T> RunAsync<T>(CancellationToken ct, Func<HttpClient, CancellationToken, Task<T>> body) =>
        _scope.RunAsync(ct, async (linked, ticket) =>
        {
            // The lease covers readiness AND the request: a concurrent caller readiness check can no longer
            // mistake a busy server for a dead one and kill it under this request.
            Interlocked.Increment(ref _leases);
            try
            {
                HttpClient http = await EnsureReadyAsync(linked, ticket).ConfigureAwait(false);
                return await body(http, linked).ConfigureAwait(false);
            }
            finally { Interlocked.Decrement(ref _leases); }
        });

    /// <summary>
    /// <see cref="RunAsync{T}"/> with bounded recovery: a refused/closed connection, a timeout or a server that died
    /// mid-request is waited out and the server restarted (at most <see cref="RecoveryDelays"/>.Length times), then the
    /// same request is repeated. Gaming and caller cancellation are never retried. After the last attempt the caller gets
    /// <see cref="RetrievalEngineUnavailableException"/> with a friendly, bilingual message.
    /// </summary>
    internal async Task<T> RunResilientAsync<T>(CancellationToken ct, Func<HttpClient, CancellationToken, Task<T>> body)
    {
        Exception? last = null;
        for (int attempt = 0; attempt <= RecoveryDelays.Length; attempt++)
        {
            if (attempt > 0) await Task.Delay(RecoveryDelays[attempt - 1], ct).ConfigureAwait(false);
            try { return await RunAsync(ct, body).ConfigureAwait(false); }
            catch (Exception ex) when (IsTransientEngineFailure(ex, ct)) { last = ex; }
        }
        throw new RetrievalEngineUnavailableException(last);
    }

    internal static bool IsTransientEngineFailure(Exception ex, CancellationToken callerToken)
    {
        if (callerToken.IsCancellationRequested || ex is UnavailableDuringGamingException) return false;
        return ex is HttpRequestException or IOException or SocketException or TimeoutException
            or TaskCanceledException or OperationCanceledException
            || (ex is InvalidOperationException && ex.Message.Contains("retrieval process", StringComparison.Ordinal));
    }

    public Task<HttpClient> EnsureReadyAsync(CancellationToken cancellationToken) =>
        RunAsync(cancellationToken, (http, _) => Task.FromResult(http));

    private async Task<HttpClient> EnsureReadyAsync(CancellationToken cancellationToken, long ticket)
    {
        if (!ModelExists) throw new FileNotFoundException("Retrieval GGUF model was not found.", _modelPath);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _scope.Check(ticket);
            // The admission disposes a child it confirmed dead when Gaming reopens, so a stale handle can throw here.
            if (IsRunning(_process) && _http != null)
            {
                if (await IsHealthyAsync(_http, cancellationToken).ConfigureAwait(false)) return _http;
                // Not answering is not the same as dead. Another request is using this very process: leave it alone.
                if (Volatile.Read(ref _leases) > 1) return _http;
                // Alive but slow (busy PC, paging): wait a bounded time before giving up on a process that may be
                // mid-load; a restart would only make the machine busier.
                if (await WaitForLiveServerAsync(_process!, _http, cancellationToken).ConfigureAwait(false)) return _http;
            }

            StopUnsafe();
            bool cuda = LaunchOverrideForTests != null || await _hasCuda(cancellationToken).ConfigureAwait(false);
            string runtimePath = cuda ? LocalAiPaths.RuntimeCudaPath : LocalAiPaths.RuntimeVulkanPath;
            string executable = Path.Combine(runtimePath, LocalAiPaths.LlamaServerExecutable);
            if (LaunchOverrideForTests == null && !File.Exists(executable))
                throw new FileNotFoundException("PaRuX llama-server runtime is not installed.", executable);

            int port = ReserveLoopbackPort();
            ProcessStartInfo start = LaunchOverrideForTests != null
                ? LaunchOverrideForTests(port)
                : new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = runtimePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
            if (LaunchOverrideForTests == null) Add(start,
                "--model", _modelPath,
                "--host", "127.0.0.1",
                "--port", port.ToString(),
                "--no-webui",
                "--parallel", "1");
            if (LaunchOverrideForTests == null)
            {
                if (_mode == LlamaRetrievalMode.Embedding)
                    Add(start, "--embedding");
                else
                    Add(start, "--reranking");
                if (!cuda) Add(start, "--device", VulkanDeviceSelector.ArgumentFor(VulkanDeviceSelector.ResolveBlockingChoice()));
            }
            // SEC-F01: this isolated server gets its own per-launch key, through its environment only.
            string apiKey = ManagedRuntimeCredentials.ApplyTo(start);
            _apiKey = apiKey;

            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            // Start and ownership registration are one critical section against the Gaming stop: nothing can spawn
            // after the hard-off closed admission, and a Gaming start always finds this child registered.
            _scope.StartOwned(process, ticket);
            // Track the running child at once: any failure below goes through StopUnsafe, which stops what _process holds.
            _process = process;
            ChildProcessJob.Assign(process);
            _ = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();

            // The port was reserved and released before launch, so another process could race to bind
            // it. Pin the exact launched identity; every connection must be answered by this process.
            ExpectedPeerIdentity? launched = ConnectedPeerAttestation.TryCaptureIdentity(process.Id);
            if (launched is null)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                _scope.Unregister(process);
                throw new InvalidOperationException("Could not verify the identity of the retrieval llama-server process.");
            }
            ExpectedPeerIdentity expectedPeer = launched.Value;
            var http = new HttpClient(AttestedLoopbackHttp.CreateHandler(
                _ => new[] { expectedPeer }, allowUnattestedWhenPlatformUnsupported: false))
            { Timeout = TimeSpan.FromMinutes(5) };
            ManagedRuntimeCredentials.Authorize(http, apiKey);
            _baseUrl = "http://127.0.0.1:" + port;
            _http = http;
            await WaitUntilHealthyAsync(process, http, stderr, cancellationToken).ConfigureAwait(false);
            // Late readiness: a Gaming start between the health check and here must not hand out a dead server.
            _scope.Check(ticket);
            return http;
        }
        catch
        {
            StopUnsafe();
            throw;
        }
        finally { _gate.Release(); }
    }

    public string BaseUrl => _baseUrl ?? throw new InvalidOperationException("Retrieval server is not ready.");

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { StopUnsafe(); }
        finally { _gate.Release(); }
    }

    private async Task WaitUntilHealthyAsync(
        Process process,
        HttpClient http,
        Task<string> stderr,
        CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow.AddMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                string error = stderr.IsCompletedSuccessfully ? await stderr.ConfigureAwait(false) : string.Empty;
                throw new InvalidOperationException("llama-server retrieval process exited during startup: " + Trim(error));
            }
            if (await IsHealthyAsync(http, cancellationToken).ConfigureAwait(false)) return;
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("llama-server retrieval process did not become healthy within 5 minutes.");
    }

    private async Task<bool> WaitForLiveServerAsync(Process process, HttpClient http, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + LiveServerGrace;
        while (IsRunning(process) && DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsHealthyAsync(http, cancellationToken).ConfigureAwait(false)) return true;
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<bool> IsHealthyAsync(HttpClient http, CancellationToken cancellationToken)
    {
        if (_baseUrl == null) return false;
        try
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probe.CancelAfter(HealthProbeTimeout);
            using HttpResponseMessage response = await http.GetAsync(_baseUrl + "/health", probe.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static bool IsRunning(Process? process)
    {
        if (process == null) return false;
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; }
    }

    private void StopUnsafe()
    {
        Process? process = _process;
        _process = null;
        HttpClient? http = _http;
        _http = null;
        _baseUrl = null;
        string? apiKey = _apiKey;
        _apiKey = null;
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
        if (process != null)
        {
            // A child that did not confirm exit stays registered, so the Gaming guard keeps reporting it as unconfirmed.
            bool exited;
            try { exited = process.HasExited || process.WaitForExit(1500); } catch { exited = false; }
            if (exited)
            {
                _scope.Unregister(process);
                try { process.Dispose(); } catch { }
            }
        }
        try { http?.Dispose(); } catch { }
        ManagedRuntimeCredentials.RetireKey(apiKey);
    }

    private static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void Add(ProcessStartInfo info, params string[] args)
    {
        foreach (string arg in args) info.ArgumentList.Add(arg);
    }

    private static string Trim(string text)
    {
        text = (ManagedRuntimeCredentials.Redact(text) ?? string.Empty).Trim();
        return text.Length <= 1200 ? text : text[..1200] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        _scope.Dispose();
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}

/// <summary>Batch embedding provider backed by llama.cpp's OpenAI-compatible /v1/embeddings API.</summary>
public sealed class LlamaCppEmbeddingProvider : IAsyncRetrievalEmbeddingProvider, IAsyncDisposable
{
    private readonly LlamaRetrievalServer _server;

    public LlamaCppEmbeddingProvider(
        LocalAiProcessManager runtime,
        string modelPath,
        string modelId,
        string revision,
        int dimensions,
        string instructionProfile = "retrieval")
        : this(new LlamaRetrievalServer(runtime, modelPath, LlamaRetrievalMode.Embedding),
            modelId, revision, dimensions, instructionProfile)
    {
    }

    /// <summary>Test seam: a provider over an injected server (fake child, injected Gaming signal).</summary>
    internal LlamaCppEmbeddingProvider(
        LlamaRetrievalServer server,
        string modelId,
        string revision,
        int dimensions,
        string instructionProfile = "retrieval")
    {
        if (dimensions <= 0) throw new ArgumentOutOfRangeException(nameof(dimensions));
        _server = server;
        Identity = new RetrievalEmbeddingIdentity(
            "llama-cpp-embedding", modelId, revision, dimensions, instructionProfile);
    }

    public RetrievalEmbeddingIdentity Identity { get; }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        if (!_server.ModelExists) return false;
        try { await _server.EnsureReadyAsync(cancellationToken).ConfigureAwait(false); return true; }
        catch { return false; }
    }

    public async Task<IReadOnlyList<float[]?>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        if (texts == null) throw new ArgumentNullException(nameof(texts));
        if (texts.Count == 0) return Array.Empty<float[]?>();
        if (texts.Count > 128) throw new InvalidDataException("A single retrieval embedding batch is limited to 128 inputs.");
        if (texts.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Embedding batch contains an empty input.");

        // The whole exchange runs under the server's Gaming token: a Gaming start cancels it and yields the typed error.
        return await _server.RunResilientAsync(cancellationToken, async (http, ct) =>
        {
        using HttpResponseMessage response = await http.PostAsJsonAsync(
            _server.BaseUrl + "/v1/embeddings",
            new { input = texts, model = Identity.ModelId, encoding_format = "float" },
            ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return DecodeBatch(json.RootElement, texts.Count, Identity.Dimensions, ct);
        }).ConfigureAwait(false);
    }

    internal static IReadOnlyList<float[]?> DecodeBatch(JsonElement root, int count, int dimensions, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("llama.cpp embeddings response did not contain a data array.");

        var result = Enumerable.Repeat<float[]?>(null, count).ToArray();
        Span<bool> claimed = stackalloc bool[count];
        claimed.Clear();
        foreach (JsonElement item in data.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!RetrievalResponseSlot.TryClaim(item, claimed, out int index)
                || !item.TryGetProperty("embedding", out JsonElement vectorElement)
                || vectorElement.ValueKind != JsonValueKind.Array) continue;
            float[] vector = vectorElement.EnumerateArray().Select(value => value.GetSingle()).ToArray();
            if (vector.Length != dimensions)
                throw new InvalidDataException(
                    $"Embedding dimension mismatch: expected {dimensions}, received {vector.Length}.");
            if (vector.Any(value => !float.IsFinite(value)))
                throw new InvalidDataException("Embedding response contained a non-finite component.");
            Normalize(vector);
            result[index] = vector;
        }
        if (result.Any(vector => vector == null))
            throw new InvalidDataException("llama.cpp embedding batch returned fewer vectors than requested.");
        return (IReadOnlyList<float[]?>)result;
    }

    private static void Normalize(float[] vector)
    {
        double sum = 0;
        foreach (float value in vector) sum += value * value;
        double norm = Math.Sqrt(sum);
        if (norm <= 1e-12) throw new InvalidDataException("Embedding vector has zero norm.");
        for (int i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}

/// <summary>Batch reranker provider backed by llama.cpp's /v1/rerank endpoint.</summary>
public sealed class LlamaCppRerankerProvider : IAsyncRetrievalRerankerProvider, IAsyncDisposable
{
    private readonly LlamaRetrievalServer _server;

    public LlamaCppRerankerProvider(
        LocalAiProcessManager runtime,
        string modelPath,
        string modelId,
        string revision,
        string? instructionProfile = "retrieval")
    {
        _server = new LlamaRetrievalServer(runtime, modelPath, LlamaRetrievalMode.Reranking);
        Identity = new RetrievalRerankerIdentity("llama-cpp-reranker", modelId, revision, instructionProfile);
    }

    public RetrievalRerankerIdentity Identity { get; }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        if (!_server.ModelExists) return false;
        try { await _server.EnsureReadyAsync(cancellationToken).ConfigureAwait(false); return true; }
        catch { return false; }
    }

    public async Task<IReadOnlyList<float?>> ScoreBatchAsync(
        string query,
        IReadOnlyList<string> documents,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new InvalidDataException("Reranker query is required.");
        if (documents == null) throw new ArgumentNullException(nameof(documents));
        if (documents.Count == 0) return Array.Empty<float?>();
        if (documents.Count > 128) throw new InvalidDataException("A single reranker batch is limited to 128 documents.");
        if (documents.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("Reranker batch contains an empty document.");

        return await _server.RunResilientAsync(cancellationToken, async (http, ct) =>
        {
        using HttpResponseMessage response = await http.PostAsJsonAsync(
            _server.BaseUrl + "/v1/rerank",
            new { model = Identity.ModelId, query, top_n = documents.Count, documents },
            ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

        return DecodeBatch(json.RootElement, documents.Count, ct);
        }).ConfigureAwait(false);
    }

    internal static IReadOnlyList<float?> DecodeBatch(JsonElement root, int count, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        JsonElement array = root.ValueKind == JsonValueKind.Array
            ? root
            : root.TryGetProperty("results", out JsonElement results) && results.ValueKind == JsonValueKind.Array
                ? results
                : throw new InvalidDataException("llama.cpp reranker response did not contain a results array.");

        var scores = Enumerable.Repeat<float?>(null, count).ToArray();
        Span<bool> claimed = stackalloc bool[count];
        claimed.Clear();
        foreach (JsonElement item in array.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!RetrievalResponseSlot.TryClaim(item, claimed, out int index)) continue;
            if (!TryReadScore(item, out float score) || !float.IsFinite(score)) continue;
            scores[index] = score;
        }
        if (scores.All(score => !score.HasValue))
            throw new InvalidDataException("llama.cpp reranker response contained no usable scores.");
        return (IReadOnlyList<float?>)scores;
    }

    private static bool TryReadScore(JsonElement item, out float score)
    {
        score = 0;
        foreach (string name in new[] { "relevance_score", "score" })
        {
            if (item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number)
            {
                score = value.GetSingle();
                return true;
            }
        }
        return false;
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}


// Both retrieval formats correlate results by request ordinal, not response
// order. Claim the slot before decoding its value so a later row cannot
// silently replace even an unusable first observation.
internal static class RetrievalResponseSlot
{
    internal static bool TryClaim(JsonElement row, Span<bool> claimed, out int index)
    {
        index = -1;
        if (row.ValueKind != JsonValueKind.Object) return false;
        JsonElement value = default;
        foreach (JsonProperty property in row.EnumerateObject())
        {
            if (!property.NameEquals("index")) continue;
            if (value.ValueKind != JsonValueKind.Undefined)
                throw new InvalidDataException("A retrieval response row declares its index more than once.");
            value = property.Value;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out index)
            || (uint)index >= (uint)claimed.Length) return false;
        if (claimed[index])
            throw new InvalidDataException("The retrieval response contains more than one row for an input index.");
        claimed[index] = true;
        return true;
    }
}
