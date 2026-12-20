﻿using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Counts prompt tokens with the tokenizer the model is actually being served with, instead of the
/// character heuristic in <see cref="PaRuX.Intelligence.ConversationWindowPlanner"/>.
/// Per-text counts keep planning cheap and cacheable. A separate final-payload path uses
/// llama-server's chat input-token endpoint so the actual chat template, tools, response schema and
/// template kwargs are verified together before generation when the managed baseline is active.
/// </summary>
public sealed class RuntimeTokenCounter
{
    /// <summary>
    /// How a token count was obtained. Callers surface this so an estimate is never presented as a
    /// measurement: <see cref="Tokenizer"/> counts come from the serving runtime's own tokenizer per
    /// text, <see cref="Estimated"/> counts come from the character heuristic.
    /// </summary>
    internal enum CountBasis { Estimated, PartlyEstimated, Tokenizer }

    /// <summary>Counts prepared against runtime measurements; an unseen text downgrades the basis.</summary>
    internal readonly record struct PreparedCounter
    {
        private readonly Func<CountBasis>? _basisProvider;

        internal PreparedCounter(Func<string, int> count, CountBasis basis)
            : this(count, () => basis)
        {
        }

        internal PreparedCounter(Func<string, int> count, Func<CountBasis> basisProvider)
        {
            Count = count;
            _basisProvider = basisProvider;
        }

        internal Func<string, int> Count { get; }
        internal CountBasis Basis => _basisProvider?.Invoke() ?? CountBasis.Estimated;

        internal PaRuX.Intelligence.ConversationWindowPlanner.TokenCountBasis PlanBasis => Basis switch
        {
            CountBasis.Tokenizer => PaRuX.Intelligence.ConversationWindowPlanner.TokenCountBasis.Tokenizer,
            CountBasis.PartlyEstimated => PaRuX.Intelligence.ConversationWindowPlanner.TokenCountBasis.PartlyEstimated,
            _ => PaRuX.Intelligence.ConversationWindowPlanner.TokenCountBasis.Estimated
        };
    }

    private const int MaximumCachedCounts = 512;
    private static readonly TimeSpan TextPreparationDeadline = TimeSpan.FromSeconds(2);
    private const int MaximumActiveTextProbes = 4;
    private static readonly SemaphoreSlim TextProbeSlots = new(MaximumActiveTextProbes);
    internal const int PerMessageTemplateOverheadTokens = 8;
    private const string Separator = "\u0000";

    private readonly HttpClient _http;
    private readonly IRuntimeTokenCountCache _cache;
    private readonly ConcurrentQueue<string> _order = new();

    private sealed class CountBasisTracker(CountBasis initialBasis)
    {
        private int _basis = (int)initialBasis;

        internal CountBasis Basis => (CountBasis)Volatile.Read(ref _basis);

        internal void MarkEstimated() => Interlocked.CompareExchange(
            ref _basis, (int)CountBasis.PartlyEstimated, (int)CountBasis.Tokenizer);
    }

    public RuntimeTokenCounter(HttpClient http)
        : this(http, new ConcurrentRuntimeTokenCountCache())
    {
    }

    internal RuntimeTokenCounter(HttpClient http, IRuntimeTokenCountCache cache)
    {
        _http = http;
        _cache = cache;
    }

    public Task<Func<string, int>> PrepareAsync(
        string providerEndpoint, string model, IEnumerable<string> texts, CancellationToken cancellationToken) =>
        PrepareAsync(
            providerEndpoint,
            model,
            ResolveRuntimeTokenizerIdentity(providerEndpoint, model),
            texts,
            cancellationToken);

    public Task<Func<string, int>> PrepareAsync(
        string providerEndpoint, string model, IEnumerable<string> texts, CancellationToken cancellationToken, string? explicitModelPath) =>
        PrepareAsync(
            providerEndpoint,
            model,
            ResolveRuntimeTokenizerIdentity(providerEndpoint, model, explicitModelPath),
            texts,
            cancellationToken);

