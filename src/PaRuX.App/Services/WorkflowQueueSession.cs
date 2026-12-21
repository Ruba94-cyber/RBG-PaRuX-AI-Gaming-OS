using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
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

/// <summary>One explicitly reviewed legacy /run body. No nonce, recovery request,
/// fallback or second submission is available from this approval.</summary>
internal sealed class WorkflowLegacyQueueReview
{
    private readonly WorkflowQueueIdentity _reviewedCore;
    private int _consumed;

    private WorkflowLegacyQueueReview(WorkflowQueueIdentity reviewedCore, string workflowId, string input, int stepCount)
    {
        _reviewedCore = reviewedCore;
        WorkflowId = workflowId;
        Input = input;
        StepCount = stepCount;
    }

    internal string WorkflowId { get; }
    internal string Input { get; }
    private int StepCount { get; }

    internal static WorkflowLegacyQueueReview? Capture(
        WorkflowQueueIdentity reviewedCore, string workflowId, string input, int stepCount)
    {
        if (!Guid.TryParseExact(workflowId, "N", out Guid id) || id == Guid.Empty || workflowId != id.ToString("N")
            || stepCount is < 1 or > WorkflowStepEditor.MaximumSteps || input.Length > 64000)
            return null;
        try { _ = new System.Text.UTF8Encoding(false, true).GetByteCount(input); }
        catch (System.Text.EncoderFallbackException) { return null; }
        return new(reviewedCore, workflowId, input, stepCount);
    }

