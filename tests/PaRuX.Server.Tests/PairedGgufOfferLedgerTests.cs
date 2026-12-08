using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PairedGgufOfferLedgerTests
{
    private static readonly string Peer = Guid.NewGuid().ToString("N");
    private static readonly string OtherPeer = Guid.NewGuid().ToString("N");
    private static readonly PairedGgufOfferSelection Selection = new(
        "acme/model", new string('a', 40), "weights/model-Q4_K_M.gguf", 4, new string('b', 64), "MIT");

    [Fact]
    public void Offer_replays_only_same_peer_request_and_unchanged_publisher_facts()
    {
        var clock = new ManualClock();
        var ledger = new PairedGgufOfferLedger(clock);
        Guid request = Guid.NewGuid();
        PairedGgufIssueResult issued = ledger.Issue(Peer, request, Selection);
        Assert.Equal(PairedGgufLedgerOutcome.Accepted, issued.Outcome);
        PairedGgufOffer offer = Assert.IsType<PairedGgufOffer>(issued.Offer);
        Assert.Matches("^[0-9a-f]{64}$", offer.OfferId);
        Assert.Equal(request, offer.RequestId);
        Assert.Equal(Selection, offer.Selection);
        Assert.Equal(clock.GetUtcNow().Add(PairedGgufOfferLedger.OfferLifetime), offer.ExpiresUtc);

        PairedGgufIssueResult repeated = ledger.Issue(Peer, request, Selection);
        Assert.Equal(PairedGgufLedgerOutcome.Replay, repeated.Outcome);
        Assert.Same(offer, repeated.Offer);
        Assert.Equal(PairedGgufLedgerOutcome.Conflict,
            ledger.Issue(Peer, request, Selection with { RepositoryPath = "different/model-Q4_K_M.gguf" }).Outcome);
        Assert.NotEqual(offer.OfferId, ledger.Issue(OtherPeer, request, Selection).Offer!.OfferId);
        Assert.Null(ledger.ReadReceipt(OtherPeer, offer.OfferId));
        Assert.Equal(PairedGgufLedgerOutcome.NotFound,
            ledger.TryClaim(OtherPeer, offer.OfferId, Guid.NewGuid(), true).Outcome);
        Assert.Null(new PairedGgufOfferLedger(clock).ReadReceipt(Peer, offer.OfferId));
    }

    [Fact]
    public async Task Parallel_confirmation_returns_at_most_one_admission_witness()
    {
        var ledger = new PairedGgufOfferLedger(new ManualClock());
        PairedGgufOffer offer = ledger.Issue(Peer, Guid.NewGuid(), Selection).Offer!;
        Guid request = Guid.NewGuid();
        Assert.Equal(PairedGgufLedgerOutcome.Invalid, ledger.TryClaim(Peer, offer.OfferId, request, false).Outcome);
        PairedGgufClaimResult[] results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => ledger.TryClaim(Peer, offer.OfferId, request, true))));
        PairedGgufClaimResult admitted = Assert.Single(results, item => item.Outcome == PairedGgufLedgerOutcome.Accepted);
        PairedGgufOfferLedger.Claim witness = Assert.IsType<PairedGgufOfferLedger.Claim>(admitted.Admission);
        Assert.Equal(19, results.Count(item => item.Outcome == PairedGgufLedgerOutcome.Replay && item.Admission is null));
        Assert.Equal(PairedGgufLedgerOutcome.Conflict, ledger.TryClaim(Peer, offer.OfferId, Guid.NewGuid(), true).Outcome);
        Assert.True(ledger.IsAdmissionCurrent(witness));

        var impostor = new PairedGgufOfferLedger.Claim(witness.Offer, witness.RequestId, witness.AdmissionDeadline);
        Assert.False(ledger.IsAdmissionCurrent(impostor));
        Assert.False(ledger.Record(impostor, PairedGgufOfferState.Refused));
        Assert.False(ledger.Record(witness, PairedGgufOfferState.Queued, "bad-path"));
        Assert.Null(ledger.ReadReceipt(Peer, offer.OfferId)!.DownloadId);
    }

    [Fact]
    public void Uncertain_admission_cannot_be_retried_but_can_be_resolved_to_the_exact_job()
    {
        var clock = new ManualClock();
        var ledger = new PairedGgufOfferLedger(clock);
        PairedGgufOffer offer = ledger.Issue(Peer, Guid.NewGuid(), Selection).Offer!;
        Guid request = Guid.NewGuid();
        PairedGgufOfferLedger.Claim witness = ledger.TryClaim(Peer, offer.OfferId, request, true).Admission!;

        clock.Advance(PairedGgufOfferLedger.AdmissionLifetime);
        Assert.False(ledger.IsAdmissionCurrent(witness));
        PairedGgufClaimResult replay = ledger.TryClaim(Peer, offer.OfferId, request, true);
        Assert.Equal(PairedGgufLedgerOutcome.Replay, replay.Outcome);
        Assert.Null(replay.Admission);
        Assert.Equal(PairedGgufOfferState.Uncertain, replay.Receipt!.State);
        Assert.Equal(offer.RequestId, replay.Receipt.OfferRequestId);
        Assert.Equal(request, replay.Receipt.StartRequestId);

        PairedGgufOffer duplicate = ledger.Issue(Peer, Guid.NewGuid(), Selection).Offer!;
        Assert.Equal(PairedGgufLedgerOutcome.Conflict, ledger.TryClaim(Peer, duplicate.OfferId, Guid.NewGuid(), true).Outcome);
        PairedGgufOffer different = ledger.Issue(Peer, Guid.NewGuid(),
            Selection with { RepositoryPath = "different/model-Q4_K_M.gguf" }).Offer!;
        Assert.Equal(PairedGgufLedgerOutcome.Conflict, ledger.TryClaim(Peer, different.OfferId, request, true).Outcome);
        string job = Guid.NewGuid().ToString("N");
        Assert.True(ledger.Record(witness, PairedGgufOfferState.Queued, job));
        Assert.True(ledger.Record(witness, PairedGgufOfferState.Queued, job));
        Assert.False(ledger.Record(witness, PairedGgufOfferState.Queued, Guid.NewGuid().ToString("N")));
        Assert.False(ledger.Record(witness, PairedGgufOfferState.Refused));
        Assert.Equal(job, ledger.ReadReceipt(Peer, offer.OfferId)!.DownloadId);
        Assert.False(ledger.IsAdmissionCurrent(witness));
    }

    [Fact]
    public void Expirations_and_replay_rows_are_bounded_and_do_not_revive_when_clock_moves_backward()
    {
        var clock = new ManualClock();
        var ledger = new PairedGgufOfferLedger(clock, capacity: 2, perPeerCapacity: 1);
        Guid request = Guid.NewGuid();
        PairedGgufOffer offer = ledger.Issue(Peer, request, Selection).Offer!;
        Assert.Equal(PairedGgufLedgerOutcome.Capacity, ledger.Issue(Peer, Guid.NewGuid(), Selection).Outcome);
        Assert.Equal(PairedGgufLedgerOutcome.Accepted, ledger.Issue(OtherPeer, Guid.NewGuid(), Selection).Outcome);
        Assert.Equal(PairedGgufLedgerOutcome.Capacity,
            ledger.Issue(Guid.NewGuid().ToString("N"), Guid.NewGuid(), Selection).Outcome);

        clock.Advance(PairedGgufOfferLedger.OfferLifetime);
        Assert.Equal(PairedGgufLedgerOutcome.Expired, ledger.TryClaim(Peer, offer.OfferId, Guid.NewGuid(), true).Outcome);
        clock.Advance(-TimeSpan.FromMinutes(1));
        Assert.Equal(PairedGgufLedgerOutcome.Expired, ledger.Issue(Peer, request, Selection).Outcome);
        Assert.Equal(PairedGgufOfferState.Expired, ledger.ReadReceipt(Peer, offer.OfferId)!.State);

        clock.Advance(PairedGgufOfferLedger.ReplayLifetime);
        Assert.Null(ledger.ReadReceipt(Peer, offer.OfferId));
        Assert.Equal(PairedGgufLedgerOutcome.NotFound, ledger.TryClaim(Peer, offer.OfferId, Guid.NewGuid(), true).Outcome);
        Assert.Equal(PairedGgufLedgerOutcome.Accepted, ledger.Issue(Peer, Guid.NewGuid(), Selection).Outcome);
    }

    [Fact]
    public void Admission_cannot_outlive_the_offer_deadline_and_failure_does_not_reopen_it()
    {
        var clock = new ManualClock();
        var ledger = new PairedGgufOfferLedger(clock);
        PairedGgufOffer offer = ledger.Issue(Peer, Guid.NewGuid(), Selection).Offer!;
        clock.Advance(PairedGgufOfferLedger.OfferLifetime - TimeSpan.FromSeconds(1));
        Guid request = Guid.NewGuid();
        PairedGgufOfferLedger.Claim witness = ledger.TryClaim(Peer, offer.OfferId, request, true).Admission!;

        Assert.Equal(offer.ExpiresUtc, witness.AdmissionDeadline);
        Assert.False(ledger.Record(witness, PairedGgufOfferState.Refused, Guid.NewGuid().ToString("N")));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(ledger.IsAdmissionCurrent(witness));
        Assert.True(ledger.Record(witness, PairedGgufOfferState.Refused));
        Assert.False(ledger.Record(witness, PairedGgufOfferState.AlreadyVerified));
        Assert.Equal(PairedGgufOfferState.Refused, ledger.TryClaim(Peer, offer.OfferId, request, true).Receipt!.State);
        Assert.Equal(PairedGgufLedgerOutcome.Conflict, ledger.TryClaim(Peer, offer.OfferId, Guid.NewGuid(), true).Outcome);
    }

    [Theory]
    [InlineData("../model.gguf", "MIT")]
    [InlineData("weights/model-00001-of-00002.gguf", "MIT")]
    [InlineData("weights/mmproj-custom.gguf", "MIT")]
    [InlineData("weights/model.safetensors", "MIT")]
    [InlineData("weights/model.gguf", "custom")]
    [InlineData("C:/models/model.gguf", "MIT")]
    [InlineData("weights/model.gguf?secret=foo", "MIT")]
    public void Unreviewed_terms_or_unsafe_single_file_scope_do_not_create_offer(string path, string licence)
    {
        var ledger = new PairedGgufOfferLedger(new ManualClock());
        Assert.Equal(PairedGgufLedgerOutcome.Invalid,
            ledger.Issue(Peer, Guid.NewGuid(), Selection with { RepositoryPath = path, PublisherLicense = licence }).Outcome);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _time = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _time;
        internal void Advance(TimeSpan span) => _time += span;
    }
}