    public void ClearCache()
    {
        _cache.Clear();
        while (_order.TryDequeue(out _)) { }
    }

    internal async Task<Func<string, int>> PrepareAsync(
        string providerEndpoint,
        string model,
        string tokenizerIdentity,
        IEnumerable<string> texts,
        CancellationToken cancellationToken) =>
        (await PrepareWithBasisAsync(providerEndpoint, model, tokenizerIdentity, texts, cancellationToken)
            .ConfigureAwait(false)).Count;

    /// <summary>Like <c>PrepareAsync</c> but also reports whether the counter is tokenizer-backed.</summary>
    internal Task<PreparedCounter> PrepareWithBasisAsync(
        string providerEndpoint, string model, IEnumerable<string> texts, CancellationToken cancellationToken, string? explicitModelPath) =>
        PrepareWithBasisAsync(
            providerEndpoint,
            model,
            ResolveRuntimeTokenizerIdentity(providerEndpoint, model, explicitModelPath),
            texts,
            cancellationToken);

    /// <summary>
    /// A tokenizer identity may key the shared cache only while it names one backend generation:
    /// the resolved model file plus the llama-server PID and start time, so a swap/restart
    /// produces a different key. An unresolved model can change within one hot-pool process.
    /// If either the model or backend could not be resolved, counts are priced per call only.
    /// An external provider's model alias can be reused after a server or model swap.
    /// </summary>
    internal static bool IsStableTokenizerIdentity(string? identity) =>
        !string.IsNullOrWhiteSpace(identity)
        && !identity.Contains("backend=unresolved", StringComparison.Ordinal)
        && !identity.Contains("backend=unknown", StringComparison.Ordinal)
        && !identity.Contains("identity=unresolved", StringComparison.Ordinal)
        && !(identity.StartsWith("managed-alias:", StringComparison.Ordinal)
            && identity.Contains("|model=unresolved|", StringComparison.Ordinal));

