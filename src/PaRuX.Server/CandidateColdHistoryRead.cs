using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed partial class CandidateEvidenceService
{
    // An owner may recover a historical diagnostic only for the exact current managed file.
    // The historical result is neither current runtime evidence nor restart/resume authority.
    internal async Task<CandidateColdHistoryResponse> ReadColdHistoryAsync(string key,
        CandidateColdHistoryRequest request, CandidateColdReceiptStore store, Func<bool> scopeCurrent, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        CancellationToken ct = budget.Token;
        try
        {
            if (!scopeCurrent()) return new("diagnostic_unavailable");
            var expected = TryCaptureProvenanceSnapshot(key, request.ManagedFileName,
                out _, requireGeneralChatPipeline: true);
            if (expected is null || !request.Pin.Matches(expected.Revision, expected.LocalSha256, expected.SizeBytes)
                || !HasVerifiedPublisherPin(expected) || !IsStandardShortlistChallenger(expected))
                return new("reviewed_file_changed");
            if (store.TryReadRetained() is not { } before) return new("diagnostic_unavailable");
            CandidateColdHistoryResponse preflight = SelectHistoricalColdReceipt(before, expected, _utcNow());
            if (!scopeCurrent()) return new("diagnostic_unavailable");
            if (preflight.Outcome != "retained_receipt") return preflight;

            // Avoid hashing multi-GB weights for a missing retained result. For a real result,
            // retain the established read lease and reobserve both metadata and the bounded history.
            using var lease = await TryCaptureSnapshotReadLeaseAsync(key, request.ManagedFileName, ct).ConfigureAwait(false);
            if (lease is null || !SameIdentity(lease.Identity, expected)) return new("reviewed_file_changed");
            if (!Monitor.TryEnter(CandidateEvidenceMetadataGate.SyncRoot)) return new("diagnostic_unavailable");
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!scopeCurrent()) return new("diagnostic_unavailable");
                if (!IsManagedFilePathCurrent(expected.ManagedFileName, expected.SizeBytes)
                    || !IsProvenanceSnapshotCurrent(expected, requireGeneralChatPipeline: true)
                    || !HasVerifiedPublisherPin(expected) || !IsStandardShortlistChallenger(expected))
                    return new("reviewed_file_changed");
                if (store.TryReadRetained() is not { } retained) return new("diagnostic_unavailable");
                CandidateColdHistoryResponse result = SelectHistoricalColdReceipt(retained, expected, _utcNow());
                ct.ThrowIfCancellationRequested();
                return scopeCurrent() ? result : new("diagnostic_unavailable");
            }
            finally { Monitor.Exit(CandidateEvidenceMetadataGate.SyncRoot); }
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && budget.IsCancellationRequested)
        { return new("diagnostic_unavailable"); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or InvalidOperationException or System.Security.SecurityException)
        {
            caller.ThrowIfCancellationRequested();
            return new("history_unavailable");
        }
    }

    private static CandidateColdHistoryResponse SelectHistoricalColdReceipt(IReadOnlyList<CandidateColdReceipt> history,
        CandidateEvidenceIdentity expected, DateTime now)
    {
        // A terminal negative for the matching file supersedes a prior positive.
        // Equal newest timestamps cannot identify one observation; never select by ID.
        if (now.Kind != DateTimeKind.Utc) return new("history_unavailable");
        CandidateColdReceipt? newest = null;
        bool tied = false;
        foreach (var receipt in history)
        {
            if (!SameIdentity(expected, receipt.Identity)) continue;
            if (receipt.RecordedUtc <= DateTime.UnixEpoch || receipt.RecordedUtc > now)
                return new("history_unavailable");
            if (newest is null || receipt.RecordedUtc > newest.RecordedUtc)
            {
                newest = receipt;
                tied = false;
            }
            else if (receipt.RecordedUtc == newest.RecordedUtc) tied = true;
        }

        if (newest is null) return new("no_retained_receipt");
        if (tied || newest is { Status: "Completed", FailureReason: not null })
            return new("history_unavailable");
        return new("retained_receipt", new(expected.CandidateKey, expected.ManagedFileName,
            new(expected.Revision, expected.LocalSha256, expected.SizeBytes), CandidateColdPerformanceRecipe.Id,
            newest.RecordedUtc, newest.Status, newest.CacheOutcome, newest.Samples.Count));
    }
}
