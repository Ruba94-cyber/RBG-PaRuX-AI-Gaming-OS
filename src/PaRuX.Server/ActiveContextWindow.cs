using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>
/// Reports the physical context window the PaRuX-managed text runtime is actually serving.
/// This class intentionally knows nothing about competitor products. Ollama/LM Studio may be
/// measured by PaRuX benchmark tooling, but their private/status APIs are never consulted here.
/// Managed llama.cpp exposes the authoritative n_ctx at /props; an unwitnessed reply stays unknown.
/// </summary>
public static class ActiveContextWindow
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(3);
    internal const int MaximumPropsBytes = 2 * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CachePublicationGate = new();
    private static object _epoch = new();

    private sealed record CacheEntry(int Tokens, long ObservedAt, object Launch, object Epoch);

    internal static void Invalidate()
    {
        lock (CachePublicationGate)
        {
            Volatile.Write(ref _epoch, new object());
            Cache.Clear();
        }
        ReasoningEffortCompatibility.Invalidate();
    }

    private static object? ReadCurrentManagedLaunch(string endpoint)
    {
        if (!string.Equals(endpoint, LocalRuntimeService.CurrentManagedProviderEndpoint, StringComparison.Ordinal)) return null;
        TextLaunchBinding? recorded = LocalAiProcessManager.ReadTextLaunchBinding();
        int port = new Uri(endpoint).Port;
        return recorded is not null && recorded.OwnsContextProbeCredential(port)
            && ManagedListenerOwnership.IsStrictlyOwnedBy(port, recorded.Identity.ProcessId)
            && recorded.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding)
            && string.Equals(endpoint, LocalRuntimeService.CurrentManagedProviderEndpoint, StringComparison.Ordinal)
            ? recorded : null;
    }

    internal static Task<int> GetManagedAsync(string providerEndpoint, CancellationToken ct) =>
        GetObservedAsync(providerEndpoint, ct, ReadCurrentManagedLaunch, ReadOwnedPropsAsync);

    // Explicit transport seam for functional tests; the product uses GetManagedAsync
    // so a cache miss never borrows a connection from another runtime observation.
    public static Task<int> GetAsync(HttpClient http, string providerEndpoint, CancellationToken ct) =>
        GetAsync(http, providerEndpoint, ct, ReadCurrentManagedLaunch);

    internal static Task<int> GetAsync(HttpClient http, string providerEndpoint, CancellationToken ct,
        Func<string, object?> readVerifiedLaunch) =>
        GetObservedAsync(providerEndpoint, ct, readVerifiedLaunch, (observed, endpoint, token) =>
            ReadPaRuXManagedAsync(http, endpoint, token, (observed as TextLaunchBinding)?.Descriptor));

    private static async Task<int> GetObservedAsync(string providerEndpoint, CancellationToken ct,
        Func<string, object?> readVerifiedLaunch, Func<object, string, CancellationToken, Task<int>> readProps)
    {
        ct.ThrowIfCancellationRequested();
        string endpoint = Normalize(providerEndpoint);
        if (endpoint.Length == 0) return 0;
        object epoch = Volatile.Read(ref _epoch);
        object? launch = readVerifiedLaunch(endpoint);
        if (launch is null) return 0;

        bool IsCurrent() => ReferenceEquals(epoch, Volatile.Read(ref _epoch))
            && ReferenceEquals(launch, readVerifiedLaunch(endpoint))
            && ReferenceEquals(epoch, Volatile.Read(ref _epoch));

        if (TryGetCached(endpoint, launch, epoch, out int cached))
        {
            ct.ThrowIfCancellationRequested();
            return IsCurrent() ? cached : 0;
        }

        SemaphoreSlim gate = Gates.GetOrAdd(endpoint, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A queued request cannot retarget a replacement model or cross an
            // explicit refresh just because the port stayed the same.
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent()) return 0;
            if (TryGetCached(endpoint, launch, epoch, out cached)) return cached;

            int tokens = await readProps(launch, endpoint, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent()) return 0;

            // Loading, malformed and refused responses can recover immediately
            // on a later read; they are not a 30-second negative cache.
            lock (CachePublicationGate)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(epoch, _epoch)) return 0;
                if (tokens > 0) Cache[endpoint] = new CacheEntry(tokens, Stopwatch.GetTimestamp(), launch, epoch);
                return tokens;
            }
        }
        finally { gate.Release(); }
    }

    private static bool TryGetCached(string endpoint, object launch, object epoch, out int tokens)
    {
        if (Cache.TryGetValue(endpoint, out CacheEntry? entry)
            && ReferenceEquals(entry.Launch, launch) && ReferenceEquals(entry.Epoch, epoch)
            && Stopwatch.GetElapsedTime(entry.ObservedAt) < Ttl)
        {
            tokens = entry.Tokens;
            return true;
        }
        tokens = 0;
        return false;
    }

    private static async Task<int> ReadOwnedPropsAsync(object observed, string endpoint, CancellationToken ct)
    {
        if (observed is not TextLaunchBinding launch) return 0;
        int port = new Uri(endpoint).Port;
        using var http = new HttpClient(AttestedLoopbackHttp.CreateHandler(
            target => target.Address.Equals(IPAddress.Loopback) && target.Port == port
                && ReferenceEquals(launch, LocalAiProcessManager.ReadTextLaunchBinding())
                && launch.OwnsContextProbeCredential(port)
                ? [launch.Identity] : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false,
            connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy))
            { Timeout = Timeout.InfiniteTimeSpan };
        if (!launch.AuthorizeContextProbe(http, port)) return 0;
        return await ReadPaRuXManagedAsync(http, endpoint, ct, launch.Descriptor).ConfigureAwait(false);
    }

    private static async Task<int> ReadPaRuXManagedAsync(HttpClient http, string endpoint, CancellationToken ct,
        TextLaunchDescriptor? descriptor)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ReadDeadline);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "/props");
            using HttpResponseMessage response = await http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!RuntimeTokenCounter.TryReadWholeCountHeader(response, MaximumPropsBytes, out long? declared)
                || !AcceptPropsContentHeaders(response)) return 0;
            await response.Content.LoadIntoBufferAsync(MaximumPropsBytes, deadline.Token).ConfigureAwait(false);
            byte[] body = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            if (body.Length == 0 || body.Length > MaximumPropsBytes || declared is long length && body.Length != length)
                return 0;
            using JsonDocument document = JsonDocument.Parse(body,
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            deadline.Token.ThrowIfCancellationRequested();
            return ParseLlamaProps(document.RootElement, descriptor?.ModelPath, descriptor?.ModelAlias);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return 0; }
    }

    private static bool AcceptPropsContentHeaders(HttpResponseMessage response)
    {
        if (response.Headers.NonValidated.Contains("Content-Length")
            || response.Headers.NonValidated.Contains("Content-Type")
            || response.Headers.NonValidated.Contains("Content-Encoding")) return false;
        var headers = response.Content.Headers;
        if (headers.NonValidated.TryGetValues("Content-Encoding", out var encodings)
            && (encodings.Count != 1 || !string.Equals(encodings.ToString(), "identity", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (!headers.NonValidated.TryGetValues("Content-Type", out var types)) return true;
        if (types.Count != 1 || headers.ContentType is not { } parsed
            || !string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return false;
        var charsets = parsed.Parameters.Where(p => p.Name.Equals("charset", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return charsets.Length == 0 || (charsets is [var charset]
            && string.Equals(charset.Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase));
    }

    internal static int ParseLlamaProps(JsonElement root, string? expectedPath = null, string? expectedAlias = null)
    {
        if (!RuntimeTokenCounter.IsSuccessfulCountShape(root) || HasCaseAlias(root, "default_generation_settings")
            || !ReadFields(root, expectedPath, expectedAlias, out int? flat))
            return 0;
        if (!root.TryGetProperty("default_generation_settings", out JsonElement settings)) return flat ?? 0;
        if (settings.ValueKind != JsonValueKind.Object || !ReadFields(settings, expectedPath, expectedAlias, out int? nested)
            || (flat is not null && nested is not null && flat != nested))
            return 0;
        return nested ?? flat ?? 0;

        static bool ReadFields(JsonElement element, string? path, string? alias, out int? count)
        {
            count = null;
            if (HasCaseAlias(element, "n_ctx") || HasCaseAlias(element, "model_path") || HasCaseAlias(element, "model_alias"))
                return false;
            if (element.TryGetProperty("model_path", out JsonElement observedPath)
                && (observedPath.ValueKind != JsonValueKind.String
                    || !ExactTextModelProof.SameAbsolutePath(path, observedPath.GetString())))
                return false;
            if (element.TryGetProperty("model_alias", out JsonElement observedAlias)
                && (string.IsNullOrWhiteSpace(alias) || observedAlias.ValueKind != JsonValueKind.String
                    || !string.Equals(observedAlias.GetString(), alias, StringComparison.Ordinal)))
                return false;
            if (!element.TryGetProperty("n_ctx", out JsonElement value)) return true;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int tokens) || tokens <= 0) return false;
            count = tokens;
            return true;
        }

        static bool HasCaseAlias(JsonElement element, string canonical)
        {
            int exact = 0;
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!property.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase)) continue;
                if (!property.NameEquals(canonical) || ++exact > 1) return true;
            }
            return false;
        }
    }

    private static string Normalize(string? providerEndpoint)
    {
        if (string.IsNullOrWhiteSpace(providerEndpoint)) return string.Empty;
        return providerEndpoint.Trim().TrimEnd('/');
    }
}
