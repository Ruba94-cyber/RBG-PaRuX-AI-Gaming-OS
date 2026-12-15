using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Visit-scoped, single-pass evaluation batch. Nothing is scheduled or resumed.</summary>
internal sealed class SimpleTrendingEvaluationCohort(SimpleTrendingReview review)
{
    internal sealed record Ports(
        Func<WorkflowQueueIdentity?> Observe,
        Func<WorkflowQueueIdentity, CancellationToken, Task<SimpleCandidateEvaluation.Capability?>> CheckCapability,
        Func<WorkflowQueueIdentity, string, StartCandidateEvaluationJobRequest, CancellationToken, Task<SimpleCandidateEvaluation.StartReply>> Start,
        Func<SimpleCandidateEvaluation.Receipt, CancellationToken, Task<CandidateEvaluationJobStatus>> Check,
        Func<WorkflowQueueIdentity, IReadOnlyList<CandidateUtilityComparisonRequest>, CancellationToken, Task<CandidateMeasuredShortlistRead>> Compare,
        Func<DateTime> NowUtc);
    private readonly List<SimpleEvaluationComparison> _completed = [];
    private SimpleCandidateEvaluation.Receipt? _pending;
    private bool _blocked, _comparisonRequested;
    private int _busy;
    internal SimpleTrendingReview Review { get; } = review;
    internal bool UnknownStart { get; private set; }
    internal bool Waiting => _pending is not null && !_blocked;
    internal GeneralChatCandidateReview? Next => _blocked || Waiting ? null : Review.ReviewedAt(_completed.Count);
    internal bool CanCompare => !_blocked && !_comparisonRequested && !Waiting && _completed.Count > 0
        && Review.ReviewedAt(_completed.Count) is null;

    internal async Task<string> StartNextAsync(GeneralChatCandidateReview displayed, bool confirmed,
        Ports ports, Func<bool> owns, CancellationToken ct)
    {
        if (!confirmed || !Current(ports, owns, ct) || Next != displayed || Interlocked.Exchange(ref _busy, 1) != 0)
            return "not_sent";
        bool sent = false;
        try
        {
            if (_completed.Count > 0 && !await RecheckAsync(_completed[^1], ports, owns, ct))
                return "previous_unverified";
            var evaluation = new SimpleCandidateEvaluation(displayed, Review.Peer);
            var response = await evaluation.StartAsync(true, () => Current(ports, owns, ct) && Next == displayed,
                ports.Observe, ports.CheckCapability, (peer, key, body, token) =>
                {
                    sent = true;
                    return ports.Start(peer, key, body, token);
                }, ct);
            if (response?.Accepted is { } receipt)
            {
                _pending = receipt;
                return "accepted";
            }
            if (response?.KnownRefusal is { } refusal) return refusal;
            return sent ? BlockUnknown() : "not_sent";
        }
        catch (Exception) { return sent ? BlockUnknown() : "not_sent"; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal async Task<string> CheckAsync(Ports ports, Func<bool> owns, CancellationToken ct)
    {
        if (!Waiting || _pending is not { } receipt || !Current(ports, owns, ct)
            || Interlocked.Exchange(ref _busy, 1) != 0)
            return "status_unavailable";
        try
        {
            var status = await ReadJobAsync(receipt, ports, owns, ct);
            if (!receipt.Matches(status)) return "status_unavailable";
            if (SimpleEvaluationComparison.Capture(receipt, status, ports.NowUtc()) is { } completed)
            {
                _completed.Add(completed);
                _pending = null;
                return CanCompare ? "batch_complete" : "next_ready";
            }
            if (status?.Status is "Cancelled" or "Failed" or "Interrupted" or "Unavailable")
            {
                _blocked = true;
                return "batch_incomplete";
            }
            return status?.Status is "Queued" or "Running" or "Cancelling" ? "running" : "status_unavailable";
        }
        catch (Exception) { return "status_unavailable"; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal async Task<string?> ReadMeasurementsAsync(bool confirmed, Ports ports,
        Func<bool> owns, bool italian, CancellationToken ct)
    {
        if (!confirmed || !CanCompare || !Current(ports, owns, ct) || Interlocked.Exchange(ref _busy, 1) != 0)
            return null;
        try
        {
            _comparisonRequested = true;
            foreach (var job in _completed)
                if (!await RecheckAsync(job, ports, owns, ct)) return null;
            return await Review.CompareAsync(true, () => Current(ports, owns, ct),
                (requests, token) => ports.Compare(Review.Peer, requests, token), italian, ct);
        }
        catch (Exception) { return null; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private bool Current(Ports ports, Func<bool> owns, CancellationToken ct) =>
        !ct.IsCancellationRequested && owns() && ports.Observe() == Review.Peer;
    private Task<CandidateEvaluationJobStatus?> ReadJobAsync(SimpleCandidateEvaluation.Receipt receipt,
        Ports ports, Func<bool> owns, CancellationToken ct) =>
        CandidateUtilityReadFence.ReadAsync(token => ports.Check(receipt, token), ct, () => Current(ports, owns, ct));
    private async Task<bool> RecheckAsync(SimpleEvaluationComparison job, Ports ports, Func<bool> owns, CancellationToken ct) =>
        SimpleEvaluationComparison.Capture(job.Receipt, await ReadJobAsync(job.Receipt, ports, owns, ct), ports.NowUtc()) == job;
    private string BlockUnknown()
    {
        UnknownStart = true;
        _blocked = true;
        return "start_unconfirmed";
    }
}