    internal async Task<bool> ConfirmOnceAsync(Func<WorkflowQueueIdentity?> readIdentity,
        Func<WorkflowQueueIdentity, WorkflowLegacyQueueReview, CancellationToken, Task<WorkflowRunResult?>> send,
        CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0) return false;
        try
        {
            if (ct.IsCancellationRequested || readIdentity() != _reviewedCore) return false;
            WorkflowRunResult? receipt = await send(_reviewedCore, this, ct).ConfigureAwait(false);
            return !ct.IsCancellationRequested && readIdentity() == _reviewedCore
                && WorkflowStepEditor.ConfirmsLegacyQueue(WorkflowId, StepCount, receipt);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or System.IO.IOException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}

internal sealed class WorkflowQueueSession(
    WorkflowQueueIdentity original,
    Func<WorkflowQueueIdentity?> readIdentity,
    Func<WorkflowQueueIdentity, WorkflowQueueAttempt, bool, CancellationToken, Task<WorkflowQueueSession.Receipt?>> send,
    Func<WorkflowQueueIdentity, string, CancellationToken, Task<WorkflowQueueSession.StepStatus?>>? readStep = null,
    Func<WorkflowQueueIdentity, WorkflowQueueAttempt, CancellationToken, Task<WorkflowQueuedCancellationReceipt?>>? cancelQueued = null)
{
    internal sealed record Receipt(string? Nonce, string? WorkflowId, List<string>? CreatedTaskIds)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal bool CanCancelQueued { get; init; }
    }
    internal sealed record StepStatus(string? Id, string? Status);
    private sealed record QueueRequest(string Nonce, string Input);
    private WorkflowQueueAttempt? _submitted;
    private string[]? _confirmedTaskIds;
    private bool _queueOperationInFlight;
    private bool _checkingStep;
    private bool _canCancelQueued;
    private bool _cancelQueuedSubmitted;
    private bool _cancelQueuedInFlight;
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false
    };

    // A new recoverable approval belongs to the Core that supplied the
    // displayed immutable workflow, not whichever Core is now listening.
    // Reopening a retained approval deliberately does not call this factory.
    internal static WorkflowQueueSession? CaptureReviewed(WorkflowQueueIdentity reviewed,
        Func<WorkflowQueueIdentity?> readIdentity,
        Func<WorkflowQueueIdentity, WorkflowQueueAttempt, bool, CancellationToken, Task<Receipt?>> send)
    {
        if (readIdentity() != reviewed) return null;
        return new(reviewed, readIdentity, send);
    }

    internal async Task<bool> SendAsync(WorkflowQueueAttempt attempt, bool check, CancellationToken ct)
    {
        // Even a refused or ambiguous first submission permanently consumes the only mutation
        // offered by this review. A check can address only that exact frozen request.
        lock (_gate)
        {
            // Do not race recovery against the original submission or another
            // explicit check. A refused overlap neither sends nor consumes a check.
            if (_queueOperationInFlight) return false;
            if (check)
            {
                if (!ReferenceEquals(attempt, _submitted) || _confirmedTaskIds is not null) return false;
            }
            else
            {
                if (_submitted is not null) return false;
                _submitted = attempt;
            }
            _queueOperationInFlight = true;
        }

        try
        {
            if (ct.IsCancellationRequested || original != readIdentity()) return false;
            Receipt? receipt = await send(original, attempt, check, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || original != readIdentity() || receipt?.Nonce != attempt.Nonce
                || receipt.WorkflowId != attempt.WorkflowId || receipt.CreatedTaskIds is not { Count: > 0 and <= 64 } ids)
                return false;
            // Freeze the transport's ordered IDs once; the first valid receipt is immutable.
            string[] copied = ids.ToArray();
            if (copied.Length != attempt.StepCount || !copied.All(IsCanonicalTaskId)
                || copied.Distinct(StringComparer.Ordinal).Count() != copied.Length)
                return false;
            lock (_gate)
            {
                if (_confirmedTaskIds is not null || ct.IsCancellationRequested) return false;
                _confirmedTaskIds = copied;
                _canCancelQueued = receipt.CanCancelQueued;
                return true;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or System.IO.IOException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return false; // No request/credential/exception detail is displayed or logged here.
        }
        finally
        {
            lock (_gate) _queueOperationInFlight = false;
        }
    }

    // A prior confirmed receipt is historical. Subsequent status reads still
    // require the exact original Core and attempt.
    internal bool HasConfirmedReceipt(WorkflowQueueAttempt attempt)
    {
        lock (_gate) return ReferenceEquals(attempt, _submitted) && _confirmedTaskIds is not null;
    }

    internal bool CanCancelQueued(WorkflowQueueAttempt attempt)
    {
        if (original != readIdentity()) return false;
        lock (_gate) return OwnsCancellation(attempt);
    }

    private bool OwnsCancellation(WorkflowQueueAttempt attempt) => ReferenceEquals(attempt, _submitted)
        && _confirmedTaskIds is not null && _canCancelQueued && !_cancelQueuedSubmitted;

    internal async Task<WorkflowQueuedCancellationReceipt?> CancelQueuedOnceAsync(WorkflowQueueAttempt attempt, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || original != readIdentity()) return null;
        lock (_gate)
        {
            if (_checkingStep || _queueOperationInFlight || !OwnsCancellation(attempt)) return null;
            _cancelQueuedSubmitted = _cancelQueuedInFlight = true;
        }

        try
        {
            if (ct.IsCancellationRequested || original != readIdentity()) return null;
            var receipt = await (cancelQueued ?? CancelQueuedAttestedAsync)(original, attempt, ct).ConfigureAwait(false);
            return !ct.IsCancellationRequested && original == readIdentity()
                && receipt?.IsExact(attempt.Nonce, attempt.WorkflowId, attempt.StepCount) == true ? receipt : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.IO.IOException
            or JsonException or InvalidOperationException or LocalAiException or System.Text.EncoderFallbackException)
        {
            return null;
        }
        finally { lock (_gate) _cancelQueuedInFlight = false; }
    }

    private static async Task<WorkflowQueuedCancellationReceipt?> CancelQueuedAttestedAsync(WorkflowQueueIdentity identity,
        WorkflowQueueAttempt attempt, CancellationToken ct)
    {
        using HttpClient client = Attest(identity, WorkflowQueuedCancellation.MaximumResponseBytes);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(client.Timeout);
        return await CancelQueuedFromAttestedTransportAsync(client, identity, attempt, deadline.Token).ConfigureAwait(false);
    }

    internal static async Task<WorkflowQueuedCancellationReceipt?> CancelQueuedFromAttestedTransportAsync(HttpClient client,
        WorkflowQueueIdentity identity, WorkflowQueueAttempt attempt, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !WorkflowStepStatusProjection.IsCanonicalId(attempt.WorkflowId)) return null;
        byte[] bytes = new System.Text.UTF8Encoding(false, true).GetBytes(WorkflowRunExpansion.NormalizeInput(attempt.Input));
        string digest;
        try { digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
        var body = new WorkflowQueuedCancellationRequest(attempt.Nonce, digest);
        if (!body.IsValid()) return null;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(identity.Endpoint, "/api/v1/workflows/" + attempt.WorkflowId + WorkflowQueuedCancellation.RouteSuffix))
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-PaRuX-Token", identity.OwnerToken);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Headers.CacheControl?.NoStore != true)
            return null;
        return await ReviewedAuditHttpBody.ReadAsync<WorkflowQueuedCancellationReceipt>(response,
            WorkflowQueuedCancellation.MaximumResponseBytes, ct).ConfigureAwait(false);
    }

    internal async Task<string?> CheckStepAsync(WorkflowQueueAttempt attempt, int index, CancellationToken ct)
    {
        string taskId;
        lock (_gate)
        {
            if (_checkingStep || _cancelQueuedInFlight || !ReferenceEquals(attempt, _submitted)
                || _confirmedTaskIds is not { } ids || index < 0 || index >= ids.Length)
                return null;
            taskId = ids[index];
            _checkingStep = true;
        }
        try { return await ReadVerifiedStatusAsync(taskId, ct).ConfigureAwait(false); }
        finally { lock (_gate) _checkingStep = false; }
    }

    /// <summary>Sequential, non-atomic observations of the frozen receipt's tasks. Stop at
    /// the first unavailable result or the aggregate deadline. Never publish observations
    /// from a different Core or a cancelled review; unread ordinals remain unconfirmed.</summary>
    internal async Task<IReadOnlyList<string?>?> CheckRunAsync(WorkflowQueueAttempt attempt,
        CancellationToken ct, TimeSpan? budget = null)
    {
        string[] taskIds;
        lock (_gate)
        {
            if (_checkingStep || _cancelQueuedInFlight || !ReferenceEquals(attempt, _submitted) || _confirmedTaskIds is not { } ids)
                return null;
            taskIds = ids;
            _checkingStep = true;
        }

        try
        {
            if (ct.IsCancellationRequested || original != readIdentity()) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(budget ?? TimeSpan.FromSeconds(12));

            var states = new string?[taskIds.Length];
            for (int index = 0; index < taskIds.Length; index++)
            {
                if (deadline.IsCancellationRequested) break;
                states[index] = await ReadVerifiedStatusAsync(taskIds[index], deadline.Token).ConfigureAwait(false);
                // No retry or additional requests after a failed observation.
                if (states[index] is null) break;
            }
            return ct.IsCancellationRequested || original != readIdentity() ? null : Array.AsReadOnly(states);
        }
        finally { lock (_gate) _checkingStep = false; }
    }

    // Include observed exceptions and the first unconfirmed position, but
    // never treat the remaining unvisited positions as individual failures.
    internal static IReadOnlyList<int> ReviewIssueOrdinals(IReadOnlyList<string?> states)
    {
        var issues = new List<int>();
        for (int index = 0; index < states.Count; index++)
        {
            if (states[index] is null or AgentTaskStatus.Blocked or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled)
                issues.Add(index);
            if (states[index] is null) break;
        }
        return issues.AsReadOnly();
    }

    private async Task<string?> ReadVerifiedStatusAsync(string taskId, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || original != readIdentity()) return null;
            StepStatus? observation = await (readStep ?? ReadStepAttestedAsync)(original, taskId, ct).ConfigureAwait(false);
            return !ct.IsCancellationRequested && original == readIdentity() && observation?.Id == taskId
                && observation.Status is { } status && AgentTaskStatus.All.Contains(status) ? status : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or System.IO.IOException or System.Text.Json.JsonException or InvalidOperationException or LocalAiException)
        {
            return null;
        }
    }

    private static bool IsCanonicalTaskId(string? id) =>
        Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty && id == value.ToString("N");

    private static HttpClient Attest(WorkflowQueueIdentity identity, int bodyLimit)
    {
        var peer = new ExpectedPeerIdentity(identity.ProcessId, identity.ProcessStartUtcTicks, identity.ImagePath);
        return new HttpClient(AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == identity.Endpoint.Port ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false))
        {
            Timeout = TimeSpan.FromSeconds(25),
            MaxResponseContentBufferSize = bodyLimit
        };
    }

    private const int LegacyStepBodyLimit = 256 * 1024;

    private static async Task<StepStatus?> ReadStepAttestedAsync(WorkflowQueueIdentity identity,
        string taskId, CancellationToken ct)
    {
        if (!IsCanonicalTaskId(taskId)) return null;
        using HttpClient http = Attest(identity, LegacyStepBodyLimit);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(http.Timeout);
        return await ReadStepFromAttestedTransportAsync(http, identity, taskId, deadline.Token).ConfigureAwait(false);
    }

    internal static async Task<StepStatus?> ReadStepFromAttestedTransportAsync(HttpClient client,
        WorkflowQueueIdentity identity, string taskId, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !IsCanonicalTaskId(taskId)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(identity.Endpoint, "/api/v1/orchestrator/tasks/" + taskId));
        request.Headers.Add("X-PaRuX-Token", identity.OwnerToken);
        request.Headers.Add(WorkflowStepStatusProjection.HeaderName, WorkflowStepStatusProjection.HeaderValue);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK
            || response.Content.Headers.NonValidated.Contains("Content-Encoding")
            || (response.Content.Headers.ContentType?.CharSet is { } charset
                && !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))
            || (response.Headers.TransferEncoding.Count > 0
                && (response.Headers.TransferEncoding.Count != 1 || response.Headers.TransferEncodingChunked != true
                    || response.Content.Headers.NonValidated.Contains("Content-Length"))))
            return null;
        if (response.Headers.TryGetValues(WorkflowStepStatusProjection.HeaderName, out var projected))
        {
            if (!projected.SequenceEqual(new[] { WorkflowStepStatusProjection.HeaderValue }) || response.Headers.CacheControl?.NoStore != true)
                return null;
            var exact = await ReviewedAuditHttpBody.ReadAsync<WorkflowStepStatusProjection>(response,
                WorkflowStepStatusProjection.MaximumResponseBytes, ct).ConfigureAwait(false);
            return exact.IsDisplayable(taskId) ? new(exact.Id, exact.Status) : null;
        }

        // Legacy Core ignores the request header. This is the SAME response,
        // not a follow-up GET or fallback to a different process/endpoint.
        var legacy = await ReviewedAuditHttpBody.ReadAsync<StepStatus>(response, LegacyStepBodyLimit, ct).ConfigureAwait(false);
        return legacy.Id == taskId && legacy.Status is { } status && AgentTaskStatus.All.Contains(status) ? legacy : null;
    }

    internal static async Task<WorkflowRunResult?> SendAttestedLegacyAsync(
        WorkflowQueueIdentity identity, WorkflowLegacyQueueReview review, CancellationToken ct)
    {
        using HttpClient http = Attest(identity, 8192);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(identity.Endpoint, "/api/v1/workflows/" + review.WorkflowId + "/run"))
        {
            Content = JsonContent.Create(new RunWorkflowRequest { Input = review.Input })
        };
        request.Headers.Add("X-PaRuX-Token", identity.OwnerToken);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<WorkflowRunResult>(WireJson, ct).ConfigureAwait(false)
            : null;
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

        using HttpClient http = Attest(identity, 8192);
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
        return await ReadQueueReceiptResponseAsync(response, ct).ConfigureAwait(false);
    }

    internal static async Task<Receipt?> ReadQueueReceiptResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode) return null;
        var receipt = await response.Content.ReadFromJsonAsync<Receipt>(WireJson, ct).ConfigureAwait(false);
        if (receipt is null) return null;
        bool canCancel = response.Headers.TryGetValues(WorkflowQueuedCancellation.CapabilityHeader, out var values)
            && values.SequenceEqual(new[] { WorkflowQueuedCancellation.CapabilityValue });
        return receipt with { CanCancelQueued = canCancel };
    }
}
