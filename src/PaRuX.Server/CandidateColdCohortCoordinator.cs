using System.Security;

namespace PaRuX.Server;

internal enum ColdCohortRunOutcome
{
    Inspectable, InvalidReservation, Contended, StorageUnavailable, WitnessUnavailable,
    ReceiptUnavailable, NotComparable, Interrupted, DeadlineExceeded, ClockUntrustworthy
}

/// <summary>Supplied by an already authorized owner of the single evaluation slot. Keep that slot until the
/// returned task drains, even when waiting for cancellation-aware runtime cleanup. Revocation signals the token.</summary>
internal interface IColdCohortExecutionLease
{
    Guid CohortId { get; }
    bool IsCurrent { get; }
    CancellationToken Revoked { get; }
}

/// <summary>Not a runtime or authorization factory. A production port must independently observe the exact
/// scoped host and both fresh plans, and use the already reviewed private Candidate text runner.
/// Missing native witness support returns null and cannot start a run.</summary>
internal interface IColdCohortExecutionPort
{
    Task<ColdCohortWitness?> ObserveAsync(CandidateColdCohort reservation, CancellationToken cancellationToken);
    Task<CandidateColdRunResult> RunReviewedAsync(ColdCohortSide side, Guid attemptId, ColdCohortFile file,
        CancellationToken cancellationToken);
}

