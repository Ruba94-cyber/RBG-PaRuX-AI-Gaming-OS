using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Server;

namespace PaRuX.Services;

internal sealed record WorkflowQueueIdentity(Uri Endpoint, string OwnerToken, int ProcessId,
    long ProcessStartUtcTicks, long BootstrapUtcTicks, string ImagePath, string BootstrapPath)
{
    public override string ToString() => "Private Core identity";
}

internal sealed class WorkflowQueueAttempt(string workflowId, string input, int stepCount)
{
    public string WorkflowId { get; } = workflowId;
    public string Input { get; } = input;
    public int StepCount { get; } = stepCount;
    public string Nonce { get; } = Guid.NewGuid().ToString("N");
}

internal sealed class WorkflowQueueSession(
    WorkflowQueueIdentity original,
    Func<WorkflowQueueIdentity?> readIdentity,
    Func<WorkflowQueueIdentity, WorkflowQueueAttempt, bool, CancellationToken, Task<WorkflowQueueSession.Receipt?>> send)
{
    internal sealed record Receipt(string? Nonce, string? WorkflowId, List<string>? CreatedTaskIds);
    private sealed record QueueRequest(string Nonce, string Input);
    private WorkflowQueueAttempt? _submitted;
    private readonly object _gate = new();

    internal async Task<bool> SendAsync(WorkflowQueueAttempt attempt, bool check, CancellationToken ct)
    {
        // Even a refused or ambiguous first submission permanently consumes the only mutation
        // offered by this review. A check can address only that exact frozen request.
        lock (_gate)
        {
            if (check)
            {
                if (!ReferenceEquals(attempt, _submitted)) return false;
            }
            else
            {
                if (_submitted is not null) return false;
                _submitted = attempt;
            }
        }

        try
        {
            if (ct.IsCancellationRequested || original != readIdentity()) return false;
            Receipt? receipt = await send(original, attempt, check, ct).ConfigureAwait(false);
            return !ct.IsCancellationRequested && original == readIdentity() &&
                receipt?.Nonce == attempt.Nonce && receipt.WorkflowId == attempt.WorkflowId &&
                receipt.CreatedTaskIds is { Count: > 0 and <= 64 } ids && ids.Count == attempt.StepCount &&
                ids.All(id => Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty && id == value.ToString("N")) &&
                ids.Distinct(StringComparer.Ordinal).Count() == ids.Count;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or System.IO.IOException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return false; // No request/credential/exception detail is displayed or logged here.
        }
    }

    internal static async Task<Receipt?> SendAttestedAsync(WorkflowQueueIdentity identity,
        WorkflowQueueAttempt attempt, bool check, CancellationToken ct)
    {
        if (!Guid.TryParseExact(attempt.WorkflowId, "N", out var workflow) || workflow == Guid.Empty
            || attempt.WorkflowId != workflow.ToString("N") || attempt.Input.Length > 64000)
            return null;

        // JsonContent otherwise can silently replace an unmatched surrogate, so it
        // would no longer submit the exact reviewed input.
        try { _ = new System.Text.UTF8Encoding(false, true).GetByteCount(attempt.Input); }
        catch (System.Text.EncoderFallbackException) { return null; }

        var peer = new ExpectedPeerIdentity(identity.ProcessId, identity.ProcessStartUtcTicks, identity.ImagePath);
        using var http = new HttpClient(AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == identity.Endpoint.Port ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false))
        {
            Timeout = TimeSpan.FromSeconds(25),
            MaxResponseContentBufferSize = 8192
        };
        // One operation per fresh attested handler; do not use the legacy workflow endpoint,
        // share a connection pool, send through a proxy, or follow redirects.
        string route = check ? "/queue-receipt" : "/recoverable-run";
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(identity.Endpoint, "/api/v1/workflows/" + attempt.WorkflowId + route))
        {
            Content = JsonContent.Create(new QueueRequest(attempt.Nonce, attempt.Input))
        };
        request.Headers.Add("X-PaRuX-Token", identity.OwnerToken);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<Receipt>(cancellationToken: ct).ConfigureAwait(false)
            : null;
    }
}
