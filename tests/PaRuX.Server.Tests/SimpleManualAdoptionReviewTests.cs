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

    private sealed class Fixture
    {
        internal WorkflowQueueIdentity? Observed = Peer;
        internal string? Protocol = ReviewedProofPromotionRequest.ProtocolV1;
        internal CandidateEvaluationJobStatus Status = JobStatus();
        internal CandidateRecommendationStatusResponse Recommendation = Ready();
        internal CandidateUtilityComparisonResponse Comparison = Pair();
        internal DateTimeOffset Now = Clock;
        internal int PairReads, Sends;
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
            (peer, body, _) =>
            {
                Sends++;
                Assert.Equal(Peer, peer);
                Assert.Equal(new ReviewedProofPromotionRequest(ReviewedProofPromotionRequest.ProtocolV1, true, 19,
                    Candidate, "candidate.gguf", new(Revision, Digest, 1024), Witness), body);
                DuringSend?.Invoke();
                if (Unknown) throw new InvalidOperationException("inert uncertain transport");
                return Task.FromResult(ReturnReceipt ?? new CandidateRecommendationTransitionResponse("Committed", "committed", "fixture", 21, null));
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
    public async Task OneConfirmedRequestAndNoRetryEvenWhenEvidenceAfterDispatchIsUncertain(string mode, string expected)
    {
        var f = new Fixture();
        var flow = new SimpleManualAdoptionReview(Completed);
        var review = Assert.IsType<SimpleManualAdoptionReview.Review>(
            (await flow.PrepareAsync(f.Ports, () => f.Owns, default)).Match);
        f.Unknown = mode == "uncertain-response";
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

}