/// <summary>One deterministic, read-only result acquisition with durable admission. It does not bind a live
/// launch witness itself, read ranking evidence, or claim which bytes the native child opened.</summary>
internal sealed class CandidateColdCohortCoordinator(CandidateColdCohortStore admission,
    CandidateColdReceiptStore receipts, IColdCohortExecutionPort port, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    internal async Task<ColdCohortRunOutcome> AcquireAsync(CandidateColdCohort reserved,
        IColdCohortExecutionLease lease, TimeSpan cumulativeBudget, CancellationToken cancellationToken)
    {
        if (!reserved.IsReserved || lease.CohortId != reserved.CohortId
            || cumulativeBudget <= TimeSpan.Zero || cumulativeBudget > CandidateColdCohort.MaximumDuration)
            return ColdCohortRunOutcome.InvalidReservation;
        DateTime lastUtc = _clock.GetUtcNow().UtcDateTime;
        if (lastUtc < reserved.ReservedUtc) return ColdCohortRunOutcome.ClockUntrustworthy;
        TimeSpan untilDeadline = reserved.DeadlineUtc - lastUtc;
        if (untilDeadline <= TimeSpan.Zero) return ColdCohortRunOutcome.DeadlineExceeded;
        TimeSpan budget = cumulativeBudget < untilDeadline ? cumulativeBudget : untilDeadline;
        long beginning = _clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(budget, _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Revoked, deadline.Token);
        ColdCohortRunOutcome? firstFence = Fence(out _);
        if (firstFence is { } notAdmitted) return notAdmitted;

        var state = reserved;
        ColdCohortSide side = ColdCohortSide.Reference;
        bool admitted = false;
        try
        {
            ColdCohortWriteOutcome write = admission.TryReserve(reserved);
            if (write != ColdCohortWriteOutcome.Applied) return FromStore(write);
            admitted = true;

            foreach (ColdCohortSide next in new[] { ColdCohortSide.Reference, ColdCohortSide.Challenger })
            {
                side = next;
                if (Fence(out _) is { } early) return Close(early);
                ColdCohortWitness? witness = await Observe().ConfigureAwait(false);
                if (Fence(out DateTime now) is { } preRun) return Close(preRun);
                if (witness is null) return Close(ColdCohortRunOutcome.WitnessUnavailable);
                if (side == ColdCohortSide.Challenger && !state.HasRetainedReference(receipts.Read()))
                    return Close(ColdCohortRunOutcome.ReceiptUnavailable);
                if (Fence(out now) is { } beforeStart) return Close(beforeStart);
                Guid attemptId = Attempt().AttemptId;
                var begun = state.TryStart(side, attemptId, now, witness);
                if (begun is null) return Close(ColdCohortRunOutcome.WitnessUnavailable);
                if (Advance(begun) is { } startWrite) return startWrite;

                // Reservation and exact Running state are durable before request invocation.
                if (Fence(out _) is { } beforeDispatch) return Close(beforeDispatch);
                ColdCohortFile target = side == ColdCohortSide.Reference
                    ? state.AdmittedWitness.Reference.File : state.AdmittedWitness.Challenger.File;
                CandidateColdRunResult? measured;
                try
                {
                    // Do not detach on timeout: the lease owner must not recycle the slot while the port drains.
                    measured = await port.RunReviewedAsync(side, attemptId, target, stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsPortFailure(ex))
                {
                    return Fence(out _) is { } stopped ? Close(stopped)
                        : FinishFailure(ColdCohortPhase.Failed, ColdCohortRunOutcome.ReceiptUnavailable);
                }

                if (Fence(out _) is { } afterRun) return Close(afterRun);
                if (measured is null)
                    return FinishFailure(ColdCohortPhase.Unverifiable, ColdCohortRunOutcome.ReceiptUnavailable);
                ColdCohortPhase reported = measured.Status switch
                {
                    "Cancelled" => ColdCohortPhase.Cancelled,
                    "Failed" => ColdCohortPhase.Failed,
                    "Unavailable" => ColdCohortPhase.Unavailable,
                    _ => ColdCohortPhase.Unverifiable
                };
                if (measured.Status != "Completed" || !measured.Committed)
                    return FinishFailure(reported, ColdCohortRunOutcome.ReceiptUnavailable);
                witness = await Observe().ConfigureAwait(false);
                if (Fence(out _) is { } afterWitness) return Close(afterWitness);
                if (witness is null) return Close(ColdCohortRunOutcome.WitnessUnavailable);
                CandidateColdReceipt? retained = receipts.Read().SingleOrDefault(row => row.AttemptId == attemptId);
                if (Fence(out now) is { } beforeFinish) return Close(beforeFinish);
                if (!CandidateColdCohort.SameReceipt(retained, measured.Receipt))
                    return FinishFailure(ColdCohortPhase.Unverifiable, ColdCohortRunOutcome.ReceiptUnavailable);
                var finished = state.TryFinish(side, attemptId, now, ColdCohortPhase.Observed, retained, witness);
                if (finished is null) return Close(ColdCohortRunOutcome.NotComparable);
                if (Advance(finished) is { } finishWrite) return finishWrite;
                if (Attempt().Phase != ColdCohortPhase.Observed) return ColdCohortRunOutcome.NotComparable;
            }

            // Read again after the fresh final witness; the exact retained IDs/digests must still match.
            if (Fence(out _) is { } beforeFinalWitness) return beforeFinalWitness;
            var finalWitness = await Observe().ConfigureAwait(false);
            if (Fence(out _) is { } beforeRead) return beforeRead;
            if (finalWitness is null) return ColdCohortRunOutcome.WitnessUnavailable;
            var snapshot = receipts.Read();
            if (Fence(out DateTime observationUtc) is { } afterRead) return afterRead;
            return state.CanInspectRetainedDiagnostics(snapshot, observationUtc, finalWitness)
                ? ColdCohortRunOutcome.Inspectable : ColdCohortRunOutcome.NotComparable;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or SecurityException or ObjectDisposedException)
        {
            // With no durable acknowledgement, the exclusive owner cannot dispatch another attempt.
            // Any remaining Running reservation is retired by explicit startup recovery.
            return ColdCohortRunOutcome.StorageUnavailable;
        }

        async Task<ColdCohortWitness?> Observe()
        {
            try { return await port.ObserveAsync(state, stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (IsPortFailure(ex)) { return null; }
        }

        ColdCohortSlot Attempt() => side == ColdCohortSide.Reference ? state.Reference : state.Challenger;

        ColdCohortRunOutcome? Advance(CandidateColdCohort replacement)
        {
            var write = admission.TryReplace(state, replacement);
            if (write != ColdCohortWriteOutcome.Applied) return FromStore(write);
            state = replacement;
            return null;
        }

        ColdCohortRunOutcome Close(ColdCohortRunOutcome why)
        {
            // The preceding fence recorded a real UTC observation. Never fabricate one on rollback.
            if (!admitted || state.IsTerminal || why == ColdCohortRunOutcome.ClockUntrustworthy) return why;
            ColdCohortPhase terminal = why is ColdCohortRunOutcome.Interrupted or ColdCohortRunOutcome.DeadlineExceeded
                ? ColdCohortPhase.Interrupted : ColdCohortPhase.Unavailable;
            var next = state.TryAbandon(side, Attempt().AttemptId, lastUtc, terminal);
            return next is null ? ColdCohortRunOutcome.Contended : Advance(next) ?? why;
        }

        ColdCohortRunOutcome FinishFailure(ColdCohortPhase reported, ColdCohortRunOutcome why)
        {
            if (Fence(out DateTime now) is { } stopped) return Close(stopped);
            var next = state.TryFinish(side, Attempt().AttemptId, now, reported, null, null);
            return next is null ? ColdCohortRunOutcome.Contended : Advance(next) ?? why;
        }

        ColdCohortRunOutcome? Fence(out DateTime utc)
        {
            utc = _clock.GetUtcNow().UtcDateTime;
            if (utc < lastUtc) return ColdCohortRunOutcome.ClockUntrustworthy;
            lastUtc = utc;
            TimeSpan elapsed = _clock.GetElapsedTime(beginning, _clock.GetTimestamp());
            if (elapsed < TimeSpan.Zero) return ColdCohortRunOutcome.ClockUntrustworthy;
            if (utc >= reserved.DeadlineUtc || deadline.IsCancellationRequested || elapsed >= budget)
                return ColdCohortRunOutcome.DeadlineExceeded;
            if (stop.IsCancellationRequested || lease.CohortId != reserved.CohortId || !lease.IsCurrent) return ColdCohortRunOutcome.Interrupted;
            return null;
        }
    }

    private static bool IsPortFailure(Exception ex) => ex is OperationCanceledException or IOException or InvalidDataException
        or InvalidOperationException or UnauthorizedAccessException or SecurityException;

    private static ColdCohortRunOutcome FromStore(ColdCohortWriteOutcome result) => result == ColdCohortWriteOutcome.Conflict
        ? ColdCohortRunOutcome.Contended : ColdCohortRunOutcome.StorageUnavailable;
}
