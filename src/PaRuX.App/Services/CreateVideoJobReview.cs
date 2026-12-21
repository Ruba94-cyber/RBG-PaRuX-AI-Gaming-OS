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
    private sealed class DestinationAdmission { }
    private static readonly DestinationAdmission OrdinarySave = new();
    private object? _resultSaveState;
    internal bool ResultSaveUnavailable => Volatile.Read(ref _resultSaveState) is not null;
    internal bool ResultSaveSpent => Volatile.Read(ref _resultSaveState) is DestinationAdmission;
    internal void RetireResultSave() => Interlocked.Exchange(ref _resultSaveState, OrdinarySave);
    internal ResultSaveAttempt? TryClaimResultSave()
    {
        var attempt = new ResultSaveAttempt(this);
        return Interlocked.CompareExchange(ref _resultSaveState, attempt, null) is null ? attempt : null;
    }

    internal sealed class ResultSaveAttempt(CreateVideoJobReview owner) : IDisposable
    {
        private readonly DestinationAdmission _destination = new();
        internal bool IsCurrent
        {
            get
            {
                object? state = Volatile.Read(ref owner._resultSaveState);
                return ReferenceEquals(state, this) || ReferenceEquals(state, _destination);
            }
        }

        // After any destination admission, a clean retry is no longer proven,
        // even if opening, quota, handle validation or cleanup later fails.
        internal bool TryEnterDestination() => ReferenceEquals(
            Interlocked.CompareExchange(ref owner._resultSaveState, _destination, this), this);

        public void Dispose() => Interlocked.CompareExchange(ref owner._resultSaveState, null, this);
    }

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
