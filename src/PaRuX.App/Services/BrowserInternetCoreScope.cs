using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>A point-in-time application policy read, not browser OS confinement.</summary>
internal sealed class BrowserInternetCoreScope(WorkflowQueueIdentity peer, bool enabled)
{
    internal const string Route = "/api/v1/internet";
    internal const int MaximumResponseBytes = 512;
    internal const string UnavailableMessage = "The developer browser could not confirm the same running Core's Internet policy.";
    internal static readonly TimeSpan ResponseLimit = TimeSpan.FromSeconds(2);

    internal WorkflowQueueIdentity Peer { get; } = peer;
    internal bool Enabled { get; } = enabled;

    internal static async Task<BrowserInternetCoreScope> CaptureAsync(
        Func<WorkflowQueueIdentity?> current,
        Func<WorkflowQueueIdentity, CancellationToken, Task<bool>> send,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var peer = current() ?? throw Unavailable();
        return new(peer, await ReadAsync(peer, current, send, ct).ConfigureAwait(false));
    }

    internal static async Task<bool> ReadAsync(WorkflowQueueIdentity peer,
        Func<WorkflowQueueIdentity?> current,
        Func<WorkflowQueueIdentity, CancellationToken, Task<bool>> send,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (current() != peer) throw Unavailable();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ResponseLimit);

        // A late or cancelled read cannot become a result on a successor Core.
        bool? result;
        try { result = await ReadExactAsync().WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unavailable(); }
        ct.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested || current() != peer || !result.HasValue)
            throw Unavailable();
        return result.Value;

        async Task<bool?> ReadExactAsync()
        {
            try { return await send(peer, timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }
    }

    internal static async Task<bool> ReadResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.NonValidated.Contains("Content-Encoding"))
            throw Unavailable();
        JsonElement value;
        try
        {
            value = await ReviewedAuditHttpBody.ReadAsync<JsonElement>(response, MaximumResponseBytes, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw Unavailable(); }
        if (value.ValueKind != JsonValueKind.Object) throw Unavailable();
        var fields = value.EnumerateObject();
        if (!fields.MoveNext() || !fields.Current.NameEquals("enabled")
            || fields.Current.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Unavailable();
        bool enabled = fields.Current.Value.GetBoolean();
        return !fields.MoveNext() ? enabled : throw Unavailable();
    }

    // Called after the existing address/loopback policy has admitted the candidate.
    // In-memory about/data resources never inherit or require network authority.
    internal static bool NeedsOnlineNetworkAuthority(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" or "ws" or "wss";

    internal static LocalAiException Unavailable() => new(UnavailableMessage);
}

/// <summary>One already-attested Core pool, never retargeted to a new peer.</summary>
internal sealed class BrowserInternetCoreTransport(
    Func<WorkflowQueueIdentity?> current,
    Func<WorkflowQueueIdentity, HttpClient> create) : IDisposable
{
    private readonly object _gate = new();
    private WorkflowQueueIdentity? _peer;
    private HttpClient? _client;
    private bool _disposed;

    internal async Task<bool> SendAsync(WorkflowQueueIdentity peer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        HttpClient client;
        HttpClient? retire = null;
        lock (_gate)
        {
            if (_disposed) throw BrowserInternetCoreScope.Unavailable();
            if (_client is not null && _peer == peer)
                client = _client;
            else
            {
                // A late acquisition cannot dispose an already adopted successor.
                if (current() != peer) throw BrowserInternetCoreScope.Unavailable();
                client = create(peer);
                retire = _client;
                _client = client;
                _peer = peer;
            }
        }
        retire?.Dispose();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(peer.Endpoint, BrowserInternetCoreScope.Route));
        request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        return await BrowserInternetCoreScope.ReadResponseAsync(response, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        HttpClient? retire;
        lock (_gate)
        {
            _disposed = true;
            retire = _client;
            _client = null;
            _peer = null;
        }
        retire?.Dispose();
    }
}
