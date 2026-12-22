using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePairPositivePublicationTests
{
    private static readonly string PathA = Path.Combine(Path.GetTempPath(), "fixture-a.gguf");
    private static readonly string PathB = Path.Combine(Path.GetTempPath(), "fixture-b.gguf");
    private static readonly string Hash = new('1', 64);
    private static readonly CandidateProofIdentity Reference = new("fixture", "reference",
        "fixture/reference", new('a', 40), "weights/fixture-a.gguf", "https://example.test/fixture",
        "fixture-a.gguf", 17L, Hash);

    [Fact]
    public void Exact_positive_and_independent_negative_retain_only_their_existing_authority()
    {
        var fixture = new Fixture();
        Assert.Same(fixture.Positive, fixture.Publish());
        Assert.False(fixture.Positive.PromotionPerformed);
        Assert.True(fixture.Positive.RequiresHumanReview);

        var negative = fixture.Negative with { DecodeSpeed = null, ReasonCode = "evidence_unavailable" };
        fixture.Owns = false;
        int reads = fixture.LiveChecks;
        Assert.Same(negative, fixture.Publish(negative));
        Assert.Same(fixture.Positive, fixture.Publish(legacy: true));
        Assert.Equal(reads, fixture.LiveChecks);
    }

    [Theory]
    [InlineData("none", "candidate_does_not_meet_reference_margin", true)]
    [InlineData("launcher_replaced", "active_runtime_changed_during_comparison", false)]
    [InlineData("same_path_new_process", "active_runtime_changed_during_comparison", false)]
    [InlineData("gaming_cycle", "gaming_active", false)]
    [InlineData("ledger_changed", "comparison_evidence_changed_during_comparison", false)]
    [InlineData("reference_pin_changed", "active_runtime_changed_during_comparison", false)]
    [InlineData("missing_reference", "active_runtime_changed_during_comparison", false)]
    public async Task Measured_refusal_retains_speed_only_for_the_exact_reviewed_launch_and_ledger(
        string transition, string expected, bool stillMeasured)
    {
        var fixture = new Fixture();
        var lastExistingAwait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CandidateUtilityComparisonResponse> publication = CompleteAfterAwait();
        Assert.False(publication.IsCompleted);
        switch (transition)
        {
            case "launcher_replaced": fixture.CurrentLaunch = Launch(PathB, 9); break;
            case "same_path_new_process": fixture.CurrentLaunch = Launch(PathA, 10); break;
            case "gaming_cycle": fixture.GamingRetired = true; break;
            case "ledger_changed": fixture.Evidence = false; break;
            case "reference_pin_changed": fixture.ReferenceCurrent = false; break;
            case "missing_reference": fixture.Verified = null; break;
        }
        lastExistingAwait.SetResult();

        CandidateUtilityComparisonResponse response = await publication;
        Assert.Equal("NoWinner", response.Disposition);
        Assert.Equal(expected, response.ReasonCode);
        Assert.Equal(stillMeasured, response.DecodeSpeed is not null);
        Assert.Null(response.RecommendationProofWitness);
        Assert.False(response.IsRecommendation || response.PromotionPerformed || response.RoutingChanged);
        Assert.True(response.RequiresHumanReview);

        async Task<CandidateUtilityComparisonResponse> CompleteAfterAwait()
        {
            await lastExistingAwait.Task;
            return fixture.Publish(fixture.Negative);
        }
    }

    [Theory]
    [InlineData("missing_comparison_witness", "active_runtime_changed_during_comparison")]
    [InlineData("replaced_witness", "active_runtime_changed_during_comparison")]
    [InlineData("wrong_runtime_configuration", "active_runtime_changed_during_comparison")]
    [InlineData("changed_reference_pin", "active_runtime_changed_during_comparison")]
    [InlineData("retired_live_byte_proof", "active_runtime_changed_during_comparison")]
    [InlineData("different_process", "active_runtime_changed_during_comparison")]
    [InlineData("returned_to_same_model", "active_runtime_changed_during_comparison")]
    [InlineData("changed_during_byte_check", "active_runtime_changed_during_comparison")]
    [InlineData("routing_epoch", "comparison_environment_changed_during_comparison")]
    [InlineData("gaming_active", "gaming_active")]
    [InlineData("retired_gaming_epoch", "gaming_active")]
    [InlineData("retired_policy", "comparison_policy_changed_during_comparison")]
    [InlineData("retired_challenger", "comparison_reviewed_pin_changed")]
    [InlineData("retired_ledger", "comparison_evidence_changed_during_comparison")]
    [InlineData("challenger_retired_while_reading_ledger", "comparison_reviewed_pin_changed")]
    [InlineData("reference_retired_while_reading_ledger", "active_runtime_changed_during_comparison")]
    [InlineData("retired_review", "comparison_scope_changed")]
    public async Task Evaluation_retired_while_awaiting_cannot_publish_margin_speed_or_proof(string change, string expected)
    {
        var fixture = new Fixture();
        var lastExistingAwait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CandidateUtilityComparisonResponse> publication = CompleteAfterAwait();
        Assert.False(publication.IsCompleted);
        switch (change)
        {
            case "missing_comparison_witness": fixture.Verified = null; break;
            case "replaced_witness": fixture.Verified = Reference with { LocalSha256 = new('2', 64) }; break;
            case "wrong_runtime_configuration": fixture.Configuration = "different"; break;
            case "changed_reference_pin": fixture.ReferenceCurrent = false; break;
            case "retired_live_byte_proof": fixture.Live = false; break;
            case "different_process": fixture.CurrentLaunch = Launch(PathB, 9); break;
            case "returned_to_same_model":
                fixture.CurrentLaunch = Launch(PathB, 9);
                fixture.CurrentLaunch = Launch(PathA, 8);
                break;
            case "changed_during_byte_check": fixture.DuringLiveCheck = () => fixture.CurrentLaunch = Launch(PathA, 8); break;
            case "routing_epoch": fixture.RoutingRevision += 2; break;
            case "gaming_active": fixture.Gaming = true; break;
            case "retired_gaming_epoch": fixture.GamingRetired = true; break;
            case "retired_policy": fixture.Policy = false; break;
            case "retired_challenger": fixture.Challenger = false; break;
            case "retired_ledger": fixture.Evidence = false; break;
            case "challenger_retired_while_reading_ledger": fixture.DuringEvidenceCheck = () => fixture.Challenger = false; break;
            case "reference_retired_while_reading_ledger": fixture.DuringEvidenceCheck = () => fixture.ReferenceCurrent = false; break;
            case "retired_review": fixture.Owns = false; break;
        }
        lastExistingAwait.SetResult();

        CandidateUtilityComparisonResponse refused = await publication;
        Assert.Equal("NoWinner", refused.Disposition);
        Assert.Equal(expected, refused.ReasonCode);
        Assert.Null(refused.ReviewedPublisherPin);
        Assert.Null(refused.DecodeSpeed);
        Assert.Null(refused.RecommendationProofWitness);
        Assert.Null(refused.RecommendationProofStatus);
        Assert.Null(refused.EvidenceRecovery);
        Assert.Null(refused.ManualPinReason);
        Assert.True(refused.RequiresHumanReview);
        Assert.False(refused.IsRecommendation || refused.PromotionPerformed || refused.RoutingChanged);
        return;

        async Task<CandidateUtilityComparisonResponse> CompleteAfterAwait()
        {
            await lastExistingAwait.Task;
            return fixture.Publish();
        }
    }

    [Fact]
    public void A_cancellation_cannot_be_replaced_by_a_positive_observation()
    {
        var fixture = new Fixture();
        Assert.ThrowsAny<OperationCanceledException>(() => fixture.Publish(ct: new(true)));
        Assert.Equal(0, fixture.LiveChecks);
    }

    private static TextLaunchBinding Launch(string path, int pid) => new(
        new ExpectedPeerIdentity(pid, 10, Path.Combine(Path.GetTempPath(), "fixture-runtime")),
        TextLaunchDescriptor.Create("text-cuda", ["--model", path, "--ctx-size", "4096"],
            new Dictionary<string, string>()).Descriptor!);

    private sealed class Fixture : IActiveTextModelIdentitySource
    {
        private readonly CandidatePairPositivePublication.Scope _scope;
        internal readonly CandidateUtilityComparisonResponse Positive;
        internal CandidateUtilityComparisonResponse Negative => Positive with
        {
            Disposition = "NoWinner", ReasonCode = "candidate_does_not_meet_reference_margin",
            RecommendationProofWitness = null, RecommendationProofStatus = null, EvidenceRecovery = null
        };

        internal CandidateProofIdentity? Verified = Reference;
        internal TextLaunchBinding? CurrentLaunch = Launch(PathA, 8);
        internal bool Gaming, GamingRetired, Policy = true, Challenger = true, ReferenceCurrent = true,
            Live = true, Owns = true, Evidence = true;
        internal long RoutingRevision = 3;
        internal string Configuration;
        internal Action? DuringLiveCheck, DuringEvidenceCheck;
        internal int LiveChecks;

        internal Fixture()
        {
            _scope = new(CurrentLaunch, RoutingRevision, () => GamingRetired);
            Configuration = CurrentLaunch!.Descriptor!.Fingerprint;
            var pin = new CandidateUtilityReviewedPublisherPin(Hash, 17);
            Positive = new("CandidateMeetsReferenceMargin", "met", "general_chat", true, false, false, false,
                "requires_human_review", "fixture", new("candidate_faster", 100, 50,
                    DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch))
            {
                ReviewedPublisherPin = pin,
                RecommendationProofStatus = "available",
                RecommendationProofWitness = new(Hash, Reference.CandidateKey, Reference.ManagedFileName, Reference.Revision, pin),
                EvidenceRecovery = new("incumbent", "quality")
            };
        }

        internal CandidateUtilityComparisonResponse Publish(CandidateUtilityComparisonResponse? response = null,
            bool legacy = false, CancellationToken ct = default) =>
            CandidatePairPositivePublication.AtPublication(response ?? Positive, legacy ? null : _scope,
                Reference, Verified, PathA, Configuration, () => CurrentLaunch, () => RoutingRevision,
                () => Gaming, () => Owns, () => Policy, () => Challenger,
                value => value == Reference && ReferenceCurrent, () =>
                {
                    DuringEvidenceCheck?.Invoke();
                    return Evidence;
                }, this, ct);

        public Task<(bool Healthy, string? ActivePath)> ReadAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The final fence never adds a new runtime status read.");

        public bool IsSameLiveModel(string activePath, string expectedSha256, bool healthy)
        {
            LiveChecks++;
            DuringLiveCheck?.Invoke();
            return healthy && activePath == PathA && expectedSha256 == Hash && Live;
        }
    }
}
