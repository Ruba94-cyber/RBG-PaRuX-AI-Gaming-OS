using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchExactRetiredConsentTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Exact_retirement_survives_lease_contention_and_fresh_store_recovery(bool completeWhileHeld)
    {
        string root = Directory.CreateTempSubdirectory("parux-retired-consent-").FullName;
        try
        {
            var clock = new Clock();
            GoalResearchApprovalStore Approvals() => new(Path.Combine(root, "approvals"));
            GoalResearchScheduleStore Open() => new(Approvals(), Path.Combine(root, "schedule"), clock);
            string revision = Approvals().ApproveDraft(new(new("synthetic public trends", ["one.example.com"], 4), 60, true),
                new(1, "Synthetic private draft", 3), true).Revision;
            Open().SetEnabled(revision, true);
            clock.Now = clock.Now.AddHours(1);
            const string quote = "A compact stand was tested on a desk.";
            GoalResearchBatchResult Batch(string suffix) => new(
                [new("https://one.example.com/" + suffix, "Synthetic", quote, false, clock.Now)], 1, 0, 0, 0);
            GoalResearchDraft Draft(string title) => new([new(1, quote)], [new(title, "Fixture note.", [1])],
                "fixture-extract.gguf", "fixture-draft.gguf", false, false);
            GoalResearchRunClaim prior;
            using (var completed = Open().TryClaim(revision, allowLocalDraft: true)!)
            {
                prior = completed.Claim;
                Assert.True(completed.TrySaveDraft(Batch("prior"), new(GoalResearchDraftOutcome.Ready, Draft("Previously saved")), default));
            }
            var saved = Open().Read(revision)!.LastCollection!;
            clock.Now = clock.Now.AddHours(1);
            GoalResearchRunClaim exact;
            var activeBatch = Batch("pending");
            using (var initial = Open().TryClaim(revision, allowLocalDraft: true)!)
            {
                exact = initial.Claim;
                Assert.True(initial.TryStageCollection(activeBatch));
                Assert.True(initial.TryParkForAvailability());
            }
            using (var holder = Open().TryClaim(revision, allowLocalDraft: true)!)
            {
                Assert.Equal(exact, holder.Claim);
                Assert.False(holder.MustStop);
                // A different store cannot acquire this active host's execution lease.
                Assert.Throws<IOException>(() => Open().ReconcileRetiredConsentClaim(exact));
                var pending = Open().Read(revision)!;
                Assert.Equal(exact, pending.ActiveRun);
                Assert.Equal(exact.RunId, pending.StopRequestedRunId);
                Assert.Null(pending.LastSettledRun);
                Assert.Equal(prior, pending.LastCollection!.Run);
                Assert.True(holder.MustStop);
                Assert.Throws<OperationCanceledException>(() => holder.TrySaveDraft(activeBatch,
                    new(GoalResearchDraftOutcome.Ready, Draft("Must not replace prior result")), default));
                if (completeWhileHeld) Assert.True(holder.TryComplete(GoalResearchRunOutcome.Failed));
            }

            // Neither the old observer nor its process-local gate is needed once the marker exists.
            var fresh = Open();
            using var stale = fresh.TryClaim(revision, allowLocalDraft: true);
            Assert.Null(stale);
            var settled = fresh.Read(revision)!;
            Assert.Equal(exact, settled.LastSettledRun);
            Assert.Equal(GoalResearchRunOutcome.Interrupted, settled.LastOutcome);
            Assert.Null(settled.ActiveRun);
            Assert.Null(settled.StagedCollection);
            Assert.Null(settled.StopRequestedRunId);
            Assert.Equal(saved.Run, settled.LastCollection!.Run);
            Assert.Equal(Assert.Single(saved.Result.Pages), Assert.Single(settled.LastCollection.Result.Pages));
            Assert.Equal("Previously saved", Assert.Single(settled.LastCollection.DraftResult!.Draft!.Ideas).Idea);

            clock.Now = clock.Now.AddHours(1);
            using var newer = Open().TryClaim(revision, allowLocalDraft: true)!;
            Assert.NotEqual(exact, newer.Claim);
            Assert.True(Open().ReconcileRetiredConsentClaim(exact));
            Assert.Equal(newer.Claim, Open().Read(revision)!.ActiveRun);
            Assert.False(newer.MustStop);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
