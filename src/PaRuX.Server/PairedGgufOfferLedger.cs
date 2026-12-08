using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>The Core-resolved publisher facts the phone must see and confirm together.
/// RepositoryPath is a public publisher path; this record cannot contain a local path or URL.</summary>
internal sealed record PairedGgufOfferSelection(string RepoId, string Revision, string RepositoryPath,
    long SizeBytes, string Sha256, string PublisherLicense);

internal sealed record PairedGgufOffer(string OfferId, Guid RequestId, PairedGgufOfferSelection Selection,
    DateTimeOffset ExpiresUtc);

internal enum PairedGgufOfferState { AwaitingConfirmation, Claimed, Uncertain, Queued, AlreadyVerified, Refused, Expired }

internal sealed record PairedGgufOfferReceipt(string OfferId, Guid OfferRequestId, Guid? StartRequestId,
    PairedGgufOfferState State, string? DownloadId = null);

internal enum PairedGgufLedgerOutcome { Accepted, Replay, NotFound, Invalid, Conflict, Capacity, Expired }

internal sealed record PairedGgufIssueResult(PairedGgufLedgerOutcome Outcome, PairedGgufOffer? Offer = null);

internal sealed record PairedGgufClaimResult(PairedGgufLedgerOutcome Outcome,
    PairedGgufOfferLedger.Claim? Admission = null, PairedGgufOfferReceipt? Receipt = null);

/// <summary>Process-local, bounded claims for an already resolved official single GGUF.
/// Does not authenticate peers, grant roles, resolve metadata, launch a job or persist approval.
/// Callers must recheck current pairing/Operator and other live guards before executing a claim.</summary>
internal sealed class PairedGgufOfferLedger
{
    internal static readonly TimeSpan OfferLifetime = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan AdmissionLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ReplayLifetime = TimeSpan.FromMinutes(15);
    private const long MaximumOfferBytes = 700L * 1024 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly int _capacity;
    private readonly int _perPeerCapacity;
    private DateTimeOffset _lastUtc = DateTimeOffset.MinValue;