    internal async Task<PreparedCounter> PrepareWithBasisAsync(
        string providerEndpoint,
        string model,
        string tokenizerIdentity,
        IEnumerable<string> texts,
        CancellationToken cancellationToken)
    {
        var estimated = new PreparedCounter(
            PaRuX.Intelligence.ConversationWindowPlanner.EstimateTokens, CountBasis.Estimated);
        string endpoint = (providerEndpoint ?? string.Empty).Trim().TrimEnd('/');
        if (endpoint.Length == 0) return estimated;
        // The managed llama-server router dispatches the tokenization request by
        // its body model. A cache key alone cannot pick the same tokenizer as Chat.
        string? managedModel = string.Equals(endpoint, LocalRuntimeService.CurrentManagedProviderEndpoint,
            StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(model) ? model : null;
        string scope = endpoint + Separator + (model ?? string.Empty) + Separator + (tokenizerIdentity ?? string.Empty);
        bool shared = IsStableTokenizerIdentity(tokenizerIdentity);
        string[] corpus = texts.Where(text => !string.IsNullOrEmpty(text))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        int[] counts = new int[corpus.Length];
        // A slow cache miss must not prevent a later cache hit from participating.
        // Snapshot hits first; retain them and timely responses even if the global
        // cache evicts those entries while another preparation is running.
        var misses = new List<(int Index, string? Key)>();
        for (int i = 0; i < corpus.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? key = shared ? Key(scope, corpus[i]) : null;
            if (key is not null && _cache.TryGetValue(key, out int cached))
                counts[i] = cached;
            else
                misses.Add((i, key));
        }

        if (misses.Count > 0)
        {
            // At most one optional measurement window for the whole corpus,
            // not a transport timeout for every batch. Keep the final rendered
            // prompt check independent of this approximate planning phase.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TextPreparationDeadline);
            try
            {
                await Parallel.ForEachAsync(misses,
                    new ParallelOptions { MaxDegreeOfParallelism = MaximumActiveTextProbes, CancellationToken = budget.Token },
                    async (miss, ct) =>
                    {
                        int tokens = await TokenizeAsync(endpoint, managedModel, corpus[miss.Index], ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        counts[miss.Index] = tokens;
                        if (miss.Key is not null && tokens > 0) Remember(miss.Key, tokens);
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Completed measurements are still useful. Unmeasured texts
                // remain zero here and are priced by the estimate below.
            }
        }
        cancellationToken.ThrowIfCancellationRequested();

        var measured = new Dictionary<string, int>(StringComparer.Ordinal);
        long characters = 0, tokens = 0;
        for (int i = 0; i < corpus.Length; i++)
        {
            if (counts[i] <= 0) continue;
            measured.Add(corpus[i], counts[i]);
            characters += corpus[i].Length;
            tokens += counts[i];
        }
        if (tokens == 0) return estimated;
        double observed = Math.Max(0.25, (double)characters / tokens);
        bool allMeasured = measured.Count == corpus.Length;
        var basis = new CountBasisTracker(allMeasured ? CountBasis.Tokenizer : CountBasis.PartlyEstimated);

        return new PreparedCounter(text =>
        {
            if (string.IsNullOrEmpty(text))
            {
                basis.MarkEstimated();
                return PaRuX.Intelligence.ConversationWindowPlanner.EstimateTokens(text);
            }
            if (measured.TryGetValue(text, out int count))
                return count + PerMessageTemplateOverheadTokens;
            basis.MarkEstimated();
            return (int)Math.Ceiling(text.Length / observed) + PerMessageTemplateOverheadTokens;
        }, () => basis.Basis);
    }

    internal async Task<int?> TryCountRenderedChatPromptAsync(
        string providerEndpoint, JsonObject providerPayload, CancellationToken cancellationToken,
        TextLaunchBinding? expectedLaunch = null, Func<bool>? stillAdmitted = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ManagedRenderedPromptScope.Capture(providerEndpoint, LocalRuntimeService.CurrentManagedProviderEndpoint,
            providerPayload, expectedLaunch) is not { } scope) return null;
        bool Current(ManagedRenderedPromptScope candidate) =>
            (stillAdmitted?.Invoke() ?? true) && !GamingHardOffWatch.MarkerActive() && !HotModelPoolCatalog.IsActive
            && string.Equals(providerEndpoint.TrimEnd('/'), LocalRuntimeService.CurrentManagedProviderEndpoint,
                StringComparison.Ordinal)
            && ReferenceEquals(candidate.Launch, LocalAiProcessManager.ReadTextLaunchBinding())
            && candidate.Launch.OwnsContextProbeCredential(candidate.Endpoint.Port)
            && candidate.Launch.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding);
        try
        {
            return await scope.CountAsync(providerPayload, Current, async (exact, payload, isCurrent, ct) =>
            {
                // Do not let the generic managed handler substitute a newly
                // published peer (or the same-process benchmark listener).
                using var http = new HttpClient(AttestedLoopbackHttp.CreateHandler(
                    peer => exact.OwnsSocket(peer) && isCurrent()
                        ? [exact.Launch.Identity] : Array.Empty<ExpectedPeerIdentity>(),
                    allowUnattestedWhenPlatformUnsupported: false,
                    connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy))
                { Timeout = _http.Timeout, MaxResponseContentBufferSize = _http.MaxResponseContentBufferSize };
                if (!isCurrent() || !exact.Launch.AuthorizeContextProbe(http, exact.Endpoint.Port) || !isCurrent())
                    return null;
                return await new RuntimeTokenCounter(http).CountRenderedChatPromptCoreAsync(
                    exact.Endpoint.GetLeftPart(UriPartial.Authority), payload, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal const int MaximumRenderedTokenResponseBytes = 4 * 1024;
    internal const int MaximumTextTokenResponseBytes = 4 * 1024 * 1024;

    /// <summary>Ungated rendered-count request. Production callers go through the ownership gate above.</summary>
    internal async Task<int?> CountRenderedChatPromptCoreAsync(
        string endpoint, JsonObject providerPayload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(providerPayload);
        cancellationToken.ThrowIfCancellationRequested();

        string body = SerializeRenderedPrompt(providerPayload, out string? requestedModel);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // ResponseHeadersRead ends HttpClient's own timeout at the headers. Keep an independent
        // deadline across headers and body to preserve the former whole-response time budget.
        if (_http.Timeout != Timeout.InfiniteTimeSpan) budget.CancelAfter(_http.Timeout);
        CancellationToken ct = budget.Token;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint + "/v1/chat/completions/input_tokens")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            using HttpResponseMessage response = await AwaitRenderedCountAsync(
                _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), ct,
                static late => late.Dispose()).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            int maximum = (int)Math.Min(MaximumRenderedTokenResponseBytes, _http.MaxResponseContentBufferSize);
            if (!TryReadWholeCountHeader(response, maximum, out long? declaredLength)) return null;

            // Do not ask HttpContent for a string or a stream backed by its full buffered body.
            // Copy directly into a fixed-capacity sink and enforce the cap even without a length.
            using var output = new RenderedCountBuffer(maximum, ct);
            await AwaitRenderedCountAsync(response.Content.CopyToAsync(output, ct), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (declaredLength is long length && output.Count != length) return null;

            // Let HttpContent apply the same charset/BOM rules, only to bytes already inside the cap.
            using var bounded = new ByteArrayContent(output.Buffer, 0, output.Count);
            bounded.Headers.ContentType = response.Content.Headers.ContentType;
            string json = await bounded.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (!IsSuccessfulCountShape(document.RootElement)
                || !ResponseModelAgrees(document.RootElement, requestedModel)
                || HasCaseAlias(document.RootElement, "input_tokens")
                || !document.RootElement.TryGetProperty("input_tokens", out JsonElement tokens)
                || tokens.ValueKind != JsonValueKind.Number
                || !tokens.TryGetInt32(out int count)
                || count <= 0)
                return null;
            ct.ThrowIfCancellationRequested();
            return count;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<T> AwaitRenderedCountAsync<T>(Task<T> operation, CancellationToken ct, Action<T> disposeLate)
    {
        try { return await operation.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = operation.ContinueWith(task =>
            {
                if (task.Status == TaskStatus.RanToCompletion)
                {
                    try { disposeLate(task.Result); } catch { }
                }
                else _ = task.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task AwaitRenderedCountAsync(Task operation, CancellationToken ct)
    {
        try { await operation.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // An uncooperative transport can finish after STOP/deadline; never return its count.
            _ = operation.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private sealed class RenderedCountBuffer(int maximum, CancellationToken ct) : Stream
    {
        internal byte[] Buffer { get; } = new byte[maximum];
        internal int Count { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Count;
        public override long Position { get => Count; set => throw new NotSupportedException(); }

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            ct.ThrowIfCancellationRequested();
            if (bytes.Length > Buffer.Length - Count)
                throw new InvalidDataException("The rendered token response exceeds its limit.");
            bytes.CopyTo(Buffer.AsSpan(Count));
            Count += bytes.Length;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
    }

    internal static string SerializeRenderedPrompt(JsonObject providerPayload) =>
        SerializeRenderedPrompt(providerPayload, out _);

    private static string SerializeRenderedPrompt(JsonObject providerPayload, out string? requestedModel)
    {
        var body = (JsonObject)providerPayload.DeepClone();
        requestedModel = body["model"] is JsonValue value && value.TryGetValue(out string? model)
            && !string.IsNullOrWhiteSpace(model) ? model : null;
        body.Remove("stream");
        body.Remove("cache_prompt");
        body.Remove("n_cache_reuse");
        return body.ToJsonString();
    }

    internal static string ResolveRuntimeTokenizerIdentity(
        string providerEndpoint, string model, string? explicitModelPath = null)
    {
        string endpoint = (providerEndpoint ?? string.Empty).Trim().TrimEnd('/');
        string alias = (model ?? string.Empty).Trim();
        if (!string.Equals(endpoint, LocalRuntimeService.CurrentManagedProviderEndpoint, StringComparison.OrdinalIgnoreCase))
            return "provider-model:" + alias + "|backend=unresolved";

        try
        {
            string? modelPath = SelectTokenizerModelPath(alias, explicitModelPath, HotModelPoolCatalog.ReadTokenizerRoutes,
                () => ReadTrimmed(LocalAiPaths.ActiveModelPathFile), File.Exists);
            string backendIdentity = ResolveManagedBackendIdentity();
            if (modelPath is null)
                return "managed-alias:" + alias + "|model=unresolved|" + backendIdentity;

            var file = new FileInfo(modelPath);
            ManagedModelRevisionStore revisions = new();
            ManagedModelRevisionRecord? revision = revisions.FindByFileName(file.Name);
            bool trustedRevision = revisions.CanReuseLocalHash(revision, file);
            return BuildManagedTokenizerIdentity(alias, file, backendIdentity,
                trustedRevision ? revision : null);
        }
        catch
        {
            return "managed-alias:" + alias + "|identity=unresolved";
        }
    }

    // A missing explicitly selected file or a mismatching pool alias is not
    // permission to bind a different tokenizer to the same process identity.
    // Unknown paths still permit non-shared per-call measurements.
    internal static string? SelectTokenizerModelPath(string alias, string? explicitModelPath,
        Func<IReadOnlyList<HotModelPoolCatalog.Entry>?> readPool, Func<string> readActive, Func<string, bool> exists)
    {
        bool explicitReview = !string.IsNullOrWhiteSpace(explicitModelPath);
        if (explicitReview && !exists(explicitModelPath!)) return null;

        IReadOnlyList<HotModelPoolCatalog.Entry>? pool = readPool();
        if (pool is null) return null;
        if (pool.Count == 0)
        {
            string path = explicitReview ? explicitModelPath! : readActive();
            return !string.IsNullOrWhiteSpace(path) && exists(path) ? path : null;
        }
        // Use one pool snapshot for alias, default and conflict checks. A row
        // does not attest live residency, but it does rule out fallback to the
        // unrelated single-model marker while the router is known.
        if (pool.Any(row => row is null || string.IsNullOrWhiteSpace(row.Alias)
                || string.IsNullOrWhiteSpace(row.ModelPath))) return null;
        HotModelPoolCatalog.Entry[] matches = pool.Where(row =>
            string.Equals(row.Alias, alias, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1) return null;
        HotModelPoolCatalog.Entry? selected = matches.SingleOrDefault();
        if (selected is null && (alias.Length == 0 || string.Equals(alias, "local-default", StringComparison.OrdinalIgnoreCase)))
        {
            HotModelPoolCatalog.Entry[] pinned = pool.Where(row => row.ManualPinned).Take(2).ToArray();
            if (pinned.Length > 1) return null;
            selected = pinned.SingleOrDefault() ?? pool[0];
            if (pool.Count(row => string.Equals(row.Alias, selected.Alias, StringComparison.OrdinalIgnoreCase)) != 1)
                return null;
        }
        if (selected is null || !exists(selected.ModelPath)) return null;
        if (explicitReview && !string.Equals(Path.GetFullPath(explicitModelPath!), Path.GetFullPath(selected.ModelPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return null;
        return selected.ModelPath;
    }

    /// <summary>
    /// Builds the tokenizer-cache generation key without hashing a multi-GB model on the chat path.
    /// PaRuX-managed downloads already record their verified local SHA-256, so that exact byte
    /// identity is preferred when size+mtime prove the cached SHA still belongs to the active file.
    /// USER_MANAGED/unreconciled files fall back to path+generation metadata; backend build remains
    /// part of both identities because runtime/template revisions can change tokenization semantics.
    /// </summary>
    internal static string BuildManagedTokenizerIdentity(
        string alias,
        FileInfo file,
        string backendIdentity,
        ManagedModelRevisionRecord? trustedRevision)
    {
        ArgumentNullException.ThrowIfNull(file);
        string full = file.FullName;
        if (OperatingSystem.IsWindows()) full = full.ToLowerInvariant();
        string common = string.Join('|',
            "managed",
            "alias=" + (alias ?? string.Empty).Trim(),
            "path=" + full,
            "length=" + file.Length,
            "written=" + file.LastWriteTimeUtc.Ticks);

        if (trustedRevision != null
            && trustedRevision.LocalSha256.Length == 64
            && trustedRevision.LocalSha256.All(Uri.IsHexDigit))
        {
            return common
                + "|revision=" + (trustedRevision.RepoRevision ?? "local").Trim()
                + "|sha256=" + trustedRevision.LocalSha256.ToLowerInvariant()
                + "|" + backendIdentity;
        }

        return common
            + "|created=" + file.CreationTimeUtc.Ticks
            + "|" + backendIdentity;
    }

    private static string ResolveManagedBackendIdentity()
    {
        string pidText = ReadTrimmed(LocalAiPaths.TextPidFile);
        if (!int.TryParse(pidText, out int pid) || pid <= 0) return "backend=unresolved";
        try
        {
            using Process process = Process.GetProcessById(pid);
            string? executable = process.MainModule?.FileName;
            string? backend = string.IsNullOrWhiteSpace(executable) ? null
                : IsInside(executable, LocalAiPaths.RuntimeCudaPath) ? "text-cuda"
                : IsInside(executable, LocalAiPaths.RuntimeVulkanPath) ? "text-vulkan"
                : null;
            if (backend == null) return "backend=unknown";
            string tag = LocalAiPaths.GetActiveRuntimeBuildTag(backend)
                ?? LocalAiPaths.DefaultRuntimeBuildTag(backend);
            return "backend=" + backend + ";build=" + tag
                + ";pid=" + pid + ";start=" + process.StartTime.ToUniversalTime().Ticks;
        }
        catch { return "backend=unresolved"; }
    }

    private static bool IsInside(string path, string directory)
    {
        try
        {
            string root = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string ReadTrimmed(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim();
        }
        catch { return string.Empty; }
    }

    private async Task<int> TokenizeAsync(string endpoint, string? managedModel, string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_http.Timeout != Timeout.InfiniteTimeSpan) budget.CancelAfter(_http.Timeout);
        CancellationToken ct = budget.Token;
        try
        {
            // The preparation can leave at its deadline, but a transport that
            // ignores cancellation must still occupy its slot until it exits.
            return await AwaitRenderedCountAsync(
                TokenizeWithinSlotAsync(endpoint, managedModel, text, ct), ct,
                static _ => { }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }
    }

    private async Task<int> TokenizeWithinSlotAsync(string endpoint, string? managedModel, string text, CancellationToken ct)
    {
        await TextProbeSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint + "/tokenize")
            {
                Content = managedModel is null
                    ? JsonContent.Create(new { content = text, with_pieces = false })
                    : JsonContent.Create(new { content = text, with_pieces = false, model = managedModel })
            };
            using HttpResponseMessage response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            int maximum = (int)Math.Min(MaximumTextTokenResponseBytes, _http.MaxResponseContentBufferSize);
            if (!TryReadWholeCountHeader(response, maximum, out long? declaredLength)) return 0;
            using var output = new BoundedTextTokenBuffer(maximum, ct);
            await response.Content.CopyToAsync(output, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (declaredLength is long length && output.Length != length) return 0;
            using var bounded = new ByteArrayContent(output.GetBuffer(), 0, (int)output.Length);
            bounded.Headers.ContentType = response.Content.Headers.ContentType;
            using JsonDocument document = JsonDocument.Parse(await bounded.ReadAsStringAsync(ct).ConfigureAwait(false),
                new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            int count = ParseTokenCount(document.RootElement);
            ct.ThrowIfCancellationRequested();
            return count > 0 && ResponseModelAgrees(document.RootElement, managedModel) ? count : 0;
        }
        finally
        {
            TextProbeSlots.Release();
        }
    }

    private sealed class BoundedTextTokenBuffer(int maximum, CancellationToken ct) : MemoryStream
    {
        private void RequireCapacity(int incoming)
        {
            ct.ThrowIfCancellationRequested();
            if (incoming > maximum - Length)
                throw new InvalidDataException("The text token response exceeds its limit.");
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            RequireCapacity(buffer.Length);
            base.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            RequireCapacity(count);
            base.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }
    }

    internal static bool TryReadWholeCountHeader(HttpResponseMessage response, int maximum, out long? length)
    {
        length = null;
        if (response.StatusCode != HttpStatusCode.OK || response.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.NonValidated.Contains("Content-Range"))
            return false;
        if (response.Content.Headers.NonValidated.TryGetValues("Content-Length", out var rawLengths))
        {
            if (rawLengths.Count != 1
                || !long.TryParse(rawLengths.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long declared))
                return false;
            length = declared;
        }
        else
        {
            // Known-length in-memory content can compute its size even without
            // a wire header. Chunked/unadvertised bodies remain supported.
            length = response.Content.Headers.ContentLength;
        }
        return length is null || length >= 0 && length <= maximum;
    }

    // An HTTP success status is only transport evidence. A contradictory
    // application error cannot certify a tokenizer count for the prompt.
    internal static bool IsSuccessfulCountShape(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && !HasCaseAlias(root, "error")
        && (!root.TryGetProperty("error", out JsonElement error) || error.ValueKind == JsonValueKind.Null);

    // Literal duplicates are rejected by the JSON reader. A differently cased
    // spelling of a consumed evidence field is also ambiguous; do not use
    // the canonical value while quietly ignoring its conflicting counterpart.
    private static bool HasCaseAlias(JsonElement root, string canonical)
    {
        foreach (JsonProperty property in root.EnumerateObject())
            if (string.Equals(property.Name, canonical, StringComparison.OrdinalIgnoreCase)
                && !property.NameEquals(canonical)) return true;
        return false;
    }

    // A legacy tokenizer may omit its alias, but an explicit contradictory model
    // must not certify this request or be saved under the requested model's cache key.
    private static bool ResponseModelAgrees(JsonElement root, string? requestedModel) =>
        requestedModel is null || !HasCaseAlias(root, "model")
        && (!root.TryGetProperty("model", out JsonElement actual)
            || actual.ValueKind == JsonValueKind.Null
            || actual.ValueKind == JsonValueKind.String
                && string.Equals(actual.GetString(), requestedModel, StringComparison.Ordinal));

    internal static int ParseTokenCount(JsonElement root)
    {
        if (!IsSuccessfulCountShape(root) || HasCaseAlias(root, "tokens")
            || !root.TryGetProperty("tokens", out JsonElement tokens)
            || tokens.ValueKind != JsonValueKind.Array)
            return 0;

        foreach (JsonElement item in tokens.EnumerateArray())
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int id) || id < 0)
                return 0;

        return tokens.GetArrayLength();
    }

    private void Remember(string key, int tokens)
    {
        if (!_cache.TryAdd(key, tokens)) return;
        _order.Enqueue(key);
        while (_order.Count > MaximumCachedCounts && _order.TryDequeue(out string? oldest))
            _cache.TryRemove(oldest, out _);
    }

    private static string Key(string scope, string text) => scope + Separator + text;
}

internal interface IRuntimeTokenCountCache
{
    bool ContainsKey(string key);
    bool TryGetValue(string key, out int value);
    bool TryAdd(string key, int value);
    bool TryRemove(string key, out int value);
    void Clear();
}

internal sealed class ConcurrentRuntimeTokenCountCache : IRuntimeTokenCountCache
{
    private readonly ConcurrentDictionary<string, int> _entries = new(StringComparer.Ordinal);

    public bool ContainsKey(string key) => _entries.ContainsKey(key);
    public bool TryGetValue(string key, out int value) => _entries.TryGetValue(key, out value);
    public bool TryAdd(string key, int value) => _entries.TryAdd(key, value);
    public bool TryRemove(string key, out int value) => _entries.TryRemove(key, out value);
    public void Clear() => _entries.Clear();
}
