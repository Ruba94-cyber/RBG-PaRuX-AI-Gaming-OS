using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RecommendationTransitionNoticeTests
{
    [Fact]
    public void Exact_committed_review_gets_confirmation_without_status_read()
    {
        Assert.Equal("Recommendation updated.", Build(new("Committed", "committed", "", 12, null)));
        Assert.StartsWith("Raccomandazione rimossa.", Build(
            new("Committed", "recommendation_withdrawn", "", 11, null), withdrawal: true, italian: true));
    }

    [Theory]
    [InlineData("Pending", "A change is pending")]
    [InlineData("Active", "does not confirm this request")]
    [InlineData("None", "does not confirm this request")]
    [InlineData("Historical", "does not confirm this request")]
    [InlineData("NewState", "state is unavailable")]
    [InlineData(null, "state is unavailable")]
    public void Lost_reply_stays_unconfirmed_after_any_passive_status(string? state, string expected)
    {
        string notice = Build(null, state is null ? null : Status(state));
        Assert.StartsWith("Outcome not confirmed.", notice);
        Assert.Contains(expected, notice);
        Assert.DoesNotContain("try again", notice, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nothing", notice, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Explicit_precommit_refusal_uses_the_actual_core_reason_not_wire_prose()
    {
        string notice = Build(new("Refused", "promotion_reviewed_pin_changed", "Unexpected wire message.", 10, null));
        Assert.Contains("no longer matches", notice);
        Assert.DoesNotContain("Unexpected", notice);
    }

    [Theory]
    [InlineData("Pending", "committed", 12)]
    [InlineData("Committed", "committed", 11)]
    [InlineData("Committed", "other", 12)]
    [InlineData("Refused", "committed", 10)]
    [InlineData("Refused", "", 10)]
    [InlineData("Refused", "promotion_reviewed_pin_changed", 11)]
    [InlineData("Refused", "stale_generation", 11)]
    [InlineData("Refused", "store_unreadable", 10)]
    [InlineData("Refused", "gaming_active_pending_abort_failed", 11)]
    [InlineData("FailedRuntimeStopped", "gaming_active_pending_abort_failed", 11)]
    public void Contradictory_or_legacy_receipt_never_claims_success(string outcome, string code, long generation)
    {
        Assert.StartsWith("Outcome not confirmed.", Build(new(outcome, code, "", generation, null), Status("Active")));
    }

    [Theory]
    [InlineData(200, "Committed", "committed", null, true)]
    [InlineData(409, "Committed", "committed", null, false)]
    [InlineData(200, "Refused", "intent_rejected", null, false)]
    [InlineData(409, "Refused", "intent_rejected", null, true)]
    [InlineData(400, "Refused", "consent_required", null, true)]
    [InlineData(503, "Refused", "store_unreadable", null, true)]
    [InlineData(409, "Refused", "store_unreadable", null, false)]
    [InlineData(409, "FailedRestored", "commit_rejected", true, true)]
    [InlineData(503, "FailedRestored", "commit_rejected", true, false)]
    [InlineData(503, "FailedRestored", "gaming_active", true, true)]
    [InlineData(503, "FailedRestored", "server_stopping", true, true)]
    [InlineData(503, "FailedRuntimeStopped", "commit_rejected", false, true)]
    public void Wire_http_status_cannot_contradict_the_typed_outcome(int http, string outcome, string code, bool? restored, bool expected) =>
        Assert.Equal(expected, RecommendationTransitionNotice.MatchesHttpOutcome(http, new(outcome, code, "", 12, restored)));

    [Fact]
    public void Uncertain_withdrawal_store_failure_and_failed_abort_stay_pending_without_claims()
    {
        foreach (var receipt in new CandidateRecommendationTransitionResponse[]
            { new("Refused", "store_unreadable", "", 10, null),
              new("Refused", "cancelled_before_load_pending_abort_failed", "", 11, null),
              new("FailedRuntimeStopped", "cancelled_pending_abort_failed", "", 11, false) })
        {
            string notice = Build(receipt, Status("Pending"), withdrawal: true);
            Assert.StartsWith("Outcome not confirmed.", notice);
            Assert.Contains("A change is pending", notice);
        }
    }

    private static string Build(CandidateRecommendationTransitionResponse? receipt,
        CandidateRecommendationStatusResponse? status = null, bool withdrawal = false, bool italian = false) =>
        RecommendationTransitionNotice.Build(receipt, status, 10, withdrawal, italian, code => code);

    private static CandidateRecommendationStatusResponse Status(string state) =>
        new(12, state, null, null, null, null, false, false, null, null, false, false, false);
}
