using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One already accepted video job, held only for the initiating Create visit.</summary>
internal sealed class CreateVideoJobReview
{
    internal sealed record StatusResponse(string? Id, string? Type, string? Status);
    internal enum StopResult { NotSent, Unconfirmed, Requested }
    private int _stopAttempted;
    internal bool StopAttempted => Volatile.Read(ref _stopAttempted) != 0;

    internal static bool IsStoppable(string? status) => status is "queued" or "running";

    private CreateVideoJobReview(WorkflowQueueIdentity core, string id) => (Core, Id) = (core, id);
    internal WorkflowQueueIdentity Core { get; }
    internal string Id { get; }

    internal static CreateVideoJobReview? Capture(ServerBootstrap bootstrap, WorkflowQueueIdentity? before,
        WorkflowQueueIdentity? after, MediaJobStatus accepted) =>
        before is not null && before == after && before.OwnerToken == bootstrap.Token
        && before.ProcessId == bootstrap.ProcessId && before.BootstrapUtcTicks == bootstrap.StartedUtc.Ticks
        && Uri.TryCreate(bootstrap.Endpoint, UriKind.Absolute, out var endpoint) && before.Endpoint == endpoint
        && MediaJobReceiptPolicy.Matches(accepted, accepted.Id, "video") ? new(before, accepted.Id) : null;

    internal async Task<string?> ReadAsync(Func<bool> ownsVisit, Func<WorkflowQueueIdentity?> readIdentity,
        Func<WorkflowQueueIdentity, string, CancellationToken, Task<StatusResponse?>> get, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !ownsVisit() || readIdentity() != Core) return null;
        // The ownership callback may read the initiating UI visit.
        StatusResponse? receipt = await get(Core, Id, ct);
        if (ct.IsCancellationRequested || !ownsVisit() || readIdentity() != Core
            || receipt is not { Type: "video" } || receipt.Id != Id) return null;
        return receipt.Status is "queued" or "running" or "cancelling" or "completed" or "failed" or "cancelled"
            ? receipt.Status : null;
    }
    internal async Task<StopResult> StopAsync(Func<bool> ownsVisit, Func<WorkflowQueueIdentity?> readIdentity,
        Func<WorkflowQueueIdentity, string, CancellationToken, Task<StatusResponse?>> get,
        Func<WorkflowQueueIdentity, string, CancellationToken, Task<bool>> stop, CancellationToken ct)
    {
        // Claim the explicit attempt before rereading. A doubtful response
        // never gives this receipt another cancellation POST.
        if (ct.IsCancellationRequested || !ownsVisit() || readIdentity() != Core
            || Interlocked.CompareExchange(ref _stopAttempted, 1, 0) != 0) return StopResult.NotSent;

        string? status = await ReadAsync(ownsVisit, readIdentity, get, ct);
        if (!IsStoppable(status) || ct.IsCancellationRequested || !ownsVisit() || readIdentity() != Core)
            return StopResult.NotSent;

        bool accepted = await stop(Core, Id, ct);
        return accepted && !ct.IsCancellationRequested && ownsVisit() && readIdentity() == Core
            ? StopResult.Requested : StopResult.Unconfirmed;
    }
}
