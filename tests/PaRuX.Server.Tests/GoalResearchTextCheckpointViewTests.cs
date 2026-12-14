using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchTextCheckpointViewTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Paused_owner_can_see_saved_text_stage_without_any_pending_draft_content(bool social, bool stop)
    {
        var root = Directory.CreateTempSubdirectory("goal-text-checkpoint-fixture");
        try
        {
            var clock = new FixedClock();
            var approvals = new GoalResearchApprovalStore(Path.Combine(root.FullName, "approvals"));
            var directory = Path.Combine(root.FullName, "schedules");
            GoalResearchScheduleStore Open() => new(approvals, directory, clock);
            var store = Open();
            const string privateGoal = "Private local fixture";
            var recipe = new GoalResearchDraftRecipe(1, privateGoal, 2);
            if (social) recipe = recipe with { OutputFormat = ApproveGoalResearchDraftRequest.SocialPostFormat };
            var approval = approvals.ApproveDraft(new(new("public design research", ["one.example.com"], 4),
                60, true), recipe, true);
            string revision = approval.Revision;
            string phone = Guid.NewGuid().ToString("N");
            store.SetPhoneGrant(revision, phone, default, shareDraft: true);
            store.SetEnabled(revision, true);
            clock.Now = clock.Now.AddHours(1);

            const string quote = "A compact stand was tested on a desk.";
            var page = new GoalResearchPage("https://one.example.com/article", "Source", quote, false, clock.Now,
                new("2026-12-05", "date"));
            var batch = new GoalResearchBatchResult([page], 1, 0, 0, 0);
            var post = social ? new GoalResearchSocialPostView("Compare two stands", "Try an upright stand", "What would you test?") : null;
            const string idea = "A compact stand.";
            var draft = new GoalResearchDraft([new(1, quote)], [new(
                post is null ? idea : $"{post.Hook}\n{post.Body}\n{post.CallToAction}",
                "Demand is unknown.", [1], SocialPost: post)], "fixture.gguf", "fixture.gguf", false, false);

            Guid runId;
            using (var run = store.TryClaim(revision, allowLocalDraft: true)!)
            {
                runId = run.Claim.RunId;
                Assert.True(run.TryStageCollection(batch));
                Assert.True(run.TryStageExtraction(new(clock.Now, draft.Evidence, draft.ExtractionModel, false, null)));
                Assert.True(run.TryStageTextDraft(draft, clock.Now));
                store.SetEnabled(revision, false);
                Assert.True(run.TryParkForAvailability());
            }

            var reopened = Open();
            var owner = GoalResearchScheduleView.Read(approvals, reopened, revision)!;
            Assert.True(owner.Overview.WaitingToResume);
            Assert.False(owner.Overview.Enabled);
            Assert.Equal(runId, owner.Overview.ActiveRunId);
            Assert.Equal("text_draft_saved", owner.Overview.LastCompletedCheckpoint);
            Assert.Equal("text_draft_saved", Assert.Single(GoalResearchScheduleView.List(approvals, reopened)).LastCompletedCheckpoint);
            Assert.Null(owner.OwnerDraft!.LastDraft);
            Assert.Null(owner.LastCollection);
            string english = GoalResearchSavedCollectionPresenter.PresentRunObservation(revision, runId, owner.Overview, false);
            string italian = GoalResearchSavedCollectionPresenter.PresentRunObservation(revision, runId, owner.Overview, true);
            Assert.Contains("Draft text saved for this run; the result is not yet available.", english);
            Assert.Contains("Testo della bozza salvato per questa esecuzione; il risultato non è ancora disponibile.", italian);
            Assert.Contains("Enable the schedule before it can resume.", english);
            Assert.Contains("Riattiva la pianificazione", italian);
            Assert.DoesNotContain(privateGoal, english);

            var shared = GoalResearchScheduleView.ReadForPhone(approvals, reopened, revision, phone, false)!;
            Assert.Null(shared.Overview.Schedule.LastCompletedCheckpoint);
            Assert.Null(shared.LastDraft);
            Assert.Null(Assert.Single(GoalResearchScheduleView.ListForPhone(approvals, reopened, phone, false)).Schedule.LastCompletedCheckpoint);
            Assert.Null(reopened.TryClaim(revision, allowLocalDraft: true));

            if (stop)
            {
                Assert.True(reopened.RequestRunStop(revision, runId, null, default));
                var stopping = GoalResearchScheduleView.Read(approvals, reopened, revision)!;
                Assert.NotEqual("text_draft_saved", stopping.Overview.LastCompletedCheckpoint);
                Assert.Equal("Stop is pending for this run.", GoalResearchSavedCollectionPresenter.PresentRunObservation(
                    revision, runId, stopping.Overview, false));
                reopened.ReconcileInterruptedRun(revision, stoppedOnly: true);
                var ended = GoalResearchScheduleView.Read(approvals, reopened, revision)!;
                Assert.Null(ended.Overview.LastCompletedCheckpoint);
                Assert.Null(ended.OwnerDraft!.LastDraft);
            }
            else
            {
                reopened.SetEnabled(revision, true);
                var enabledParked = GoalResearchScheduleView.Read(approvals, reopened, revision)!.Overview;
                Assert.Equal(runId, enabledParked.ActiveRunId);
                Assert.Contains("This run is waiting to resume.", GoalResearchSavedCollectionPresenter.PresentRunObservation(
                    revision, runId, enabledParked, false));
                using var resumed = reopened.TryClaim(revision, allowLocalDraft: true)!;
                Assert.Equal(runId, resumed.Claim.RunId);
                Assert.Equal(draft.Ideas[0].Idea, resumed.RecoveredDraft!.Ideas[0].Idea);
                Assert.True(resumed.TrySaveDraft(batch, new(GoalResearchDraftOutcome.Ready, draft), default));
                var ended = GoalResearchScheduleView.Read(approvals, reopened, revision)!;
                Assert.Null(ended.Overview.LastCompletedCheckpoint);
                Assert.Equal(runId, ended.OwnerDraft!.LastDraft!.RunId);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 05, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
