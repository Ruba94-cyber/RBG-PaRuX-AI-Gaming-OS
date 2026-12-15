using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchHistoricalReceiptTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Exact_prior_receipt_reopens_from_the_local_journal_while_a_new_claim_is_live()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-research-historical-receipt-");
        try
        {
            var clock = new Clock();
            var approvals = new GoalResearchApprovalStore(Path.Combine(temp.FullName, "approvals"));
            string scheduleFolder = Path.Combine(temp.FullName, "schedules");
            var schedules = new GoalResearchScheduleStore(approvals, scheduleFolder, clock);
            var approval = approvals.Approve(new(new("public design research", ["one.example.com"], 4), 60, true));
            schedules.SetEnabled(approval.Revision, true);
            clock.Now = clock.Now.AddHours(1);
            Guid watched;
            using (var first = schedules.TryClaim(approval.Revision)!)
            {
                watched = first.Claim.RunId;
                Assert.True(first.TrySaveCollection(new([new("https://one.example.com/article", "Fixture", "Recorded excerpts", false, clock.Now)], 1, 0, 0, 0)));
            }
            clock.Now = clock.Now.AddHours(1);
            // Use a reopened journal to exercise the persisted exact claim and collection contract.
            schedules = new GoalResearchScheduleStore(approvals, scheduleFolder, clock);
            using var next = schedules.TryClaim(approval.Revision)!;
            var observed = GoalResearchScheduleView.Read(approvals, schedules, approval.Revision)!;
            Assert.True(observed.Overview.Running);
            Assert.Equal(next.Claim.RunId, observed.Overview.ActiveRunId);
            Assert.Null(observed.Overview.LastSettledRunId);
            Assert.Null(observed.Overview.LastOutcome);
            Assert.Equal(watched, observed.LastCollection?.RunId);

            var historical = GoalResearchSavedCollectionPresenter.PresentExactRunResult(approval, watched, observed, false);
            Assert.NotNull(historical);
            Assert.Contains("exact earlier run", historical.Value.Summary);
            Assert.Equal("Recorded excerpts", Assert.Single(historical.Value.Collection!.Result.Pages).Excerpt);
            Assert.Null(historical.Value.Draft);
            Assert.False(GoalResearchSavedCollectionPresenter.MayRequestStop(approval.Revision, watched, observed.Overview));
            Assert.Null(GoalResearchSavedCollectionPresenter.PresentExactRunResult(approval, next.Claim.RunId, observed, false));
        }
        finally { temp.Delete(recursive: true); }
    }
}
