using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One already accepted video job, held only for the initiating Create visit.</summary>
internal sealed class CreateVideoJobReview
{
    internal sealed record StatusResponse(string? Id, string? Type, string? Status, string? MobileContentAvailability = null);
    internal enum StopResult { NotSent, Unconfirmed, Requested }
    private const int CheckingStop = 1;
    private const int StopMayHaveDispatched = 2;
    private int _stopState;
    private int _resultSaveStarted;
    internal bool ResultSaveUnavailable => Volatile.Read(ref _resultSaveStarted) != 0;
    internal void RetireResultSave() => Interlocked.Exchange(ref _resultSaveStarted, 1);
    internal bool TryClaimResultSave() => Interlocked.CompareExchange(ref _resultSaveStarted, 1, 0) == 0;
    internal bool StopAttempted => Volatile.Read(ref _stopState) == StopMayHaveDispatched;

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
        => (await ReadStatusAsync(ownsVisit, readIdentity, get, ct))?.Status;

    internal async Task<StatusResponse?> ReadStatusAsync(Func<bool> ownsVisit, Func<WorkflowQueueIdentity?> readIdentity,
        Func<WorkflowQueueIdentity, string, CancellationToken, Task<StatusResponse?>> get, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !ownsVisit() || readIdentity() != Core) return null;
        // The ownership callback may read the initiating UI visit.
        StatusResponse? receipt = await get(Core, Id, ct);
        if (ct.IsCancellationRequested || !ownsVisit() || readIdentity() != Core
            || receipt is not { Type: "video" } || receipt.Id != Id) return null;
        return receipt.Status is "queued" or "running" or "cancelling" or "completed" or "failed" or "cancelled"
            ? receipt : null;
    }
    internal async Task<StopResult> StopAsync(Func<bool> ownsVisit, Func<WorkflowQueueIdentity?> readIdentity,
        Func<WorkflowQueueIdentity, string, CancellationToken, Task<StatusResponse?>> get,
        Func<WorkflowQueueIdentity, string, CancellationToken, Task<bool>> stop, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !ownsVisit() || readIdentity() != Core
            || Interlocked.CompareExchange(ref _stopState, CheckingStop, 0) != 0) return StopResult.NotSent;

        try
        {
            string? status = await ReadAsync(ownsVisit, readIdentity, get, ct);
            if (!IsStoppable(status) || ct.IsCancellationRequested || !ownsVisit() || readIdentity() != Core)
                return StopResult.NotSent;

            // A read-only preflight cannot have stopped this job. Once the
            // reviewed transport is invoked, even a lost reply spends Stop.
            Volatile.Write(ref _stopState, StopMayHaveDispatched);
            bool accepted = await stop(Core, Id, ct);
            return accepted && !ct.IsCancellationRequested && ownsVisit() && readIdentity() == Core
                ? StopResult.Requested : StopResult.Unconfirmed;
        }
        finally
        {
            Interlocked.CompareExchange(ref _stopState, 0, CheckingStop);
        }
    }
}