    internal PairedGgufOfferLedger(TimeProvider? clock = null, int capacity = 64, int perPeerCapacity = 4)
    {
        if (capacity is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (perPeerCapacity < 1 || perPeerCapacity > Math.Min(capacity, 4))
            throw new ArgumentOutOfRangeException(nameof(perPeerCapacity));
        _clock = clock ?? TimeProvider.System;
        _capacity = capacity;
        _perPeerCapacity = perPeerCapacity;
    }

    /// <summary>An internal single-use admission witness. A repeated HTTP request never gets it back.</summary>
    internal sealed class Claim(PairedGgufOffer offer, Guid requestId, DateTimeOffset admissionDeadline)
    {
        internal PairedGgufOffer Offer { get; } = offer;
        internal Guid RequestId { get; } = requestId;
        internal DateTimeOffset AdmissionDeadline { get; } = admissionDeadline;
    }

    private sealed class Entry(string peer, PairedGgufOffer offer, DateTimeOffset now, Guid? grantEpoch)
    {
        internal string Peer { get; } = peer;
        internal PairedGgufOffer Offer { get; } = offer;
        internal Guid? GrantEpoch { get; } = grantEpoch;
        internal DateTimeOffset RetainUntil { get; set; } = now.Add(ReplayLifetime);
        internal Claim? Claim { get; set; }
        internal PairedGgufOfferState State { get; set; } = PairedGgufOfferState.AwaitingConfirmation;
        internal string? DownloadId { get; set; }

        internal PairedGgufOfferReceipt Receipt() =>
            new(Offer.OfferId, Offer.RequestId, Claim?.RequestId, State, DownloadId);
    }

    private static readonly TimeSpan OwnerGrantLifetime = TimeSpan.FromMinutes(10);
    private sealed record OwnerGrant(Guid Epoch, DateTimeOffset ExpiresUtc, Claim? Reserved = null);
    private readonly Dictionary<string, OwnerGrant> _ownerGrants = new(StringComparer.Ordinal);

    // Non-persistent and default off. One successful reservation consumes the grant;
    // a replacement grant does not revive anything issued under the previous epoch.
    internal bool SetOwnerGrant(string peer, bool enabled)
    {
        if (!ValidDevice(peer)) return false;
        lock (_gate)
        {
            DateTimeOffset now = NowAndPrune();
            if (!enabled) { _ownerGrants.Remove(peer); return true; }
            if (!_ownerGrants.ContainsKey(peer) && _ownerGrants.Count >= 4) return false;
            _ownerGrants[peer] = new(Guid.NewGuid(), now.Add(OwnerGrantLifetime));
            return true;
        }
    }

    internal Guid? AvailableGrant(string peer)
    {
        lock (_gate)
        {
            _ = NowAndPrune();
            return _ownerGrants.TryGetValue(peer, out OwnerGrant? grant) && grant.Reserved is null ? grant.Epoch : null;
        }
    }

    internal bool ReserveOwnerGrant(string peer, Guid epoch, Claim claim)
    {
        lock (_gate)
        {
            DateTimeOffset now = NowAndPrune();
            if (FindClaim(claim) is not { } entry || entry.Peer != peer || entry.GrantEpoch != epoch
                || ReceiptAt(entry, now).State != PairedGgufOfferState.Claimed
                || !_ownerGrants.TryGetValue(peer, out OwnerGrant? grant) || grant.Epoch != epoch
                || grant.Reserved is not null)
                return false;
            _ownerGrants[peer] = grant with { Reserved = claim };
            return true;
        }
    }

    internal bool MayOpenReservedTransfer(string peer, Guid epoch, Claim claim)
    {
        lock (_gate)
        {
            DateTimeOffset now = NowAndPrune();
            return FindClaim(claim) is { } entry && entry.Peer == peer && entry.GrantEpoch == epoch
                && claim.AdmissionDeadline > now
                && entry.State is PairedGgufOfferState.Claimed or PairedGgufOfferState.Queued
                && _ownerGrants.TryGetValue(peer, out OwnerGrant? grant) && grant.Epoch == epoch
                && ReferenceEquals(grant.Reserved, claim);
        }
    }

    internal bool MayContinueReservedTransfer(string peer, Guid epoch, Claim claim)
    {
        lock (_gate)
        {
            _ = NowAndPrune();
            return FindClaim(claim) is { } entry && entry.Peer == peer && entry.GrantEpoch == epoch
                && (entry.State is PairedGgufOfferState.Claimed or PairedGgufOfferState.Queued)
                && _ownerGrants.TryGetValue(peer, out OwnerGrant? grant) && grant.Epoch == epoch
                && ReferenceEquals(grant.Reserved, claim);
        }
    }

    internal Guid? OfferGrantEpoch(string peer, string id)
    {
        lock (_gate)
        {
            _ = NowAndPrune();
            return FindPeerOffer(peer, id)?.GrantEpoch;
        }
    }

    internal PairedGgufIssueResult Issue(string peer, Guid requestId, PairedGgufOfferSelection? selection, Guid? grantEpoch = null)
    {
        if (!ValidDevice(peer) || requestId == Guid.Empty || !ValidSelection(selection))
            return new(PairedGgufLedgerOutcome.Invalid);

        lock (_gate)
        {
            DateTimeOffset now = NowAndPrune();
            if (grantEpoch is { } epoch && (!_ownerGrants.TryGetValue(peer, out OwnerGrant? grant)
                || grant.Epoch != epoch || grant.Reserved is not null))
                return new(PairedGgufLedgerOutcome.Conflict);
            Entry? existing = _entries.Values.FirstOrDefault(entry => entry.Peer == peer && entry.Offer.RequestId == requestId);
            if (existing is not null)
            {
                if (existing.Offer.Selection != selection || existing.GrantEpoch != grantEpoch) return new(PairedGgufLedgerOutcome.Conflict);
                if (existing.Offer.ExpiresUtc <= now) return new(PairedGgufLedgerOutcome.Expired);
                return new(PairedGgufLedgerOutcome.Replay, existing.Offer);
            }
            if (_entries.Count >= _capacity || _entries.Values.Count(entry => entry.Peer == peer) >= _perPeerCapacity)
                return new(PairedGgufLedgerOutcome.Capacity);

            string id;
            do { id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(); }
            while (_entries.ContainsKey(id));
            var offer = new PairedGgufOffer(id, requestId, selection!, now.Add(OfferLifetime));
            _entries.Add(id, new Entry(peer, offer, now, grantEpoch));
            return new(PairedGgufLedgerOutcome.Accepted, offer);
        }
    }

    internal PairedGgufClaimResult TryClaim(string peer, string offerId, Guid requestId, bool confirmed)
    {
        if (!ValidDevice(peer) || !ModelDiscoveryIdentity.IsSafeKey(offerId)
            || requestId == Guid.Empty || !confirmed)
            return new(PairedGgufLedgerOutcome.Invalid);
        lock (_gate)
        {
            DateTimeOffset now = NowAndPrune();
            Entry? entry = FindPeerOffer(peer, offerId);
            if (entry is null) return new(PairedGgufLedgerOutcome.NotFound);
            if (entry.Claim is { } claimed)
                return claimed.RequestId == requestId
                    ? new(PairedGgufLedgerOutcome.Replay, Receipt: ReceiptAt(entry, now))
                    : new(PairedGgufLedgerOutcome.Conflict);
            if (entry.Offer.ExpiresUtc <= now) return new(PairedGgufLedgerOutcome.Expired);
            if (entry.GrantEpoch is { } epoch && (!_ownerGrants.TryGetValue(peer, out OwnerGrant? grant)
                || grant.Epoch != epoch || grant.Reserved is not null))
                return new(PairedGgufLedgerOutcome.Conflict);
            if (_entries.Values.Any(item => item.Peer == peer && item.Claim is not null
                && (item.Claim.RequestId == requestId
                    || (item.Offer.Selection == entry.Offer.Selection
                        && item.State is PairedGgufOfferState.Claimed or PairedGgufOfferState.Uncertain or PairedGgufOfferState.Queued))))
                return new(PairedGgufLedgerOutcome.Conflict);
            DateTimeOffset admissionDeadline = now.Add(AdmissionLifetime);
            if (entry.Offer.ExpiresUtc < admissionDeadline) admissionDeadline = entry.Offer.ExpiresUtc;
            var witness = new Claim(entry.Offer, requestId, admissionDeadline);
            entry.Claim = witness;
            entry.State = PairedGgufOfferState.Claimed;
            entry.RetainUntil = now.Add(ReplayLifetime);
            return new(PairedGgufLedgerOutcome.Accepted, witness, entry.Receipt());
        }
    }

    internal PairedGgufOfferReceipt? ReadReceipt(string peer, string offerId)
    {
        if (!ValidDevice(peer) || !ModelDiscoveryIdentity.IsSafeKey(offerId)) return null;
        lock (_gate)
        {
            DateTimeOffset now = NowAndPrune();
            return FindPeerOffer(peer, offerId) is { } entry ? ReceiptAt(entry, now) : null;
        }
    }

    /// <summary>Check immediately before weight admission, after live owner/peer/publisher checks.
    /// This is not a substitute for checking those live guards or the caller's cancellation token.</summary>
    internal bool IsAdmissionCurrent(Claim witness)
    {
        ArgumentNullException.ThrowIfNull(witness);
        lock (_gate)
        {
            DateTimeOffset now = NowAndPrune();
            return FindClaim(witness) is { State: PairedGgufOfferState.Claimed } entry
                && ReceiptAt(entry, now).State == PairedGgufOfferState.Claimed;
        }
    }

    /// <summary>Expose only a confirmed job id or sanitized outcome. Publishing a late known outcome
    /// resolves the existing receipt, and cannot reopen or transfer admission authority.</summary>
    internal bool Record(Claim witness, PairedGgufOfferState state, string? downloadId = null)
    {
        ArgumentNullException.ThrowIfNull(witness);
        if (state is not (PairedGgufOfferState.Uncertain or PairedGgufOfferState.Queued
                or PairedGgufOfferState.AlreadyVerified or PairedGgufOfferState.Refused)
            || (state == PairedGgufOfferState.Queued ? !ValidDevice(downloadId) : downloadId is not null))
            return false;
        lock (_gate)
        {
            DateTimeOffset now = NowAndPrune();
            if (FindClaim(witness) is not { } entry) return false;
            _ = ReceiptAt(entry, now);
            if (entry.State is not (PairedGgufOfferState.Claimed or PairedGgufOfferState.Uncertain))
                return entry.State == state && entry.DownloadId == downloadId;
            entry.State = state;
            entry.DownloadId = downloadId;
            return true;
        }
    }

    private Entry? FindPeerOffer(string peer, string id) =>
        _entries.TryGetValue(id, out Entry? entry) && entry.Peer == peer ? entry : null;

    private Entry? FindClaim(Claim witness) =>
        _entries.TryGetValue(witness.Offer.OfferId, out Entry? entry) && ReferenceEquals(entry.Claim, witness)
            ? entry : null;

    private static PairedGgufOfferReceipt ReceiptAt(Entry entry, DateTimeOffset now)
    {
        if (entry.State == PairedGgufOfferState.Claimed && entry.Claim!.AdmissionDeadline <= now)
            entry.State = PairedGgufOfferState.Uncertain;
        else if (entry.State == PairedGgufOfferState.AwaitingConfirmation && entry.Offer.ExpiresUtc <= now)
            entry.State = PairedGgufOfferState.Expired;
        return entry.Receipt();
    }

    private DateTimeOffset NowAndPrune()
    {
        DateTimeOffset clock = _clock.GetUtcNow().ToUniversalTime();
        if (clock > _lastUtc) _lastUtc = clock;
        foreach (string id in _entries.Where(item => item.Value.RetainUntil <= _lastUtc).Select(item => item.Key).ToArray())
            _entries.Remove(id);
        foreach (string peer in _ownerGrants.Where(item => item.Value.ExpiresUtc <= _lastUtc).Select(item => item.Key).ToArray())
            _ownerGrants.Remove(peer);
        return _lastUtc;
    }

    internal static bool ValidDevice(string? value) => value is { Length: 32 }
        && Guid.TryParseExact(value, "N", out Guid guid) && guid != Guid.Empty
        && value == guid.ToString("N");

    internal static bool ValidSelection(PairedGgufOfferSelection? selection)
    {
        if (selection is null || !ModelDiscoveryIdentity.IsSafeRepoId(selection.RepoId)
            || ModelRevisionIdentity.Normalize(selection.Revision) is not { } revision || revision != selection.Revision
            || !ModelDiscoveryIdentity.IsSafeRepoFilePath(selection.RepositoryPath)
            || selection.SizeBytes is <= 0 or > MaximumOfferBytes || !ModelDiscoveryIdentity.IsSafeKey(selection.Sha256)
            || selection.PublisherLicense is not { Length: > 0 and <= 200 } licence
            || !ModelLicenseReviewRules.IsConservativePermissiveSpdx(licence))
            return false;
        string file = selection.RepositoryPath.Split('/')[^1];
        return CorporateModelDownloadPolicy.IsTextGgufFileName(file)
            && !GgufFileNaming.IsAuxiliaryHead(file) && !GgufFileNaming.TryParseSplitPart(file, out _);
    }
}
