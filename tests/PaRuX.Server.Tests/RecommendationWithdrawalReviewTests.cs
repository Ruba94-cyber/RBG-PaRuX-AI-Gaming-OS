using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RecommendationWithdrawalReviewTests
{
    private static readonly DateTime Time = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string Key = new('a', 64);
    private static readonly string Revision = new('b', 40);
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://127.0.0.1:51123/"),
        "synthetic", 12, 30, 40, "fixture", "fixture");

    private static CandidateRecommendationStatusResponse Active() =>
        new(8, "Active", Key, "model.gguf", Revision, Time, true, false, null, null, false, true, true, CanWithdraw: true);

    private static CandidateRecommendationStatusResponse Historical() =>
        Active() with { State = "Historical", ActiveCandidateKey = null, ActiveManagedFileName = null,
            ActiveRevision = null, PromotedUtc = null, HistoricalWithdrawalTarget = new(Key, "model.gguf", Revision, Time) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shows_the_exact_current_or_historical_saved_artifact_without_changing_routes(bool historical)
    {
        var status = historical ? Historical() : Active();
        var review = Assert.IsType<RecommendationWithdrawalReview>(RecommendationWithdrawalReview.Capture(status));
        Assert.Equal(historical, review.Historical);
        Assert.Equal(8, review.Generation);
        Assert.Equal("model.gguf", review.ManagedFileName);
        Assert.Equal(Revision, review.Revision);
        Assert.True(review.MatchesAttestedStatus(status, Peer, Peer));
    }

    [Theory]
    [InlineData("state")]
    [InlineData("replaced-same-address")]
    [InlineData("missing-peer")]
    [InlineData("changed-authority")]
    [InlineData("generation")]
    [InlineData("candidate")]
    [InlineData("file")]
    [InlineData("revision")]
    [InlineData("promoted")]
    [InlineData("historical")]
    [InlineData("historical-missing")]
    [InlineData("unknown-file")]
    [InlineData("invalid-time")]
    [InlineData("conflicting-historical-target")]
    public void Retired_or_ambiguous_snapshots_cannot_inherit_consent(string change)
    {
        var snapshot = Active();
        var review = Assert.IsType<RecommendationWithdrawalReview>(RecommendationWithdrawalReview.Capture(snapshot));
        var status = change switch
        {
            "state" => snapshot with { State = "Pending" },
            "changed-authority" => snapshot with { WithdrawBlockCode = "withdraw_auto_enabled" },
            "generation" => snapshot with { Generation = 9 },
            "candidate" => snapshot with { ActiveCandidateKey = new string('e', 64) },
            "file" => snapshot with { ActiveManagedFileName = "different.gguf" },
            "revision" => snapshot with { ActiveRevision = new string('c', 40) },
            "promoted" => snapshot with { PromotedUtc = Time.AddMinutes(1) },
            "historical" => Historical(),
            "historical-missing" => Historical() with { HistoricalWithdrawalTarget = null },
            "unknown-file" => snapshot with { ActiveManagedFileName = "other/model.gguf" },
            "invalid-time" => snapshot with { PromotedUtc = DateTime.SpecifyKind(Time, DateTimeKind.Unspecified) },
            "conflicting-historical-target" => snapshot with { HistoricalWithdrawalTarget = Historical().HistoricalWithdrawalTarget },
            _ => snapshot
        };
        var observed = change == "replaced-same-address" ? Peer with { ProcessStartUtcTicks = 31 }
            : change == "missing-peer" ? null : Peer;
        Assert.False(review.MatchesAttestedStatus(status, Peer, observed));
    }

    [Fact]
    public void Withdraw_is_reviewed_once_on_the_same_core_and_never_reconciles_a_retired_visit()
    {
        static string Read(string relative)
        {
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
            Assert.NotNull(root);
            return File.ReadAllText(Path.Combine(root.FullName, relative)).ReplaceLineEndings("\n");
        }

        string view = Read("src/PaRuX.App/Views/ModelHubView.cs");
        string withdrawal = view[view.IndexOf("private async Task WithdrawRecommendationAsync(", StringComparison.Ordinal)
            ..view.IndexOf("private async Task RunRecommendationTransitionAsync(", StringComparison.Ordinal)];
        int attested = withdrawal.IndexOf("ReadReviewedCandidateRecommendationStatusAsync(reviewedCore", StringComparison.Ordinal);
        int consent = withdrawal.IndexOf("await ConfirmRecommendationTransitionAsync(confirm) || !IsCurrentReview()", StringComparison.Ordinal);
        int peer = withdrawal.IndexOf("TryReadReviewedCoreIdentity() != reviewedCore", StringComparison.Ordinal);
        int send = withdrawal.IndexOf("new WithdrawCandidateRecommendationRequest(reviewed.Generation, true), reviewedCore", StringComparison.Ordinal);
        Assert.True(attested >= 0 && attested < consent && consent < peer && peer < send);
        Assert.Contains("reviewed.ManagedFileName", withdrawal[attested..consent]);
        Assert.Contains("reviewed.Revision", withdrawal[attested..consent]);
        Assert.Contains("withdrawalVisitCurrent:", withdrawal);
        string client = Read("src/PaRuX.App/Services/ModelDownloadClient.cs");
        Assert.Contains("SendRecommendationTransitionAsync(\"/api/v1/models/candidate-recommendation/withdraw\", request, ct, reviewedCore)", client);
        string transition = view[view.IndexOf("private async Task RunRecommendationTransitionAsync(", StringComparison.Ordinal)
            ..view.IndexOf("private async Task IgnoreCandidateAsync(", StringComparison.Ordinal)];
        Assert.Contains("withdrawalVisitCurrent?.Invoke() == false", transition);
        Assert.Contains("showRollbackResult || candidateKey is null", transition);
        Assert.Equal(1, transition.Split("await send()", StringSplitOptions.None).Length - 1);

        string core = Read("src/PaRuX.Server/CandidateRecommendationEndpoints.cs");
        Assert.Contains("HistoricalWithdrawalTarget = state == \"Historical\" && withdrawPolicyBlock is null", core);
        Assert.Contains("active?.Proof.Challenger.Identity.CandidateKey", core);
    }
}
