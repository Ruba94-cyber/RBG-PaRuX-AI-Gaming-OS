using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RecommendationRollbackReviewTests
{
    private static readonly CandidateRecommendationRollbackTarget Previous =
        new(new string('b', 64), "earlier.gguf", new string('c', 40),
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new(new string('d', 64), 1234));

    private static CandidateRecommendationStatusResponse Status() =>
        new CandidateRecommendationStatusResponse(8, "Active", new string('a', 64), "current.gguf",
            new string('e', 40), Previous.PromotedUtc.AddDays(1), true, false, null, null, false, true, true)
        { PreviousTarget = Previous };

    [Fact]
    public void Exact_saved_target_can_be_reviewed_without_a_catalogue_row()
    {
        var review = Assert.IsType<RecommendationRollbackReview>(RecommendationRollbackReview.Capture(Status()));
        Assert.Equal(8L, review.Generation);
        Assert.Equal(Previous, review.Previous);
        string label = review.Describe(italian: false);
        Assert.Contains("earlier.gguf", label);
        Assert.Contains(Previous.Revision, label);
        Assert.DoesNotContain("current.gguf", label);
        Assert.DoesNotContain(Previous.PublisherPin.Sha256, label);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("legacy-without-target")]
    [InlineData("gaming")]
    [InlineData("manual")]
    [InlineData("stale-active-identity")]
    [InlineData("invalid-target-path")]
    [InlineData("invalid-pin")]
    [InlineData("same-target")]
    [InlineData("target-not-reported")]
    public void Unconfirmed_state_cannot_construct_a_rollback_review(string defect)
    {
        var status = Status();
        status = defect switch
        {
            "pending" => status with { State = "Pending" },
            "legacy-without-target" => status with { PreviousTarget = null },
            "gaming" => status with { GamingActive = true },
            "manual" => status with { ManualPinReason = "manual_scope" },
            "stale-active-identity" => status with { ActiveCandidateKey = new string('x', 64) },
            "invalid-target-path" => status with { PreviousTarget = Previous with { ManagedFileName = "folder/earlier.gguf" } },
            "invalid-pin" => status with { PreviousTarget = Previous with { PublisherPin = new("bad", 1234) } },
            "same-target" => status with { ActiveCandidateKey = Previous.CandidateKey },
            _ => status with { PreviousAvailable = false }
        };
        Assert.Null(RecommendationRollbackReview.Capture(status));
    }

    [Fact]
    public void Bound_review_is_not_legacy_generic_consent()
    {
        var request = RollbackCandidateRecommendationRequest.ForReviewedPrevious(8, Previous);
        Assert.True(request.ReviewedConfirmed);
        Assert.False(request.Confirmed);
        Assert.Equal(8L, request.ExpectedGeneration);
        Assert.Equal(Previous, request.ReviewedPrevious);
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("same-address-restart", false)]
    [InlineData("missing-peer", false)]
    [InlineData("different-generation", false)]
    [InlineData("different-target", false)]
    [InlineData("no-longer-allowed", false)]
    public void Exact_rollback_consent_requires_the_attested_status_and_peer(string change, bool confirmed)
    {
        var review = Assert.IsType<RecommendationRollbackReview>(RecommendationRollbackReview.Capture(Status()));
        var peer = new WorkflowQueueIdentity(new Uri("http://127.0.0.1:51123/"), "synthetic", 12, 30, 40, "fixture", "fixture");
        WorkflowQueueIdentity? observed = change == "same-address-restart" ? peer with { ProcessStartUtcTicks = 31 }
            : change == "missing-peer" ? null : peer;
        var current = change switch
        {
            "different-generation" => Status() with { Generation = 9 },
            "different-target" => Status() with { PreviousTarget = Previous with { ManagedFileName = "other.gguf" } },
            "no-longer-allowed" => Status() with { CanRollback = false },
            _ => Status()
        };
        Assert.Equal(confirmed, review.MatchesAttestedStatus(current, peer, observed));
    }

    [Fact]
    public void Dialog_review_retires_when_generation_or_exact_target_changes()
    {
        var status = Status();
        var before = RecommendationRollbackReview.Capture(status);
        Assert.NotEqual(before, RecommendationRollbackReview.Capture(status with { Generation = 9 }));
        Assert.NotEqual(before, RecommendationRollbackReview.Capture(status with
        {
            PreviousTarget = Previous with { PublisherPin = Previous.PublisherPin with { SizeBytes = 1235 } }
        }));
    }
}
