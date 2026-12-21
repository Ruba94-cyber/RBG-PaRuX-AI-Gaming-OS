using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Visit-scoped, bounded evaluation batch. Nothing is scheduled or resumed.</summary>
internal sealed class SimpleTrendingEvaluationCohort(SimpleTrendingReview review, bool repeatCandidateRuns = false)
{
    internal sealed record Ports(
        Func<WorkflowQueueIdentity?> Observe,
        Func<WorkflowQueueIdentity, CancellationToken, Task<SimpleCandidateEvaluation.Capability?>> CheckCapability,
        Func<WorkflowQueueIdentity, string, StartCandidateEvaluationJobRequest, CancellationToken, Task<SimpleCandidateEvaluation.StartReply>> Start,
        Func<SimpleCandidateEvaluation.Receipt, CancellationToken, Task<CandidateEvaluationJobStatus>> Check,
        Func<WorkflowQueueIdentity, IReadOnlyList<CandidateUtilityComparisonRequest>, CancellationToken, Task<CandidateMeasuredShortlistRead>> Compare,
        Func<DateTime> NowUtc);
    internal sealed record RecoveryOption(int Index, GeneralChatCandidateReview Reviewed, string Need);
    private sealed record RecommendationObservation(string Key, DateTimeOffset VerifiedUtc,
        CandidateMeasuredShortlistRow[] Rows, JsonElement? Runtime)
    {
        internal static RecommendationObservation? Capture(string key, CandidateMeasuredShortlistRead? observed) =>
            observed is { Disposition: "ReviewOnly", VerifiedUtc: { } utc, Items: { Count: 3 } rows }
            && observed.ReviewCandidateKey == key ? new(key, utc,
                rows.Select(row => row with { MatchedLatency = row.MatchedLatency?.Clone() }).ToArray(),
                observed.HistoricalRuntime?.Clone()) : null;

        internal bool SameMeasurements(RecommendationObservation other) => Key == other.Key
            && VerifiedUtc <= other.VerifiedUtc && Rows.Length == other.Rows.Length
            && Rows.Zip(other.Rows, (a, b) => (a with { MatchedLatency = null }) == (b with { MatchedLatency = null })
                && SameJson(a.MatchedLatency, b.MatchedLatency)).All(match => match)
            && SameJson(Runtime, other.Runtime);

        private static bool SameJson(JsonElement? a, JsonElement? b) =>
            a is { } left ? b is { } right && JsonElement.DeepEquals(left, right) : b is null;
    }
    private RecommendationObservation? _recommendationObservation;
    private sealed record RecoveryPlan(DateTimeOffset VerifiedUtc, CandidateShortlistEvidenceGap[] Gaps,
        IReadOnlyList<RecoveryOption> Options);
    private readonly List<SimpleEvaluationComparison> _completed = [];
    private IReadOnlyList<SimpleEvaluationComparison> _priorRecoveryReceipts = [];
    private DateTimeOffset? _preparedRecoveryUtc;
    private SimpleTrendingReview? _recoveryOrigin;
    private RecoveryPlan? _recovery;
    private bool _recoveryPreparationAttempted;
    private SimpleCandidateEvaluation.Receipt? _pending, _stopDispatched;
    private const int MaximumComparisonReads = 2;
    private static readonly TimeSpan ReceiptReadBudget = TimeSpan.FromSeconds(12);
    private bool _blocked, _comparisonDelivered;
    private int _comparisonReads;
    private int _busy;
    internal SimpleTrendingReview Review { get; } = review;
    internal bool UnknownStart { get; private set; }
    internal SimpleEvaluationComparison? RecommendationReview { get; private set; }
    private int FileCount => Review.ReviewedAt(1) is null ? 1 : 2;
    internal int RunsPerFile => repeatCandidateRuns ? CandidateEvaluationScope.GeneralChatMinimumFreshProcessRuns : 1;
    internal int CompletedRuns => _completed.Count;
    internal int PlannedRuns => RunsPerFile * FileCount;

