using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SimpleManualAdoptionReviewTests
{
    private static readonly DateTimeOffset Clock = new(2026, 6, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://localhost:7144"), "fixture", 9, 2, 6, "fake", "fake");
    private static readonly string Candidate = new('a', 64);
    private static readonly string Digest = new('b', 64);
    private static readonly string Revision = new('c', 40);
    private static readonly string Job = new('d', 32);
    private static readonly string QualityInvocation = new('a', 32);
    private static readonly CandidatePairRecommendationProofWitness Witness = new(new string('e', 64),
        new string('f', 64), "incumbent.gguf", new string('1', 40), new(new string('2', 64), 512));
    private static readonly GeneralChatCandidateReview File = new(
        new(Candidate, new("candidate.gguf", "fixture/candidate.gguf", 1024, Clock.UtcDateTime),
            "fixture/candidate", Revision, "candidate.gguf", "fixture", Digest),
        Clock.UtcDateTime, "apache-2.0", ModelLicenseMetadataStatus.Declared, "apache-2.0",
        Clock.UtcDateTime, false, false, null);
    private static readonly SimpleCandidateEvaluation.Receipt Receipt = new(Job, Candidate, Peer) { ReviewedCandidate = File };
    private static readonly SimpleEvaluationComparison Completed = new(Receipt, File, Clock.AddMinutes(-5).UtcDateTime,
        Clock.AddMinutes(-1).UtcDateTime, QualityInvocation);

    private static CandidateEvaluationJobStatus JobStatus() => new()
    {
        CandidateKey = Candidate, JobId = Job, Status = "Completed", Phase = "Done", QualityInvocationId = QualityInvocation,
        QualityStatus = "Completed", PerformanceStatus = "Completed",
        PerformanceWorkloadId = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
        PerformanceWorkloadVersion = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
        StartedUtc = Completed.StartedUtc, CompletedUtc = Completed.CompletedUtc,
        Capability = CandidateEvaluationScope.GeneralChatCapability,
        QualityProfileId = CandidateEvaluationScope.GeneralChatQualityProfileId,
        QualityProfileVersion = CandidateEvaluationScope.GeneralChatQualityProfileVersion,
        QualitySuiteId = CandidateEvaluationScope.GeneralChatSuiteId,
        QualitySuiteVersion = CandidateEvaluationScope.GeneralChatSuiteVersion
    };

    private static CandidateRecommendationStatusResponse Ready() => new(19, "None", null, null, null, null,
        false, false, null, null, false, true, false)
    {
        ExactReadbackProtocol = CandidateRecommendationStatusResponse.ExactReadbackProtocolV1
    };

    private static CandidateUtilityComparisonResponse Pair() => new("CandidateMeetsReferenceMargin",
        "candidate_meets_reference_margin", CandidateEvaluationScope.GeneralChatCapability,
        true, false, false, false, "configured_policy_margin_met_requires_human_review", null,
        new("HigherCandidateMeasuredThroughput", 50, 42, Clock.AddMinutes(-8), Clock.AddMinutes(-9), Clock))
    {
        ReviewedPublisherPin = new(Digest, 1024), RecommendationProofStatus = "available", RecommendationProofWitness = Witness
    };

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("legacy", false)]
    [InlineData("no-witness", false)]
    [InlineData("no-speed", false)]
    [InlineData("unverified-speed", false)]
    [InlineData("same-reference-bytes", false)]
    [InlineData("wrong-returned-pin", false)]
    [InlineData("changed-peer", false)]
    [InlineData("changed-job", false)]
    [InlineData("changed-generation", false)]
    [InlineData("expired-before-dialog", false)]
    [InlineData("expired-after-dialog", false)]
    [InlineData("wrong-now-clock", false)]
    public void Advanced_approval_can_dispatch_only_its_displayed_measured_pair(string test, bool authorized)
    {
        var pair = new CandidateUtilityPairReview(File.File, Peer, Job, Completed.StartedUtc, Completed.CompletedUtc);
        var request = new CandidateUtilityComparisonRequest(Candidate, File.File.LocalFile.FileName)
        {
            IncludeRecommendationProofWitness = true, ReviewedPublisherSha256 = Digest, ReviewedPublisherSizeBytes = 1024
        };
        var comparison = Pair();
        var state = Ready();
        string? protocol = ReviewedProofPromotionRequest.ProtocolV1;
        switch (test)
        {
            case "legacy": protocol = null; break;
            case "no-witness": comparison = comparison with { RecommendationProofWitness = null }; break;
            case "no-speed": comparison = comparison with { DecodeSpeed = null }; break;
            case "unverified-speed": comparison = comparison with { DecodeSpeed = comparison.DecodeSpeed! with { Order = "invalid" } }; break;
            case "same-reference-bytes": comparison = comparison with
            { RecommendationProofWitness = Witness with { ReferencePublisherPin = new(Digest, 1024) } }; break;
            case "wrong-returned-pin": comparison = comparison with { ReviewedPublisherPin = new(new string('3', 64), 1024) }; break;
        }
        var consent = AdvancedReviewedPairPromotion.Capture(pair, request, comparison, state, protocol,
            test == "expired-before-dialog" ? Clock.AddMinutes(3) : Clock);
        var current = test switch
        {
            "changed-peer" => pair with { Peer = new(new Uri("http://localhost:7144"), "fixture", 10, 2, 6, "fake", "fake") },
            "changed-job" => pair with { JobId = new string('4', 32) },
            _ => pair
        };
        var result = consent?.CreateRequest(current, test == "changed-generation" ? state with { Generation = 21 } : state,
            test == "expired-after-dialog" ? Clock.AddMinutes(3)
            : test == "wrong-now-clock" ? Clock.ToOffset(TimeSpan.FromHours(1)) : Clock);
        Assert.Equal(authorized, result is not null);
        if (result is not null)
        {
            Assert.True(result.Confirmed);
            Assert.Equal(19, result.ExpectedGeneration);
            Assert.Equal(Witness, result.Comparison);
            Assert.Equal(new CandidateEvaluationReviewedPublisherPin(Revision, Digest, 1024), result.Challenger);
        }
    }

    private sealed class Fixture
    {
        internal WorkflowQueueIdentity? Observed = Peer;
        internal string? Protocol = ReviewedProofPromotionRequest.ProtocolV1;
        internal CandidateEvaluationJobStatus Status = JobStatus();
        internal CandidateRecommendationStatusResponse Recommendation = Ready();
        internal CandidateUtilityComparisonResponse Comparison = Pair();
        internal DateTimeOffset Now = Clock;
        internal int PairReads, Sends, StoredReads;
        internal bool Stored = true;
        internal bool StoredReadFails;
        internal Action? DuringStoredRead;
        internal ReviewedProofStoredObservationRequest? DispatchedObservation;
        internal bool Owns = true;
        internal Action? DuringRead, DuringSend;
        internal bool Unknown;
        internal CandidateRecommendationTransitionResponse? ReturnReceipt;
        internal Action? DuringRecommendationRead;

        internal SimpleManualAdoptionReview.Ports Ports => new(() => Observed,
            (peer, _) => { Assert.Equal(Peer, peer); return Task.FromResult(Protocol); },
            (peer, receipt, _) => { Assert.Equal(Peer, peer); Assert.Equal(Receipt, receipt); return Task.FromResult(Status); },
            (peer, _) => { Assert.Equal(Peer, peer); DuringRecommendationRead?.Invoke(); return Task.FromResult(Recommendation); },
            (peer, request, _) =>
            {
                Assert.Equal(Peer, peer);
                Assert.True(request.IncludeRecommendationProofWitness);
                Assert.Equal(Candidate, request.CandidateKey);
                Assert.Equal("candidate.gguf", request.ManagedFileName);
                Assert.Equal(Digest, request.ReviewedPublisherSha256);
                Assert.Equal(1024L, request.ReviewedPublisherSizeBytes);
                PairReads++;
                DuringRead?.Invoke();
                return Task.FromResult(Comparison);
            },
            (peer, body, expectedStored, _) =>
            {
                Sends++;
                Assert.Equal(Peer, peer);
                Assert.Equal(new ReviewedProofPromotionRequest(ReviewedProofPromotionRequest.ProtocolV1, true, 19,
                    Candidate, "candidate.gguf", new(Revision, Digest, 1024), Witness), body);
                DispatchedObservation = new(body.ExpectedGeneration, body.CandidateKey, body.ManagedFileName,
                    body.Challenger, body.Comparison, Now);
                Assert.Equal(DispatchedObservation, expectedStored);
                DuringSend?.Invoke();
                if (Unknown) throw new InvalidOperationException("inert uncertain transport");
                return Task.FromResult(ReturnReceipt ?? new CandidateRecommendationTransitionResponse("Committed", "committed", "fixture", 21, null));
            }, (peer, read, _) =>
            {
                StoredReads++;
                Assert.Equal(Peer, peer);
                Assert.Equal(DispatchedObservation, read);
                DuringStoredRead?.Invoke();
                if (StoredReadFails) throw new HttpRequestException("Exact stored-proof route unavailable.");
                return Task.FromResult(Stored);
            }, () => Now);
    }

    [Fact]
    public void Simple_status_read_uses_the_strict_reviewed_wire_before_the_dialog()
    {
        const string relative = "src/PaRuX.App/Services/ModelDownloadClient.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !System.IO.File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string client = System.IO.File.ReadAllText(Path.Combine(root.FullName, relative));
        string view = System.IO.File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views",
            "ModelHubView.SimpleManualAdoption.cs"));
        int begin = client.IndexOf("ReadSimpleManualAdoptionStatusAsync(", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = client.IndexOf("private static async Task<T> ReadReviewedRecommendationAsync", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        Assert.Contains("TimeSpan.FromSeconds(5), FullPairWireJson", client[begin..end]);
        Assert.Contains("AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false", client);
        Assert.Contains("UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow", client);
        Assert.Contains("NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict", client);
        Assert.Contains("client.ReadSimpleManualAdoptionStatusAsync,", view);
        Assert.DoesNotContain("client.ReadReviewedCandidateRecommendationStatusAsync,", view);
        Assert.True(view.IndexOf("await workflow.PrepareAsync", StringComparison.Ordinal)
            < view.IndexOf("await dialog.ShowAsync", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Changed_completion_after_pair_read_cannot_open_an_outcome(
        bool noWinner, bool removed)
    {
        var f = new Fixture();
        if (noWinner)
            f.Comparison = Pair() with { Disposition = "NoWinner",
                ReasonCode = "candidate_does_not_meet_reference_margin",
                Interpretation = "no_candidate_recommendation",
                RecommendationProofStatus = null, RecommendationProofWitness = null };
        f.DuringRead = () =>
        {
            if (removed) f.Status.Status = "Interrupted";
            else f.Status.QualityInvocationId = new('b', 32);
        };
        var flow = new SimpleManualAdoptionReview(Completed);
        var preparation = await flow.PrepareAsync(f.Ports, () => f.Owns, default);
        Assert.Null(preparation.Match);
        Assert.Equal("review_changed", preparation.Reason);
        Assert.Equal(1, f.PairReads);
        Assert.Equal(0, f.Sends);
    }

    [Fact]
    public async Task Changed_completion_during_confirmation_cannot_dispatch()
    {
        var f = new Fixture();
        var flow = new SimpleManualAdoptionReview(Completed);
        var preparation = await flow.PrepareAsync(f.Ports, () => f.Owns, default);
        Assert.NotNull(preparation.Match);
        f.DuringRead = () => f.Status.QualityInvocationId = new('b', 32);
        var outcome = await flow.ConfirmAsync(preparation.Match, true, f.Ports, () => f.Owns, default);
        Assert.Equal("not_sent", outcome.State);
        Assert.Equal("review_changed", outcome.Reason);
        Assert.Equal(2, f.PairReads);
        Assert.Equal(0, f.Sends);
    }

    [Theory]
    [InlineData("no-capability", "unsupported", 0)]
    [InlineData("legacy-readback", "unsupported", 0)]
    [InlineData("future-readback", "unsupported", 0)]
    [InlineData("active-pin-absent", "unavailable", 0)]
    [InlineData("inactive-pin-present", "unavailable", 0)]
    [InlineData("no-job", "review_changed", 0)]
    [InlineData("other-quality-invocation", "review_changed", 0)]
    [InlineData("no-performance-stage", "review_changed", 0)]
    [InlineData("other-core", "review_changed", 0)]
    [InlineData("retired", "unavailable", 1)]
    [InlineData("no-winner", "no_winner", 1)]
    [InlineData("no-winner-other-pin", "unavailable", 1)]
    [InlineData("no-winner-unbound", "unavailable", 1)]
    [InlineData("no-winner-changed-reference", "review_changed", 1)]
    [InlineData("no-winner-other-interpretation", "unavailable", 1)]
    [InlineData("no-winner-new-manual-pin", "unavailable", 1)]
    [InlineData("comparison-unavailable", "unavailable", 1)]
    [InlineData("not-a-proof", "unavailable", 1)]
    [InlineData("no-speed", "unavailable", 1)]
    [InlineData("wrong-publisher", "unavailable", 1)]
    [InlineData("wrong-purpose", "unavailable", 1)]
    [InlineData("unauthorized-reply", "unavailable", 1)]
    public async Task NoReviewOrDispatchFromUnqualifiedOrRetiredPreparation(string mode, string expected, int reads)
    {
        var f = new Fixture();
        switch (mode)
        {
            case "no-capability": f.Protocol = null; break;
            case "legacy-readback": f.Recommendation = Ready() with { ExactReadbackProtocol = null }; break;
            case "future-readback": f.Recommendation = Ready() with { ExactReadbackProtocol = "future" }; break;
            case "active-pin-absent": f.Recommendation = Ready() with { State = "Active", ActiveCandidateKey = Candidate,
                ActiveManagedFileName = "same.gguf", ActiveRevision = Revision }; break;
            case "inactive-pin-present": f.Recommendation = Ready() with { ActivePublisherPin = new(Digest, 1024) }; break;
            case "no-job": f.Status.JobId = "replacement"; break;
            case "other-quality-invocation": f.Status.QualityInvocationId = new('b', 32); break;
            case "no-performance-stage": f.Status.PerformanceStatus = null; break;
            case "other-core": f.Observed = Peer with { ProcessId = 77 }; break;
            case "retired": f.DuringRead = () => f.Owns = false; break;
            case "no-winner":
            case "no-winner-other-pin":
            case "no-winner-unbound":
            case "no-winner-changed-reference":
            case "no-winner-other-interpretation":
            case "no-winner-new-manual-pin":
                f.Comparison = Pair() with { Disposition = "NoWinner",
                    ReasonCode = "candidate_does_not_meet_reference_margin",
                    Interpretation = "no_candidate_recommendation",
                    RecommendationProofStatus = null, RecommendationProofWitness = null };
                if (mode == "no-winner-other-pin")
                    f.Comparison = f.Comparison with { ReviewedPublisherPin = new(new string('3', 64), 1024) };
                if (mode == "no-winner-unbound") f.Comparison = f.Comparison with { ReviewedPublisherPin = null };
                if (mode == "no-winner-changed-reference")
                    f.DuringRead = () => f.Recommendation = Ready() with { Generation = 20 };
                if (mode == "no-winner-other-interpretation")
                    f.Comparison = f.Comparison with { Interpretation = "configured_policy_margin_met_requires_human_review" };
                if (mode == "no-winner-new-manual-pin")
                    f.Comparison = f.Comparison with { ManualPinReason = "manual_pin_scoped" };
                break;
            case "comparison-unavailable": f.Comparison = Pair() with { Disposition = "NoWinner",
                ReasonCode = "policy_not_configured" }; break;
            case "not-a-proof": f.Comparison = Pair() with { RecommendationProofStatus = "unavailable" }; break;
            case "no-speed": f.Comparison = Pair() with { DecodeSpeed = null }; break;
            case "wrong-publisher": f.Comparison = Pair() with { ReviewedPublisherPin = new(new string('3', 64), 1024) }; break;
            case "wrong-purpose": f.Comparison = Pair() with { Capability = CandidateEvaluationScope.ChatInstructionFollowingCapability }; break;
            case "unauthorized-reply": f.Comparison = Pair() with { RoutingChanged = true }; break;
        }
        var flow = new SimpleManualAdoptionReview(Completed);
        var preparation = await flow.PrepareAsync(f.Ports, () => f.Owns, default);
        Assert.Null(preparation.Match);
        Assert.Equal(expected, preparation.Reason);
        Assert.Equal(reads, f.PairReads);
        Assert.Equal(0, f.Sends);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("reference")]
    [InlineData("digest")]
    [InlineData("generation")]
    [InlineData("peer")]
    [InlineData("expired")]
    [InlineData("retired")]
    public async Task ConfirmationDoesNotCarryForwardAfterTheExactReviewedInputsChange(string change)
    {
        var f = new Fixture();
        var flow = new SimpleManualAdoptionReview(Completed);
        var review = Assert.IsType<SimpleManualAdoptionReview.Review>(
            (await flow.PrepareAsync(f.Ports, () => f.Owns, default)).Match);
        switch (change)
        {
            case "reference": f.Comparison = Pair() with { RecommendationProofWitness = Witness with { ReferenceManagedFileName = "other.gguf" } }; break;
            case "digest": f.Comparison = Pair() with { RecommendationProofWitness = Witness with { ProofSha256 = new('4', 64) } }; break;
            case "generation": f.Recommendation = Ready() with { Generation = 20 }; break;
            case "peer": f.Observed = Peer with { ProcessId = 57 }; break;
            case "expired": f.Now = Clock.AddMinutes(3); break;
            case "retired": f.DuringRead = () => f.Owns = false; break;
        }
        var outcome = await flow.ConfirmAsync(review, change != "cancel", f.Ports, () => f.Owns, default);
        Assert.Equal("not_sent", outcome.State);
        Assert.Equal(0, f.Sends);
    }

    [Theory]
    [InlineData("already-expired", false)]
    [InlineData("expires-during-final-checks", false)]
    [InlineData("clock-regresses-during-final-checks", false)]
    [InlineData("exact-boundary", true)]
    public async Task Preparation_requires_fresh_pair_evidence_until_positive_review_is_ready(string timing, bool ready)
    {
        var f = new Fixture { Now = Clock.AddSeconds(119) };
        if (timing == "already-expired") f.Now = Clock.AddMinutes(2).AddTicks(1);
        int reads = 0;
        f.DuringRecommendationRead = () =>
        {
            if (++reads != 2) return;
            f.Now = timing switch
            {
                "clock-regresses-during-final-checks" => Clock.AddSeconds(118),
                "expires-during-final-checks" => Clock.AddMinutes(2).AddTicks(1),
                _ => Clock.AddMinutes(2)
            };
        };
        var flow = new SimpleManualAdoptionReview(Completed);
        var result = await flow.PrepareAsync(f.Ports, () => f.Owns, default);
        Assert.Equal(ready, result.Match is not null);
        Assert.Equal(ready ? "review_ready" : "review_expired", result.Reason);
        Assert.Equal(timing == "already-expired" ? 1 : 2, reads);
        Assert.Equal(0, f.Sends);
    }

    [Theory]
    [InlineData("boundary", true)]
    [InlineData("expired-during-read", false)]
    [InlineData("clock-regressed-during-read", false)]
    [InlineData("non-utc-after-read", false)]
    public async Task Refreshing_unchanged_proof_cannot_renew_the_original_deadline(string change, bool sends)
    {
        var f = new Fixture();
        var flow = new SimpleManualAdoptionReview(Completed);
        var review = Assert.IsType<SimpleManualAdoptionReview.Review>(
            (await flow.PrepareAsync(f.Ports, () => f.Owns, default)).Match);
        f.Now = Clock.AddSeconds(119);
        f.DuringRead = () =>
        {
            f.Now = change switch
            {
                "expired-during-read" => Clock.AddMinutes(2).AddTicks(1),
                "clock-regressed-during-read" => Clock.AddSeconds(118),
                "non-utc-after-read" => Clock.AddMinutes(2).ToOffset(TimeSpan.FromHours(1)),
                _ => Clock.AddMinutes(2)
            };
            // Return an otherwise equivalent proof checked anew while the
            // original owner's confirmation remains tied to the old display.
            f.Comparison = Pair() with { DecodeSpeed = Pair().DecodeSpeed! with { VerifiedUtc = f.Now.ToUniversalTime() } };
        };
        f.DuringSend = () => f.Recommendation = Ready() with { Generation = 21, State = "Active",
            ActiveCandidateKey = Candidate, ActiveManagedFileName = "candidate.gguf", ActiveRevision = Revision,
            ActivePublisherPin = new(Digest, 1024) };
        var outcome = await flow.ConfirmAsync(review, true, f.Ports, () => f.Owns, default);
        Assert.Equal(2, f.PairReads);
        Assert.Equal(sends ? 1 : 0, f.Sends);
        Assert.Equal(sends ? "committed" : "not_sent", outcome.State);
        Assert.Equal(sends ? null : "review_expired", outcome.Reason);
    }

    [Theory]
    [InlineData("exact", "committed")]
    [InlineData("wrong-observed-incumbent", "unknown")]
    [InlineData("wrong-digest", "unknown")]
    [InlineData("wrong-size", "unknown")]
    [InlineData("missing-pin", "unknown")]
    [InlineData("unsupported-post-status", "unknown")]
    [InlineData("uncertain-response", "unknown")]
    [InlineData("retired-during-send", "unknown")]
    [InlineData("same-pin-wrong-proof", "unknown")]
    [InlineData("old-core-unavailable-proof-read", "unknown")]
    [InlineData("retired-during-proof-read", "unknown")]
    [InlineData("replacement-core-during-proof-read", "unknown")]
    [InlineData("clock-rollback-during-proof-read", "unknown")]
    [InlineData("expiration-during-proof-read", "unknown")]
    public async Task OneConfirmedRequestAndNoRetryEvenWhenEvidenceAfterDispatchIsUncertain(string mode, string expected)
    {
        var f = new Fixture();
        var flow = new SimpleManualAdoptionReview(Completed);
        var review = Assert.IsType<SimpleManualAdoptionReview.Review>(
            (await flow.PrepareAsync(f.Ports, () => f.Owns, default)).Match);
        f.Unknown = mode == "uncertain-response";
        f.Stored = mode != "same-pin-wrong-proof";
        f.StoredReadFails = mode == "old-core-unavailable-proof-read";
        f.DuringStoredRead = () =>
        {
            if (mode == "retired-during-proof-read") f.Owns = false;
            if (mode == "replacement-core-during-proof-read") f.Observed = Peer with { ProcessId = 77 };
            if (mode == "clock-rollback-during-proof-read") f.Now = f.Now.AddTicks(-1);
            if (mode == "expiration-during-proof-read") f.Now = f.Now.AddMinutes(15).AddTicks(1);
        };
        f.DuringSend = () =>
        {
            if (mode == "retired-during-send") f.Owns = false;
            f.Recommendation = Ready() with { Generation = 21, State = "Active",
                ActiveCandidateKey = mode == "wrong-observed-incumbent" ? new string('7', 64) : Candidate,
                ActiveManagedFileName = "candidate.gguf", ActiveRevision = Revision,
                ExactReadbackProtocol = mode == "unsupported-post-status" ? null : CandidateRecommendationStatusResponse.ExactReadbackProtocolV1,
                ActivePublisherPin = mode switch
                {
                    "missing-pin" => null,
                    "wrong-digest" => new(new string('3', 64), 1024),
                    "wrong-size" => new(Digest, 2024),
                    _ => new(Digest, 1024)
                } };
        };
        // A new pair verification time may attest identical historical evidence.
        f.Now = Clock.AddSeconds(5);
        f.Comparison = Pair() with { DecodeSpeed = Pair().DecodeSpeed! with { VerifiedUtc = f.Now } };
        Assert.Equal(expected, (await flow.ConfirmAsync(review, true, f.Ports, () => f.Owns, default)).State);
        Assert.Equal("not_sent", (await flow.ConfirmAsync(review, true, f.Ports, () => f.Owns, default)).State);
        Assert.Equal(1, f.Sends);
        Assert.Equal(mode is "exact" or "same-pin-wrong-proof" or "old-core-unavailable-proof-read"
            or "retired-during-proof-read" or "replacement-core-during-proof-read"
            or "clock-rollback-during-proof-read" or "expiration-during-proof-read" ? 1 : 0, f.StoredReads);
    }

    [Theory]
    [InlineData("first-winner", "challenger_load_failed", "restored")]
    [InlineData("active-predecessor", "challenger_unhealthy", "restored")]
    [InlineData("active-predecessor", "challenger_not_admissible", "restored")]
    [InlineData("same-generation", "challenger_load_failed", "unknown")]
    [InlineData("later-stock", "challenger_load_failed", "unknown")]
    [InlineData("pending", "challenger_load_failed", "unknown")]
    [InlineData("changed-active", "challenger_load_failed", "unknown")]
    [InlineData("replacement-core", "challenger_load_failed", "unknown")]
    [InlineData("retired-in-read", "challenger_load_failed", "unknown")]
    [InlineData("not-restored", "challenger_load_failed", "unknown")]
    [InlineData("runtime-stopped", "challenger_load_failed", "unknown")]
    [InlineData("active-predecessor", "challenger_load_failed_pending_abort_failed", "unknown")]
    [InlineData("active-predecessor", "rolled_back", "unknown")]
    public async Task KnownRestorationRequiresExactFailureAndUnchangedOwnedPredecessor(string mode, string reason, string outcome)
    {
        var f = new Fixture();
        if (mode is "active-predecessor" or "changed-active")
            f.Recommendation = Ready() with
            {
                State = "Active", ActiveCandidateKey = Witness.ReferenceCandidateKey,
                ActiveManagedFileName = Witness.ReferenceManagedFileName, ActiveRevision = Witness.ReferenceRevision,
                PromotedUtc = Clock.AddDays(-1).UtcDateTime,
                ActivePublisherPin = Witness.ReferencePublisherPin
            };
        var prior = f.Recommendation;
        var flow = new SimpleManualAdoptionReview(Completed);
        var review = Assert.IsType<SimpleManualAdoptionReview.Review>(
            (await flow.PrepareAsync(f.Ports, () => f.Owns, default)).Match);
        var transcript = new CandidateRecommendationTransitionResponse(
            mode == "runtime-stopped" ? "FailedRuntimeStopped" : "FailedRestored", reason, "fixture",
            mode == "same-generation" ? prior.Generation : prior.Generation + 2,
            mode is not ("not-restored" or "runtime-stopped"));
        f.ReturnReceipt = transcript;
        f.DuringSend = () =>
        {
            f.Recommendation = prior with { Generation = mode == "later-stock" ? 22 : 21 };
            if (mode == "pending") f.Recommendation = f.Recommendation with { State = "Pending" };
            if (mode == "changed-active") f.Recommendation = f.Recommendation with { ActiveCandidateKey = Candidate };
            if (mode == "replacement-core") f.Observed = Peer with { ProcessId = 77 };
            if (mode == "retired-in-read") f.DuringRecommendationRead = () => f.Owns = false;
        };
        var result = await flow.ConfirmAsync(review, true, f.Ports, () => f.Owns, default);
        Assert.Equal(outcome, result.State);
        Assert.Equal(outcome == "restored" ? reason : null, result.Reason);
        Assert.Equal("not_sent", (await flow.ConfirmAsync(review, true, f.Ports, () => f.Owns, default)).State);
        Assert.Equal(1, f.Sends);
    }

    [Fact]
    public void Windows_validation_dialog_has_no_dispatch_or_file_or_clipboard_side_effect()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.SimpleManualAdoption.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !System.IO.File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = System.IO.File.ReadAllText(Path.Combine(root.FullName, relative));
        int action = view.IndexOf("            if (validationOnly)\n", StringComparison.Ordinal);
        int adoption = view.IndexOf("            var models = new TextBlock", StringComparison.Ordinal);
        Assert.True(action > 0 && adoption > action);
        string readOnly = view[action..adoption];
        Assert.Contains("!Current() || workflow.CreateWindowsValidationInput", readOnly);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", readOnly);
        Assert.Contains("await validation.ShowAsync", readOnly);
        Assert.DoesNotContain("PrimaryButtonText", readOnly);
        Assert.DoesNotContain("ConfirmAsync", readOnly);
        Assert.DoesNotContain("Clipboard.", readOnly);
        Assert.DoesNotContain("WriteAll", readOnly);
        Assert.Contains("if (validationOnly) throw", view);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("expired", false)]
    [InlineData("future", false)]
    [InlineData("credential-like-id", false)]
    [InlineData("publisher-path-rebound", false)]
    [InlineData("local-path-leaf", false)]
    [InlineData("incumbent-private-path", false)]
    [InlineData("no-winner", false)]
    [InlineData("stale-core", false)]
    [InlineData("missing-witness", false)]
    public async Task Windows_validation_input_is_only_exact_public_identity_not_result_or_authority(string scenario, bool allowed)
    {
        const string repository = "fixture/candidate";
        const string publisherFile = "published/candidate.gguf";
        string canonicalKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"huggingface\n{repository}\n{Revision}\n{publisherFile}"))).ToLowerInvariant();
        string key = scenario == "credential-like-id" ? Candidate : canonicalKey;
        var target = File.File with
        {
            CandidateKey = key, RepoFilePath = scenario == "publisher-path-rebound" ? "other/candidate.gguf" : publisherFile,
            LocalFile = File.File.LocalFile with
            {
                FilePath = "private-fixture-only/should-never-export.gguf",
                FileName = scenario == "local-path-leaf" ? "substitute.gguf" : "candidate.gguf"
            }
        };
        var file = File with { File = target };
        var receipt = Receipt with { CandidateKey = key, ReviewedCandidate = file };
        var completed = Completed with { Receipt = receipt, File = file };
        var flow = new SimpleManualAdoptionReview(completed);
        var f = new Fixture();
        var witness = scenario == "incumbent-private-path" ? Witness with { ReferenceManagedFileName = "private/incumbent.gguf" } : Witness;
        var ports = f.Ports with
        {
            ReadJob = (_, _, _) => { var status = JobStatus(); status.CandidateKey = key; return Task.FromResult(status); },
            ReadPair = (_, _, _) =>
            {
                if (scenario == "stale-core") f.Observed = Peer with { ProcessId = 99 };
                var pair = Pair() with { RecommendationProofWitness = scenario == "missing-witness" ? null : witness };
                return Task.FromResult(scenario == "no-winner" ? pair with { Disposition = "NoWinner" } : pair);
            }
        };
        var prepared = await flow.PrepareAsync(ports, () => f.Owns, default);
        DateTimeOffset now = scenario switch
        { "expired" => Clock.AddMinutes(2).AddTicks(1), "future" => Clock.AddTicks(-1), _ => Clock };
        string? input = prepared.Match is { } exact ? flow.CreateWindowsValidationInput(exact, now) : null;
        Assert.Equal(0, f.Sends);
        if (!allowed) { Assert.Null(input); return; }
        using var json = System.Text.Json.JsonDocument.Parse(input!);
        Assert.Equal(14, json.RootElement.EnumerateObject().Count());
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(canonicalKey, json.RootElement.GetProperty("candidateKey").GetString());
        Assert.Equal(publisherFile, json.RootElement.GetProperty("publisherFile").GetString());
        Assert.Equal(Clock, json.RootElement.GetProperty("issuedUtc").GetDateTimeOffset());
        Assert.Equal(512, json.RootElement.GetProperty("referenceSizeBytes").GetInt64());
        Assert.DoesNotContain("private-fixture", input);
        Assert.DoesNotContain(Witness.ProofSha256, input);
        Assert.DoesNotContain("performance", input);
        Assert.DoesNotContain("token", input);
        Assert.DoesNotContain("outcome", input);
        Assert.DoesNotContain("localhost", input);
    }

}