    // Counts describe the accepted, observed receipts in this review, not model
    // qualification or evidence that Core will accept in a later comparison.
    internal string DescribeProgress(bool italian)
    {
        var lines = new List<string>(FileCount + 1)
        {
            italian
                ? $"Valutazioni completate in questo gruppo: {CompletedRuns}/{PlannedRuns}"
                : $"Completed evaluations in this batch: {CompletedRuns}/{PlannedRuns}"
        };
        for (int i = 0; i < FileCount; i++)
        {
            var file = Review.ReviewedAt(i)!;
            int completed = 0;
            foreach (var run in _completed)
                if (run.File == file) completed++;
            lines.Add($"{file.File.RepoId} · {file.File.LocalFile.FileName}: {completed}/{RunsPerFile}");
        }
        return string.Join("\n", lines);
    }

    internal SimpleCandidateEvaluation.Receipt? Stoppable => Waiting && _pending != _stopDispatched ? _pending : null;
    internal bool Waiting => _pending is not null && !_blocked;
    internal GeneralChatCandidateReview? Next => _blocked || Waiting || CompletedRuns >= PlannedRuns
        ? null : Review.ReviewedAt(CompletedRuns % FileCount);
    internal bool CanCompare => !_blocked && !_comparisonDelivered && _comparisonReads < MaximumComparisonReads
        && !Waiting && CompletedRuns == PlannedRuns;

    internal bool MatchesCurrentReview(ModelDiscoveryCatalog? catalog, DateTime now,
        Func<string, GeneralChatCandidateReview?> read) =>
        (_recoveryOrigin ?? Review).Matches(catalog, now, read);

    internal IReadOnlyList<RecoveryOption> RecoveryOptions(DateTime now) =>
        !_blocked && !_recoveryPreparationAttempted && _recovery is { } plan
        && RecoveryFresh(plan.VerifiedUtc, now) ? plan.Options : [];

    private static bool RecoveryFresh(DateTimeOffset verified, DateTime now) =>
        now.Kind == DateTimeKind.Utc &&
        DiscoverMeasuredShortlistScope.IsManualReviewFresh(verified, new DateTimeOffset(now));

    // Reconfirm the exact no-winner cohort with Core before preparing one
    // previously reviewed challenger. The only possible outbound action here
    // is a same-Core read; launch still requires StartNextAsync confirmation.
    internal async Task<SimpleTrendingEvaluationCohort?> PrepareRecoveryAsync(RecoveryOption displayed,
        bool confirmed, Ports ports, Func<bool> owns, CancellationToken ct)
    {
        if (!confirmed || !Current(ports, owns, ct) || _recovery is not { } original
            || !RecoveryOptions(ports.NowUtc()).Any(item => ReferenceEquals(item, displayed))
            || Interlocked.Exchange(ref _busy, 1) != 0) return null;
        try
        {
            _recoveryPreparationAttempted = true;
            bool IsCurrent() => Current(ports, owns, ct) && RecoveryFresh(original.VerifiedUtc, ports.NowUtc());
            if (!IsCurrent() || await RecheckCompletedReceiptsAsync(ports, owns, ct) is not null
                || !IsCurrent() || Review.Select([0, 1]) is not { } exactPair) return null;

            CandidateMeasuredShortlistRead? observed = null;
            string? admitted = await exactPair.CompareAsync(true, IsCurrent, async (requests, token) =>
            {
                observed = await ports.Compare(Review.Peer, requests, token);
                return observed;
            }, italian: false, ct, requireAdmittedResult: true, utcNow: ports.NowUtc);
            if (admitted is null || !IsCurrent() || observed is not { ReasonCode: CandidateShortlistEvidenceGap.CohortReason,
                VerifiedUtc: { } fresh, EvidenceRecoveryItems: { Count: 2 } gaps }
                || fresh < original.VerifiedUtc || !original.Gaps.SequenceEqual(gaps)
                || await RecheckCompletedReceiptsAsync(ports, owns, ct) is not null
                || !IsCurrent() || !RecoveryFresh(fresh, ports.NowUtc())
                || Review.Select([displayed.Index]) is not { } single
                || single.ReviewedAt(0) != displayed.Reviewed)
                return null;

            return new SimpleTrendingEvaluationCohort(single)
            {
                _preparedRecoveryUtc = fresh,
                _recoveryOrigin = Review,
                _priorRecoveryReceipts = _completed.ToArray()
            };
        }
        catch (Exception) { return null; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private bool CanStartPreparedRecovery(Ports ports) =>
        _preparedRecoveryUtc is not { } frozen || RecoveryFresh(frozen, ports.NowUtc());

    internal async Task<string> StartNextAsync(GeneralChatCandidateReview displayed, bool confirmed,
        Ports ports, Func<bool> owns, CancellationToken ct)
    {
        if (!confirmed || !Current(ports, owns, ct) || !CanStartPreparedRecovery(ports)
            || Next != displayed || Interlocked.Exchange(ref _busy, 1) != 0)
            return "not_sent";
        bool sent = false;
        try
        {
            if (_completed.Count > 0
                && await RecheckCompletedReceiptsAsync(ports, owns, ct) is { } priorRefusal)
                return priorRefusal;
            if (_priorRecoveryReceipts.Count != 0
                && await RecheckReceiptsAsync(_priorRecoveryReceipts, ports, owns, ct) is { } originalRefusal)
                return originalRefusal;
            var evaluation = new SimpleCandidateEvaluation(displayed, Review.Peer);
            string? recoveryRefusal = null;
            async Task<SimpleCandidateEvaluation.Capability?> CheckCapability(WorkflowQueueIdentity peer, CancellationToken token)
            {
                var support = await ports.CheckCapability(peer, token);
                // The normal capability read is asynchronous. Do not send a
                // recovery request if the prior exact jobs changed during it.
                if (_priorRecoveryReceipts.Count != 0
                    && support?.Protocol == StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol
                    && Current(ports, owns, token) && CanStartPreparedRecovery(ports))
                    recoveryRefusal = await RecheckReceiptsAsync(_priorRecoveryReceipts, ports, owns, token);
                return support;
            }
            var response = await evaluation.StartAsync(true,
                () => Current(ports, owns, ct) && recoveryRefusal is null
                    && (sent || CanStartPreparedRecovery(ports)) && Next == displayed,
                ports.Observe, _priorRecoveryReceipts.Count == 0 ? ports.CheckCapability : CheckCapability,
                (peer, key, body, token) =>
                {
                    sent = true;
                    return ports.Start(peer, key, body, token);
                }, ct);
            if (!sent && recoveryRefusal is not null) return recoveryRefusal;
            if (response?.Accepted is { } receipt)
            {
                if (_completed.Exists(previous => previous.Receipt.JobId == receipt.JobId)
                    || _priorRecoveryReceipts.Any(previous => previous.Receipt.JobId == receipt.JobId))
                    return BlockUnknown(); // An accepted duplicate cannot prove a fresh evaluation.
                _pending = receipt;
                return "accepted";
            }
            if (response?.KnownRefusal is { } refusal) return refusal;
            return sent ? BlockUnknown() : "not_sent";
        }
        catch (Exception) { return sent ? BlockUnknown() : "not_sent"; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal async Task<string> StopAsync(SimpleCandidateEvaluation.Receipt displayed, bool confirmed, Ports ports,
        Func<SimpleCandidateEvaluation.Receipt, CancellationToken, Task<CandidateEvaluationJobStatus>> send,
        Func<bool> owns, CancellationToken ct)
    {
        if (!confirmed || Stoppable != displayed || displayed.Peer != Review.Peer
            || !Current(ports, owns, ct) || Interlocked.Exchange(ref _busy, 1) != 0)
            return "stop_not_sent";
        try
        {
            if (Stoppable != displayed || !Current(ports, owns, ct)) return "stop_not_sent";
            // A lost response is not proof that Core did not stop the job. No retry.
            _stopDispatched = displayed;
            var status = await send(displayed, ct);
            if (!Current(ports, owns, ct) || !MatchesAcceptedJobStatus(displayed, status))
                return "stop_unconfirmed";
            if (IsConfirmedStopped(status, ports.NowUtc()))
            {
                _blocked = true;
                return "stop_confirmed";
            }
            return status is { Status: "Cancelling", CompletedUtc: null, ErrorCode: null }
                ? "stop_requested" : "stop_unconfirmed";
        }
        catch (Exception) { return _stopDispatched == displayed ? "stop_unconfirmed" : "stop_not_sent"; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private static bool MatchesAcceptedJobStatus(SimpleCandidateEvaluation.Receipt receipt, CandidateEvaluationJobStatus? job) =>
        receipt.MatchesAcceptedGeneralChatStatus(job);

    private static bool HasConfirmedTerminalTime(CandidateEvaluationJobStatus? job, DateTime now) =>
        SimpleCandidateEvaluation.HasConfirmedTerminalTime(job, now);

    private static bool IsConfirmedStopped(CandidateEvaluationJobStatus? job, DateTime now) =>
        SimpleCandidateEvaluation.IsConfirmedStopped(job, now);

    private static string? ConfirmedBatchNoWinner(CandidateEvaluationJobStatus? job, DateTime now)
    {
        if (!HasConfirmedTerminalTime(job, now)) return null;
        return job switch
        {
            { Status: "Cancelled", ErrorCode: "candidate_evaluation_on_battery" or "candidate_evaluation_power_unknown" } =>
                "batch_no_winner_power",
            { Status: "Failed" or "Unavailable", ErrorCode: "quality_not_passed" } => "batch_no_winner_quality",
            { Status: "Failed" or "Unavailable", ErrorCode: "performance_not_completed" } => "batch_no_winner_performance",
            { Status: "Cancelled" } => "batch_no_winner_cancelled",
            { Status: "Failed" } => "batch_no_winner_failed",
            { Status: "Interrupted" } => "batch_no_winner_interrupted",
            { Status: "Unavailable" } => "batch_no_winner_unavailable",
            _ => null
        };
    }

    internal Task<string> CheckAsync(Ports ports, Func<bool> owns, CancellationToken ct) =>
        CheckAsync(ports, owns, owns, ct);

    // Reading the exact accepted receipt needs its original owner/Core, not
    // fresh Trending metadata. Only current review evidence may credit it
    // toward this batch or unlock the next candidate.
    internal async Task<string> CheckAsync(Ports ports, Func<bool> ownsReceipt, Func<bool> ownsCurrentCohort,
        CancellationToken ct)
    {
        if (!Waiting || _pending is not { } receipt || !Current(ports, ownsReceipt, ct)
            || Interlocked.Exchange(ref _busy, 1) != 0)
            return "status_unavailable";
        try
        {
            bool currentBeforeRead = ownsCurrentCohort();
            var status = await ReadJobAsync(receipt, ports, ownsReceipt, ct);
            if (!MatchesAcceptedJobStatus(receipt, status)) return "status_unavailable";
            bool currentForCredit = currentBeforeRead && ownsCurrentCohort();
            DateTime observedUtc = ports.NowUtc();
            if (!Current(ports, ownsReceipt, ct)) return "status_unavailable";
            bool stopDispatched = _stopDispatched == receipt;
            if (stopDispatched && IsConfirmedStopped(status, observedUtc))
            {
                _blocked = true;
                return "stop_confirmed";
            }
            if (SimpleEvaluationComparison.Capture(receipt, status, observedUtc) is { } completed)
            {
                _pending = null;
                // A distinct job acknowledgment is not proof of a fresh quality execution.
                if (currentForCredit && (_completed.Exists(previous =>
                    previous.QualityInvocationId == completed.QualityInvocationId)
                    || _priorRecoveryReceipts.Any(previous => previous.QualityInvocationId == completed.QualityInvocationId)))
                {
                    _blocked = true;
                    return "batch_no_winner_duplicate_quality";
                }
                if (currentForCredit) _completed.Add(completed);
                if (stopDispatched)
                {
                    _blocked = true;
                    return currentForCredit ? "stop_finished_first" : "stop_finished_observation_only";
                }
                if (!currentForCredit)
                {
                    _blocked = true;
                    return "completed_observation_only";
                }
                return CanCompare ? "batch_complete" : "next_ready";
            }
            if (ConfirmedBatchNoWinner(status, observedUtc) is { } noWinner)
            {
                _blocked = true;
                return noWinner;
            }
            return status is { Status: "Queued" or "Running" or "Cancelling", CompletedUtc: null, ErrorCode: null }
                ? currentForCredit ? "running" : "running_observation_only"
                : "status_unavailable";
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
            _comparisonReads++;
            if (await RecheckCompletedReceiptsAsync(ports, owns, ct) is not null)
                return null;

            // Every new click needs its own consent and gets one read of the same frozen files.
            // This cannot restart a job, replace a row, or reuse a retired Core.
            if (Review.Select(FileCount == 1 ? [0] : [0, 1]) is not { } readReview)
                return null;
            bool timedOut = false;
            CandidateShortlistEvidenceGap[]? recoveryGaps = null;
            string? candidateKey = null;
            DateTimeOffset? verifiedUtc = null;
            RecommendationObservation? measured = null;
            string? summary = await readReview.CompareAsync(true, () => Current(ports, owns, ct),
                async (requests, token) =>
                {
                    var response = await ports.Compare(Review.Peer, requests, token);
                    if (FileCount == 2 && response.ReviewCandidateKey is { } offered)
                        measured = RecommendationObservation.Capture(offered, response);
                    timedOut = response.ReasonCode == "shortlist_time_budget_exceeded";
                    verifiedUtc = response.VerifiedUtc;
                    if (response is { ReasonCode: CandidateShortlistEvidenceGap.CohortReason,
                        EvidenceRecoveryItems: { Count: 2 } gaps }) recoveryGaps = gaps.ToArray();
                    return response;
                }, italian, ct, key => candidateKey = key, requireAdmittedResult: true, utcNow: ports.NowUtc);
            if (timedOut || summary is null || !Current(ports, owns, ct)) return null;
            // The comparison attests saved evidence, not the exact jobs credited
            // to this batch. Re-observe every receipt before showing the result
            // or handing a job to the independent manual review.
            if (await RecheckCompletedReceiptsAsync(ports, owns, ct) is not null || !Current(ports, owns, ct))
                return null;
            // Keep the original result's window: observing the exact jobs again
            // cannot renew the time of the independently verified comparison.
            if (candidateKey is not null || recoveryGaps is not null)
            {
                DateTime now = ports.NowUtc();
                if (now.Kind != DateTimeKind.Utc ||
                    !DiscoverMeasuredShortlistScope.IsManualReviewFresh(verifiedUtc, new DateTimeOffset(now)))
                    return null;
            }

            _comparisonDelivered = true;
            // CompareAsync admitted the dated, pin-bound gap list against
            // this exact pair and the known workload. Never make an incumbent
            // (or a legacy undated hint) into a runnable challenger choice.
            if (recoveryGaps is not null && verifiedUtc is { } checkedAt)
            {
                var options = new List<RecoveryOption>(2);
                for (int i = 0; i < recoveryGaps.Length; i++)
                    if (recoveryGaps[i].Recovery.Side == "challenger" && Review.ReviewedAt(i) is { } target)
                        options.Add(new(i, target, recoveryGaps[i].Recovery.Need));
                if (options.Count != 0) _recovery = new(checkedAt, recoveryGaps, options.AsReadOnly());
            }
            // This receipt only opens the existing independent manual proof
            // review. It does not choose, schedule or promote anything.
            if (candidateKey is not null)
            {
                _recommendationObservation = measured?.Key == candidateKey ? measured : null;
                if (FileCount == 1 || _recommendationObservation is not null)
                    RecommendationReview = _completed.FindLast(job => job.File.File.CandidateKey == candidateKey);
            }
            return summary;
        }
        catch (Exception) { return null; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal bool OwnsFreshRecommendation(SimpleEvaluationComparison displayed, DateTime now) =>
        ReferenceEquals(displayed, RecommendationReview)
        && (FileCount == 1 || _recommendationObservation is { } expected && RecoveryFresh(expected.VerifiedUtc, now));

    internal bool PairMatchesRecommendation(SimpleEvaluationComparison displayed, string referenceKey,
        CandidateDecodeSpeedComparison speed, DateTime now)
    {
        if (!OwnsFreshRecommendation(displayed, now)) return false;
        if (FileCount == 1) return true;
        var expected = _recommendationObservation!;
        CandidateMeasuredShortlistRow winner = expected.Rows[0];
        CandidateMeasuredShortlistRow reference = expected.Rows.Single(row => row.Reference);
        return winner.CandidateKey == displayed.File.File.CandidateKey && reference.CandidateKey == referenceKey
            && winner.DecodeTokensPerSecond == speed.CandidateTokensPerSecond
            && reference.DecodeTokensPerSecond == speed.ReferenceTokensPerSecond
            && winner.MeasuredUtc == speed.CandidateRecordedUtc && reference.MeasuredUtc == speed.ReferenceRecordedUtc;
    }

    internal async Task<bool> ReconfirmRecommendationAsync(SimpleEvaluationComparison displayed, Ports ports,
        Func<bool> owns, CancellationToken ct)
    {
        if (!ReferenceEquals(displayed, RecommendationReview) || !Current(ports, owns, ct)) return false;
        // A single selection already has its original independent exact pair review.
        if (FileCount == 1) return true;
        if (_recommendationObservation is not { } expected || Interlocked.Exchange(ref _busy, 1) != 0) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            bool IsCurrent() => !_blocked && Current(ports, owns, budget.Token)
                && ReferenceEquals(displayed, RecommendationReview) && ReferenceEquals(expected, _recommendationObservation)
                && RecoveryFresh(expected.VerifiedUtc, ports.NowUtc());
            if (!IsCurrent() || await RecheckCompletedReceiptsAsync(ports, owns, budget.Token) is not null
                || !IsCurrent() || Review.Select([0, 1]) is not { } review) return false;
            RecommendationObservation? returned = null;
            string? knownKey = null;
            string? evidence = await review.CompareAsync(true, IsCurrent, async (requests, token) =>
            {
                var response = await ports.Compare(Review.Peer, requests, token);
                returned = RecommendationObservation.Capture(expected.Key, response);
                return response;
            }, italian: false, budget.Token, key => knownKey = key, requireAdmittedResult: true, utcNow: ports.NowUtc);
            if (evidence is null || knownKey != expected.Key
                || returned is null || !expected.SameMeasurements(returned) || !IsCurrent()
                || await RecheckCompletedReceiptsAsync(ports, owns, budget.Token) is not null || !IsCurrent())
                return false;
            // Do not renew the original two-challenger action window.
            return true;
        }
        catch (Exception) { return false; }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    internal void WithdrawRecommendation(SimpleEvaluationComparison displayed)
    {
        if (FileCount != 2 || !ReferenceEquals(RecommendationReview, displayed)) return;
        RecommendationReview = null;
        _recommendationObservation = null;
    }

    private bool Current(Ports ports, Func<bool> owns, CancellationToken ct) =>
        !ct.IsCancellationRequested && owns() && ports.Observe() == Review.Peer;
    private Task<CandidateEvaluationJobStatus?> ReadJobAsync(SimpleCandidateEvaluation.Receipt receipt,
        Ports ports, Func<bool> owns, CancellationToken ct) =>
        CandidateUtilityReadFence.ReadAsync(token => ports.Check(receipt, token), ct, () => Current(ports, owns, ct));
    private Task<string?> RecheckCompletedReceiptsAsync(Ports ports, Func<bool> owns, CancellationToken ct) =>
        RecheckReceiptsAsync(_completed, ports, owns, ct);

    private async Task<string?> RecheckReceiptsAsync(IReadOnlyList<SimpleEvaluationComparison> receipts, Ports ports,
        Func<bool> owns, CancellationToken ct)
    {
        // At most ten exact completions (two files, five runs per file). A
        // common deadline bounds the whole receipt-read phase, not each read.
        // Never start another run or compare from only the most recent receipt.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ReceiptReadBudget);
        foreach (var job in receipts)
        {
            CandidateEvaluationJobStatus? status;
            try { status = await ReadJobAsync(job.Receipt, ports, owns, budget.Token); }
            catch (Exception) when (!ct.IsCancellationRequested)
            { return "previous_unverified"; }
            if (!Current(ports, owns, budget.Token) || !job.Receipt.Matches(status))
                return "previous_unverified";

            DateTime now = ports.NowUtc();
            if (SimpleEvaluationComparison.Capture(job.Receipt, status, now) == job) continue;
            // Do not permanently retire for a foreign response, unavailable
            // read or uncertain clock. A contradictory terminal receipt for
            // this exact accepted job cannot be repaired with a replacement run.
            if (Current(ports, owns, budget.Token)
                && status is { Status: "Completed" or "Failed" or "Cancelled" or "Interrupted" or "Unavailable" }
                && HasConfirmedTerminalTime(status, now))
            {
                _blocked = true;
                return "previous_evidence_changed";
            }
            return "previous_unverified";
        }
        return Current(ports, owns, budget.Token) ? null : "previous_unverified";
    }
    private string BlockUnknown()
    {
        UnknownStart = true;
        _blocked = true;
        return "start_unconfirmed";
    }
}
