using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SimpleTrendingEvaluationCohortTests
{
    private static readonly DateTime Now = new(2026, 6, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://localhost:7132"),
        "fixture", 7, 8, 9, "fixture", "fixture");

    private sealed class Fixture
    {
        internal readonly SimpleTrendingEvaluationCohort Batch;
        internal readonly ModelDiscoveryCatalog Catalog;
        internal readonly Dictionary<string, GeneralChatCandidateReview> Rows;
        internal readonly List<StartCandidateEvaluationJobRequest> Starts = [];
        internal readonly Dictionary<string, CandidateEvaluationJobStatus> Jobs = new();
        internal bool Owned = true, CancelledStart, ReplacePrevious, DropStatus, DropComparison, TimeBudget;
        internal WorkflowQueueIdentity? Observed = Peer;
        internal string? Protocol = StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol;
        internal string? Refusal;
        internal SimpleCandidateEvaluation.StartReply? AttestedRefusal;
        internal IReadOnlyList<CandidateUtilityComparisonRequest>? Compared;
        internal int Checks, CompareCount;
        internal CandidateMeasuredShortlistRead? Comparison;
        internal DateTime ObservedUtc = Now.AddMinutes(1);
        internal DateTime? ClockAfterComparison;
        internal bool RetireDuringComparison, ReuseJobId, ChangeFirstReceiptDuringComparison, LosePostComparisonReceipt;

        internal Fixture(params int[] selected) : this(selected, false) { }

        internal Fixture(int[] selected, bool repeated)
        {
            var catalog = Catalog = new ModelDiscoveryCatalog { LastSuccessUtc = Now, LastBroadSuccessUtc = Now };
            var rows = Rows = new Dictionary<string, GeneralChatCandidateReview>();
            foreach (char suffix in new[] { 'a', 'b' })
            {
                string key = new(suffix, 64);
                string file = suffix + ".gguf", repo = "fixture/" + suffix;
                catalog.Candidates.Add(new()
                {
                    Key = key, RepoId = repo, Revision = new('f', 40), RepoFilePath = file, PinnedUrl = "fixture",
                    DeclaredSha256 = key, DeclaredSizeBytes = 1024, DeclaredLicense = "apache-2.0",
                    PublicUngatedVerified = true, LastSeenUtc = Now, DiscoveryCohorts = ["trending"],
                    TrendingFeedPosition = 1, TrendingFeedRevision = new('f', 40)
                });
                rows[key] = new(new(key, new(file, "fixture/" + file, 1024, Now),
                    repo, new('f', 40), file, "fixture", key), Now, "apache-2.0", ModelLicenseMetadataStatus.Declared,
                    "apache-2.0", Now, false, false, null);
            }
            var offered = Assert.IsType<SimpleTrendingReview>(
                SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
            Batch = new(Assert.IsType<SimpleTrendingReview>(offered.Select(selected)), repeated);
        }

        internal SimpleTrendingEvaluationCohort.Ports Ports => new(() => Observed,
            (_, _) => Task.FromResult<SimpleCandidateEvaluation.Capability?>(Protocol is null ? null : new(Protocol)),
            (peer, key, request, _) =>
            {
                Assert.Equal(Peer, peer);
                Assert.True(request.EvaluationOnly);
                Assert.Equal(key, request.ReviewedPublisherSha256);
                Assert.Equal(CandidateEvaluationScope.GeneralChatQualityProfileId, request.QualityProfileId);
                Starts.Add(request);
                if (CancelledStart) throw new InvalidOperationException("inert start uncertainty");
                if (AttestedRefusal is { } attested) return Task.FromResult(attested);
                if (Refusal is not null) return Task.FromResult(new SimpleCandidateEvaluation.StartReply(null, Refusal));
                if (ReuseJobId) return Task.FromResult(new SimpleCandidateEvaluation.StartReply(Jobs.Keys.First()));
                var id = Starts.Count.ToString("x32");
                Jobs.Add(id, new()
                {
                    JobId = id, CandidateKey = key, QualityProfileId = CandidateEvaluationScope.GeneralChatQualityProfileId,
                    QualityProfileVersion = CandidateEvaluationScope.GeneralChatQualityProfileVersion,
                    QualitySuiteId = CandidateEvaluationScope.GeneralChatSuiteId,
                    QualitySuiteVersion = CandidateEvaluationScope.GeneralChatSuiteVersion,
                    Capability = CandidateEvaluationScope.GeneralChatCapability,
                    PerformanceWorkloadId = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
                    PerformanceWorkloadVersion = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
                    Status = "Running", Phase = "Quality", StartedUtc = Now
                });
                return Task.FromResult(new SimpleCandidateEvaluation.StartReply(id));
            },
            (receipt, _) =>
            {
                Checks++;
                if (CompareCount > 0 && ClockAfterComparison is { } advanced)
                    ObservedUtc = advanced;
                if (DropStatus) throw new InvalidOperationException("inert at-rest receipt read failure");
                var status = Jobs[receipt.JobId];
                if (ReplacePrevious) status.JobId = new('8', 32);
                return Task.FromResult(status);
            },
            (peer, requests, _) =>
            {
                CompareCount++;
                Assert.Equal(Peer, peer);
                Compared = requests;
                if (DropComparison) throw new InvalidOperationException("inert lost comparison response");
                if (RetireDuringComparison) Owned = false;
                if (ChangeFirstReceiptDuringComparison) Jobs.Values.First().PerformanceWorkloadVersion--;
                if (LosePostComparisonReceipt) DropStatus = true;
                if (Comparison is not null) return Task.FromResult(Comparison);
                return Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner",
                    TimeBudget ? "shortlist_time_budget_exceeded" : "quality_insufficient_runs",
                    [], null, null, null, null));
            }, () => ObservedUtc);

        internal void Terminal(string status)
        {
            var job = Jobs.Values.Last();
            job.Status = status;
            job.Phase = "Done";
            if (status == "Completed")
            {
                job.QualityStatus = job.PerformanceStatus = "Completed";
                job.QualityInvocationId = "e" + job.JobId[1..];
            }
            job.CompletedUtc = Now.AddSeconds(50);
        }

        internal Task<string> Start(bool confirmed = true) =>
            Batch.StartNextAsync(Assert.IsType<GeneralChatCandidateReview>(Batch.Next), confirmed, Ports, () => Owned, default);
        internal Task<string> Check() => Batch.CheckAsync(Ports, () => Owned, default);
        internal Task<string?> Compare(bool confirmed = true) =>
            Batch.ReadMeasurementsAsync(confirmed, Ports, () => Owned, false, default);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("already stopped")]
    [InlineData("ends before stop")]
    [InlineData("response lost")]
    [InlineData("peer replaced")]
    [InlineData("wrong job")]
    public async Task Stop_uses_one_exact_accepted_receipt_never_continues_the_batch(string scenario)
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        var receipt = Assert.IsType<SimpleCandidateEvaluation.Receipt>(f.Batch.Stoppable);
        int sends = 0;
        Task<CandidateEvaluationJobStatus> Send(SimpleCandidateEvaluation.Receipt target, CancellationToken _)
        {
            Assert.Equal(receipt, target);
            Assert.Equal(Peer, target.Peer);
            sends++;
            var status = f.Jobs[target.JobId];
            if (scenario == "already stopped")
            {
                f.Terminal("Cancelled");
                status.ErrorCode = "cancelled";
            }
            else if (scenario == "response lost") throw new InvalidOperationException("Lost response");
            else if (scenario == "wrong job") return Task.FromResult(new CandidateEvaluationJobStatus
            { JobId = new('9', 32), Status = "Cancelling" });
            else
            {
                status.Status = "Cancelling";
                if (scenario == "peer replaced") f.Observed = null;
            }
            return Task.FromResult(status);
        }

        Assert.Equal("stop_not_sent", await f.Batch.StopAsync(receipt, false, f.Ports, Send, () => f.Owned, default));
        Assert.Equal("stop_not_sent", await f.Batch.StopAsync(receipt with { JobId = new('c', 32) },
            true, f.Ports, Send, () => f.Owned, default));
        f.Observed = null;
        Assert.Equal("stop_not_sent", await f.Batch.StopAsync(receipt, true, f.Ports, Send, () => f.Owned, default));
        f.Observed = Peer;
        Assert.Equal(0, sends);
        string expected = scenario == "already stopped" ? "stop_confirmed"
            : scenario is "accepted" or "ends before stop" ? "stop_requested" : "stop_unconfirmed";
        Assert.Equal(expected, await f.Batch.StopAsync(receipt, true, f.Ports, Send, () => f.Owned, default));
        Assert.Null(f.Batch.Stoppable);
        f.Observed = Peer;
        Assert.Equal("stop_not_sent", await f.Batch.StopAsync(receipt, true, f.Ports, Send, () => f.Owned, default));
        Assert.Equal(1, sends);

        if (scenario != "already stopped")
        {
            Assert.True(f.Batch.Waiting);
            bool endedFirst = scenario == "ends before stop";
            if (!endedFirst) Assert.Equal("running", await f.Check());
            f.Terminal(endedFirst ? "Completed" : "Cancelled");
            if (!endedFirst) f.Jobs[receipt.JobId].ErrorCode = "cancelled";
            Assert.Equal(endedFirst ? "stop_finished_first" : "stop_confirmed", await f.Check());
            Assert.Equal(endedFirst ? 1 : 0, f.Batch.CompletedRuns);
        }
        Assert.False(f.Batch.Waiting);
        Assert.Null(f.Batch.Next);
        Assert.False(f.Batch.CanCompare);
        Assert.Single(f.Starts);
        Assert.Equal(0, f.CompareCount);
    }

    [Fact]
    public async Task A_stale_Trending_review_can_read_the_same_accepted_job_without_advancing_or_unlocking_anything()
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        var receipt = Assert.IsType<SimpleCandidateEvaluation.Receipt>(f.Batch.Stoppable);

        Assert.Equal("running_observation_only", await f.Batch.CheckAsync(f.Ports, () => f.Owned, () => false, default));
        Assert.Equal(1, f.Checks);
        Assert.Equal(receipt, f.Batch.Stoppable);
        Assert.True(f.Batch.Waiting);
        Assert.Equal(0, f.Batch.CompletedRuns);

        f.Terminal("Completed");
        Assert.Equal("completed_observation_only", await f.Batch.CheckAsync(f.Ports, () => f.Owned, () => false, default));
        Assert.Equal(2, f.Checks);
        Assert.False(f.Batch.Waiting);
        Assert.Null(f.Batch.Stoppable);
        Assert.Null(f.Batch.Next);
        Assert.False(f.Batch.CanCompare);
        Assert.Equal(0, f.Batch.CompletedRuns);
        Assert.Null(f.Batch.RecommendationReview);
        Assert.Single(f.Starts);
        Assert.Equal(0, f.CompareCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Credit_requires_current_Trending_evidence_both_before_and_after_the_exact_receipt_read(bool currentBefore)
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        bool current = currentBefore;
        var ports = f.Ports with { Check = (receipt, _) =>
        {
            current = !currentBefore;
            return Task.FromResult(f.Jobs[receipt.JobId]);
        } };
        Assert.Equal("completed_observation_only", await f.Batch.CheckAsync(ports, () => f.Owned, () => current, default));
        Assert.Equal(0, f.Batch.CompletedRuns);
        Assert.Null(f.Batch.Next);
        Assert.False(f.Batch.CanCompare);
        Assert.Equal("status_unavailable", await f.Batch.CheckAsync(f.Ports, () => f.Owned, () => true, default));
        Assert.Single(f.Starts);
    }

    [Theory]
    [InlineData("replacement Core")]
    [InlineData("retired view")]
    [InlineData("different job")]
    [InlineData("different suite")]
    public async Task A_stale_receipt_read_still_refuses_replaced_peer_visit_or_job_identity(string change)
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        var ports = f.Ports with { Check = (receipt, _) =>
        {
            var status = f.Jobs[receipt.JobId];
            if (change == "replacement Core") f.Observed = Peer with { ProcessId = Peer.ProcessId + 1 };
            if (change == "retired view") f.Owned = false;
            if (change == "different job") status.JobId = new('c', 32);
            if (change == "different suite") status.QualitySuiteVersion++;
            return Task.FromResult(status);
        } };
        Assert.Equal("status_unavailable", await f.Batch.CheckAsync(ports, () => f.Owned, () => false, default));
        Assert.True(f.Batch.Waiting);
        Assert.Equal(0, f.Batch.CompletedRuns);
        Assert.False(f.Batch.CanCompare);
    }

    [Theory]
    [InlineData(true, "stop_confirmed")]
    [InlineData(false, "stop_finished_observation_only")]
    public async Task A_stale_receipt_distinguishes_confirmed_Stop_from_completion_without_credit(bool cancelled, string expected)
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        var receipt = Assert.IsType<SimpleCandidateEvaluation.Receipt>(f.Batch.Stoppable);
        Assert.Equal("stop_requested", await f.Batch.StopAsync(receipt, true, f.Ports, (exact, _) =>
        {
            var returned = f.Jobs[exact.JobId];
            returned.Status = "Cancelling";
            return Task.FromResult(returned);
        }, () => f.Owned, default));

        Assert.Equal("running_observation_only", await f.Batch.CheckAsync(f.Ports, () => f.Owned, () => false, default));
        f.Terminal(cancelled ? "Cancelled" : "Completed");
        if (cancelled) f.Jobs[receipt.JobId].ErrorCode = "cancelled";
        Assert.Equal(expected, await f.Batch.CheckAsync(f.Ports, () => f.Owned, () => false, default));
        Assert.False(f.Batch.Waiting);
        Assert.Equal(0, f.Batch.CompletedRuns);
        Assert.False(f.Batch.CanCompare);
    }

    [Fact]
    public void The_stop_control_uses_only_the_reviewed_same_Core_transport_and_exact_displayed_receipt()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.SimpleTrendingEvaluationCohort.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int action = view.IndexOf("else if (action == \"stop\"", StringComparison.Ordinal);
        Assert.True(action >= 0);
        string branch = view[action..view.IndexOf("else if (action == \"check\")", action, StringComparison.Ordinal)];
        Assert.Contains("batch.Stoppable is { ReviewedCandidate: { } candidate } receipt", branch);
        Assert.Contains("ConfirmSimpleCohortAsync", branch);
        Assert.Contains("batch.StopAsync(receipt, true, ports, SendSimpleCohortStopAsync, OwnsStop, operation.Token)", branch);
        Assert.Contains("if (!OwnsStop()) return;", branch);
        Assert.Contains("SendReviewedAsync<CandidateEvaluationJobStatus>(receipt.Peer,", view);
        Assert.Contains("+ Uri.EscapeDataString(receipt.JobId) + \"/cancel\"", view);
        Assert.DoesNotContain("CancelCandidateEvaluationJobAsync", view);
        Assert.Contains("batch.CheckAsync(ports, OwnsStop, Owns, operation.Token)", view);
    }

    [Fact]
    public async Task TwoFilesRequireTwoConsentsAndExactSerialCompletionBeforeOneReadOnlyComparison()
    {
        var f = new Fixture(0, 1);
        var first = f.Batch.Next!;
        Assert.Equal("not_sent", await f.Start(false));
        Assert.Empty(f.Starts);
        Assert.Equal("accepted", await f.Start());
        Assert.Null(f.Batch.Next);
        Assert.Equal("not_sent", await f.Batch.StartNextAsync(first, true, f.Ports, () => f.Owned, default));
        Assert.Equal("running", await f.Check());
        Assert.Single(f.Starts);
        Assert.Null(await f.Compare());

        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        Assert.Single(f.Starts);
        Assert.Equal("not_sent", await f.Start(false));
        Assert.Single(f.Starts);
        Assert.Equal("accepted", await f.Start());
        Assert.Equal(new[] { "a.gguf", "b.gguf" }, f.Starts.Select(r => r.ManagedFileName));
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        Assert.Null(await f.Compare(false));
        Assert.Equal(0, f.CompareCount);
        Assert.Contains("No winner", await f.Compare());
        Assert.Equal(new[] { "a.gguf", "b.gguf" }, f.Compared!.Select(r => r.ManagedFileName));
        Assert.Null(await f.Compare());
        Assert.Equal(1, f.CompareCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verified_cohort_recovery_stays_fresh_across_exact_job_rereads_and_never_opens_manual_adoption(bool expires)
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());

        string first = new('a', 64), second = new('b', 64);
        f.Comparison = new("NoWinner", CandidateShortlistEvidenceGap.CohortReason,
            [], new DateTimeOffset(f.ObservedUtc), CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, null)
        {
            EvidenceRecoveryItems =
            [
                new(first, new(first, 1024), "quality_insufficient_runs", new("challenger", "fresh_quality_runs")),
                new(second, new(second, 1024), "performance_evidence_incomplete_or_incomparable", new("challenger", "completed_performance"))
            ]
        };
        if (expires) f.ClockAfterComparison = f.ObservedUtc.AddMinutes(2).AddTicks(1);
        string? report = await f.Compare();
        if (expires)
        {
            Assert.Null(report);
            Assert.True(f.Batch.CanCompare);
            f.ClockAfterComparison = null;
            f.Comparison = f.Comparison with { VerifiedUtc = new DateTimeOffset(f.ObservedUtc) };
            report = await f.Compare();
            Assert.Equal(2, f.CompareCount);
        }
        else Assert.Equal(1, f.CompareCount);
        Assert.Contains("a.gguf still needs matching", report);
        Assert.Contains("b.gguf has no complete", report);
        Assert.False(f.Batch.CanCompare);
        Assert.Null(f.Batch.RecommendationReview);
        Assert.Equal(2, f.Starts.Count);
        Assert.Equal(new[] { "a.gguf", "b.gguf" }, f.Compared!.Select(row => row.ManagedFileName));
    }

    [Theory]
    [InlineData("qualified")]
    [InlineData("expired positive")]
    [InlineData("expires during receipt replay")]
    [InlineData("tie")]
    [InlineData("outside")]
    [InlineData("changed digest")]
    [InlineData("malformed")]
    [InlineData("receipt changed")]
    [InlineData("first receipt changed during comparison")]
    [InlineData("retired")]
    public async Task Only_a_valid_same_batch_review_leader_can_open_existing_manual_review(string outcome)
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        Assert.Null(f.Batch.RecommendationReview);

        string first = new('a', 64), second = new('b', 64), reference = new('c', 64);
        var verified = new DateTimeOffset(outcome == "expired positive" ? Now.AddMinutes(-2) : Now.AddMinutes(1));
        var leader = new CandidateMeasuredShortlistRow(second, false, 32, verified, true)
        {
            ReviewedPublisherPin = new(outcome == "changed digest" ? new string('d', 64) : second, 1024)
        };
        var baseline = new CandidateMeasuredShortlistRow(reference, true, outcome == "tie" ? 32 : 20, verified, false);
        var other = new CandidateMeasuredShortlistRow(first, false, 12, verified, false)
        {
            ReviewedPublisherPin = new(first, 1024), UnmetLatencyMargin = "completion"
        };
        f.Comparison = new(outcome == "tie" ? "NoWinner" : "ReviewOnly",
            outcome == "tie" ? "measured_throughput_tied" : "one_meets_policy_for_review",
            outcome == "malformed" ? [leader, other] : [leader, baseline, other],
            verified, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
            outcome == "tie" ? null : outcome == "outside" ? new string('e', 64) : second);
        f.ReplacePrevious = outcome == "receipt changed";
        f.ChangeFirstReceiptDuringComparison = outcome == "first receipt changed during comparison";
        f.RetireDuringComparison = outcome == "retired";

        if (outcome == "expires during receipt replay") f.ClockAfterComparison = Now.AddMinutes(3).AddTicks(1);
        var summary = await f.Compare();
        if (f.ChangeFirstReceiptDuringComparison)
        {
            Assert.Null(summary);
            Assert.False(f.Batch.CanCompare);
            Assert.Equal(1, f.CompareCount);
        }
        if (outcome is "expired positive" or "expires during receipt replay")
        {
            Assert.Null(summary);
            Assert.True(f.Batch.CanCompare);
            Assert.Equal(1, f.CompareCount);
            f.ClockAfterComparison = null;
            var fresh = new DateTimeOffset(f.ObservedUtc);
            f.Comparison = f.Comparison! with { VerifiedUtc = fresh };
            Assert.NotNull(await f.Compare());
            Assert.NotNull(f.Batch.RecommendationReview);
            Assert.Equal(2, f.CompareCount);
        }
        if (outcome is "qualified" or "expired positive" or "expires during receipt replay")
        {
            var review = Assert.IsType<SimpleEvaluationComparison>(f.Batch.RecommendationReview);
            Assert.Equal("b.gguf", review.File.File.LocalFile.FileName);
            Assert.Equal(f.Jobs.Values.Last().JobId, review.Receipt.JobId);
        }
        else Assert.Null(f.Batch.RecommendationReview);
        Assert.Equal(2, f.Starts.Count); // The handoff neither runs nor retries an evaluation.
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Optional_repeated_batch_requires_separate_confirmed_checks_and_keeps_distinct_exact_files(int files)
    {
        var f = new Fixture(Enumerable.Range(0, files).ToArray(), true);
        int planned = files * CandidateEvaluationScope.GeneralChatMinimumFreshProcessRuns;
        Assert.Equal(planned, f.Batch.PlannedRuns);
        for (int i = 0; i < planned; i++)
        {
            Assert.False(f.Batch.CanCompare);
            Assert.Equal("not_sent", await f.Start(confirmed: false));
            Assert.Equal(i, f.Starts.Count);
            Assert.Equal("accepted", await f.Start());
            Assert.Equal(i % files == 0 ? new string('a', 64) : new string('b', 64), f.Starts.Last().ReviewedPublisherSha256);
            Assert.Equal(i, f.Batch.CompletedRuns);
            f.Terminal("Completed");
            Assert.Equal(i + 1 == planned ? "batch_complete" : "next_ready", await f.Check());
        }
        Assert.Null(f.Batch.Next);
        _ = await f.Compare();
        Assert.Equal(files, f.Compared!.Count);
        Assert.Equal(planned, f.Starts.Count);
        Assert.Null(f.Batch.RecommendationReview);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Progress_reports_exact_selected_files_and_only_observed_completions(bool repeated)
    {
        var f = new Fixture([1, 0], repeated);
        int perFile = repeated ? CandidateEvaluationScope.GeneralChatMinimumFreshProcessRuns : 1;
        string Progress(int b, int a) =>
            $"Completed evaluations in this batch: {a + b}/{2 * perFile}\nfixture/b · b.gguf: {b}/{perFile}\nfixture/a · a.gguf: {a}/{perFile}";

        Assert.Equal(Progress(0, 0), f.Batch.DescribeProgress(false));
        Assert.Equal("accepted", await f.Start());
        Assert.Equal("running", await f.Check());
        Assert.Equal(Progress(0, 0), f.Batch.DescribeProgress(false));
        f.Terminal("Completed");
        f.DropStatus = true;
        Assert.Equal("status_unavailable", await f.Check());
        Assert.Equal(Progress(0, 0), f.Batch.DescribeProgress(false));
        f.DropStatus = false;
        Assert.Equal("next_ready", await f.Check());
        Assert.Equal(Progress(1, 0), f.Batch.DescribeProgress(false));
        Assert.Equal(Progress(1, 0).Replace("Completed evaluations in this batch", "Valutazioni completate in questo gruppo"),
            f.Batch.DescribeProgress(true));
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Failed");
        Assert.Equal("batch_no_winner_failed", await f.Check());
        Assert.Equal(Progress(1, 0), f.Batch.DescribeProgress(false));
        Assert.False(f.Batch.CanCompare);
        Assert.Equal(2, f.Starts.Count);
        Assert.Equal(0, f.CompareCount);
    }

    [Fact]
    public async Task A_replaced_performance_receipt_cannot_start_the_next_explicit_run()
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        f.Jobs.Values.Single().PerformanceWorkloadVersion--;

        Assert.Equal("previous_evidence_changed", await f.Start());
        Assert.Single(f.Starts);
        Assert.Null(f.Batch.Next);
        Assert.False(f.Batch.CanCompare);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("unavailable")]
    [InlineData("foreign")]
    [InlineData("peer-changed")]
    [InlineData("current")]
    public async Task Every_prior_exact_receipt_must_survive_before_the_next_consented_run(string scenario)
    {
        var f = new Fixture([0, 1], true);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal("accepted", await f.Start());
            f.Terminal("Completed");
            Assert.Equal("next_ready", await f.Check());
        }
        string[] ids = f.Jobs.Keys.ToArray();
        var reads = new List<string>();
        var next = Assert.IsType<GeneralChatCandidateReview>(f.Batch.Next);
        var ports = f.Ports with { Check = (receipt, _) =>
        {
            reads.Add(receipt.JobId);
            var job = f.Jobs[receipt.JobId];
            if (receipt.JobId == ids[0])
            {
                if (scenario == "changed") job.PerformanceWorkloadVersion--;
                if (scenario == "unavailable") throw new HttpRequestException("Synthetic unavailable history");
                if (scenario == "foreign") return Task.FromResult(new CandidateEvaluationJobStatus { JobId = ids[1] });
                if (scenario == "peer-changed") f.Observed = Peer with { ProcessId = Peer.ProcessId + 1 };
            }
            return Task.FromResult(job);
        } };
        Assert.Equal("not_sent", await f.Batch.StartNextAsync(next, false, ports, () => f.Owned, default));
        Assert.Empty(reads);
        string outcome = await f.Batch.StartNextAsync(next, true, ports, () => f.Owned, default);
        Assert.Equal(scenario switch
        {
            "changed" => "previous_evidence_changed",
            "current" => "accepted",
            _ => "previous_unverified"
        }, outcome);
        Assert.Equal(scenario == "current" ? ids : [ids[0]], reads);
        Assert.Equal(scenario == "current" ? 3 : 2, f.Starts.Count);
        Assert.Equal(0, f.CompareCount);
        Assert.False(f.Batch.UnknownStart);
        Assert.Equal(2, f.Batch.CompletedRuns);
        if (scenario == "changed")
            Assert.Null(f.Batch.Next);
        else if (scenario != "current")
        {
            Assert.Equal(next, f.Batch.Next);
            f.Observed = Peer;
            Assert.Equal("accepted", await f.Start());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_job_cannot_credit_an_already_counted_quality_run(bool crossFile)
    {
        var f = new Fixture(crossFile ? [0, 1] : [0], true);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        var first = f.Jobs.Values.First();
        var last = f.Jobs.Values.Last();
        Assert.NotEqual(first.JobId, last.JobId);
        last.QualityInvocationId = first.QualityInvocationId;
        Assert.Equal("batch_no_winner_duplicate_quality", await f.Check());
        Assert.Equal(1, f.Batch.CompletedRuns);
        Assert.Null(f.Batch.Next);
        Assert.False(f.Batch.Waiting);
        Assert.False(f.Batch.CanCompare);
        Assert.Null(await f.Compare());
        Assert.Equal(0, f.CompareCount);
    }

    [Fact]
    public async Task Duplicate_acknowledgement_cannot_advance_a_repeated_batch()
    {
        var f = new Fixture([0], true);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        f.ReuseJobId = true;
        Assert.Equal("start_unconfirmed", await f.Start());
        Assert.Equal(1, f.Batch.CompletedRuns);
        Assert.Null(f.Batch.Next);
        Assert.False(f.Batch.CanCompare);
    }

    [Fact]
    public async Task Comparison_rechecks_older_receipts_not_just_the_last_round()
    {
        var f = new Fixture([0], true);
        for (int i = 0; i < f.Batch.PlannedRuns; i++)
        {
            Assert.Equal("accepted", await f.Start());
            f.Terminal("Completed");
            _ = await f.Check();
        }
        f.Jobs.Values.First().PerformanceWorkloadVersion--;
        Assert.Null(await f.Compare());
        Assert.False(f.Batch.CanCompare);
        Assert.Equal(0, f.CompareCount);
        Assert.Null(f.Batch.RecommendationReview);
    }

    [Fact]
    public async Task OneSelectedFileDoesNotAccidentallyRunItsUnselectedNeighbour()
    {
        var f = new Fixture(1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        Assert.Equal("b.gguf", Assert.Single(f.Starts).ManagedFileName);
        Assert.Contains("No winner", await f.Compare());
        Assert.Equal("b.gguf", Assert.Single(f.Compared!).ManagedFileName);
    }

    [Theory]
    [InlineData("Cancelled", null, "batch_no_winner_cancelled")]
    [InlineData("Failed", null, "batch_no_winner_failed")]
    [InlineData("Interrupted", "core_restart_interrupted", "batch_no_winner_interrupted")]
    [InlineData("Unavailable", null, "batch_no_winner_unavailable")]
    [InlineData("Cancelled", "candidate_evaluation_on_battery", "batch_no_winner_power")]
    [InlineData("Cancelled", "candidate_evaluation_power_unknown", "batch_no_winner_power")]
    [InlineData("Failed", "quality_not_passed", "batch_no_winner_quality")]
    [InlineData("Unavailable", "performance_not_completed", "batch_no_winner_performance")]
    public async Task AnIncompleteFirstRunNeverStartsSecondOrCompares(string terminal, string? code, string expected)
    {
        var f = new Fixture(0, 1);
        var first = f.Batch.Next!;
        Assert.Equal("accepted", await f.Start());
        f.Terminal(terminal);
        f.Jobs.Values.Single().ErrorCode = code;
        Assert.Equal(expected, await f.Check());
        Assert.Equal(0, f.Batch.CompletedRuns);
        Assert.Null(f.Batch.RecommendationReview);
        Assert.Equal("not_sent", await f.Batch.StartNextAsync(first, true, f.Ports, () => f.Owned, default));
        Assert.Null(await f.Compare());
        Assert.Single(f.Starts);
    }

    [Theory]
    [InlineData("equal to start", true)]
    [InlineData("equal to observation", true)]
    [InlineData("future", false)]
    [InlineData("reversed", false)]
    [InlineData("missing completion", false)]
    [InlineData("invalid start", false)]
    [InlineData("unspecified clock", false)]
    [InlineData("wrong job", false)]
    [InlineData("wrong candidate", false)]
    [InlineData("wrong suite", false)]
    public async Task NoWinnerRequiresTheExactReceiptAndPlausibleTerminalTimes(string scenario, bool affirmed)
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        var receipt = Assert.IsType<SimpleCandidateEvaluation.Receipt>(f.Batch.Stoppable);
        f.Terminal("Failed");
        var status = f.Jobs[receipt.JobId];
        var ports = f.Ports;
        switch (scenario)
        {
            case "equal to start": status.CompletedUtc = status.StartedUtc; break;
            case "equal to observation": status.CompletedUtc = ports.NowUtc(); break;
            case "future": status.CompletedUtc = ports.NowUtc().AddTicks(1); break;
            case "reversed": status.CompletedUtc = status.StartedUtc.AddTicks(-1); break;
            case "missing completion": status.CompletedUtc = null; break;
            case "invalid start": status.StartedUtc = DateTime.UnixEpoch; break;
            case "unspecified clock": ports = ports with { NowUtc = () => DateTime.SpecifyKind(Now.AddMinutes(1), DateTimeKind.Unspecified) }; break;
            case "wrong job": status.JobId = new('7', 32); break;
            case "wrong candidate": status.CandidateKey = new('1', 64); break;
            case "wrong suite": status.QualitySuiteId = "other-suite"; break;
        }
        Assert.Equal(affirmed ? "batch_no_winner_failed" : "status_unavailable",
            await f.Batch.CheckAsync(ports, () => f.Owned, default));
        Assert.Equal(!affirmed, f.Batch.Waiting);
        Assert.Null(f.Batch.Next);
        Assert.False(f.Batch.CanCompare);
        Assert.Null(f.Batch.RecommendationReview);
        Assert.Equal(0, f.Batch.CompletedRuns);
        Assert.Single(f.Starts);
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("replacement-core")]
    [InlineData("retired")]
    public async Task ExactPriorReceiptRecheckIsRequiredForTheSecondRun(string change)
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        if (change == "replacement") f.ReplacePrevious = true;
        if (change == "replacement-core") f.Observed = Peer with { ProcessId = 17 };
        if (change == "retired") f.Owned = false;
        Assert.Equal(change == "replacement" ? "previous_unverified" : "not_sent", await f.Start());
        Assert.Single(f.Starts);
    }

    [Theory]
    [InlineData("unknown", "start_unconfirmed", 1)]
    [InlineData("no-capability", "evaluation_only_not_supported", 0)]
    [InlineData("battery", "candidate_evaluation_on_battery", 1)]
    [InlineData("gaming", "AI paused by Gaming — Return to AI.", 1)]
    public async Task NoSecondOrComparisonWhenInitialStartIsUnconfirmedOrRefused(string mode, string expected, int starts)
    {
        var f = new Fixture(0, 1);
        if (mode == "unknown") f.CancelledStart = true;
        if (mode == "no-capability") f.Protocol = null;
        if (mode == "battery") f.Refusal = "candidate_evaluation_on_battery";
        if (mode == "gaming") f.Refusal = "AI paused by Gaming — Return to AI.";
        var first = f.Batch.Next!;
        Assert.Equal(expected, await f.Start());
        Assert.Equal(starts, f.Starts.Count);
        Assert.Equal("status_unavailable", await f.Check());
        Assert.Null(await f.Compare());
        if (mode == "unknown")
        {
            Assert.True(f.Batch.UnknownStart);
            Assert.Equal("not_sent", await f.Batch.StartNextAsync(first, true, f.Ports, () => f.Owned, default));
            Assert.Single(f.Starts);
        }
    }

    [Theory]
    [InlineData("status")]
    [InlineData("transport")]
    [InlineData("budget")]
    [InlineData("lost postcomparison receipt")]
    public async Task OneExplicitRetryOfAComparisonWithoutAResultReusesTheExactCompletedReceipt(string failure)
    {
        var f = new Fixture(1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        f.DropStatus = failure == "status";
        f.DropComparison = failure == "transport";
        f.TimeBudget = failure == "budget";
        f.LosePostComparisonReceipt = failure == "lost postcomparison receipt";
        Assert.Null(await f.Compare());
        Assert.True(f.Batch.CanCompare);
        Assert.Null(await f.Compare(false));
        f.DropStatus = f.DropComparison = f.TimeBudget = f.LosePostComparisonReceipt = false;
        Assert.Contains("No winner", await f.Compare());
        Assert.False(f.Batch.CanCompare);
        Assert.Single(f.Starts);
        Assert.Equal("b.gguf", Assert.Single(f.Compared!).ManagedFileName);
        Assert.Null(await f.Compare());
    }

    [Theory]
    [InlineData("missing measured rows")]
    [InlineData("contradictory empty refusal")]
    public async Task Malformed_shortlist_is_not_delivered_and_only_allows_an_explicit_read_retry(string failure)
    {
        var f = new Fixture(1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        f.Comparison = new(failure == "missing measured rows" ? "ReviewOnly" : "NoWinner",
            failure == "missing measured rows" ? "one_meets_policy_for_review" : "quality_insufficient_runs",
            [], new DateTimeOffset(Now), null, null, null);

        Assert.Null(await f.Compare());
        Assert.Null(f.Batch.RecommendationReview);
        Assert.True(f.Batch.CanCompare);
        Assert.Null(await f.Compare(false));
        Assert.Equal(1, f.CompareCount);

        f.Comparison = null;
        Assert.Contains("No winner", await f.Compare());
        Assert.False(f.Batch.CanCompare);
        Assert.Equal(2, f.CompareCount);
        Assert.Single(f.Starts);
        Assert.Null(await f.Compare());
    }

    [Theory]
    [InlineData("foreign-key")]
    [InlineData("orphaned-key")]
    [InlineData("wrong-need")]
    [InlineData("extra-incumbent-key")]
    [InlineData("exact-incumbent")]
    [InlineData("exact-challenger")]
    public async Task Shortlist_recovery_must_bind_before_an_empty_refusal_settles_the_batch(string shape)
    {
        var f = new Fixture(1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        string challenger = Assert.Single(f.Jobs.Values).CandidateKey;
        f.Comparison = new("NoWinner", "quality_insufficient_runs", [], null, null, null, null)
        {
            EvidenceRecovery = shape switch
            {
                "orphaned-key" => null,
                "wrong-need" => new("challenger", "completed_performance"),
                "exact-incumbent" or "extra-incumbent-key" => new("incumbent", "fresh_quality_runs"),
                _ => new("challenger", "fresh_quality_runs")
            },
            EvidenceRecoveryChallengerKey = shape switch
            {
                "exact-incumbent" => null,
                "foreign-key" => new string('f', 64),
                _ => challenger
            }
        };

        string? text = await f.Compare();
        if (shape is "exact-incumbent" or "exact-challenger")
        {
            Assert.Contains("fresh-process quality runs", text);
            Assert.False(f.Batch.CanCompare);
        }
        else
        {
            Assert.Null(text);
            Assert.True(f.Batch.CanCompare);
            Assert.Null(await f.Compare(false));
            Assert.Equal(1, f.CompareCount);
            f.Comparison = null;
            Assert.Contains("No winner", await f.Compare());
            Assert.False(f.Batch.CanCompare);
            Assert.Equal(2, f.CompareCount);
        }
        Assert.Null(f.Batch.RecommendationReview);
        Assert.Single(f.Starts);
    }

    [Theory]
    [InlineData("comparison_core_changed")]
    [InlineData("trending_cohort_changed")]
    [InlineData("not_current_trending_cohort")]
    [InlineData("comparison_scope_changed")]
    [InlineData("trending_publisher_pin_mismatch")]
    [InlineData("publisher_pin_unavailable")]
    [InlineData("installed_candidate_unavailable")]
    [InlineData("comparison_identity_changed")]
    public async Task Unconfirmed_shortlist_retains_only_the_bounded_explicit_same_file_retry(string reason)
    {
        var f = new Fixture(1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        f.Comparison = new("NoWinner", reason, [], null, null, null, null);
        int before = f.Checks;

        Assert.Null(await f.Compare());
        Assert.Null(f.Batch.RecommendationReview);
        Assert.Equal(before + 1, f.Checks); // Only the precheck; nothing was delivered.
        Assert.True(f.Batch.CanCompare);
        var original = Assert.Single(f.Compared!);
        Assert.Null(await f.Compare(false));
        Assert.Equal(1, f.CompareCount);

        f.Comparison = null;
        Assert.Contains("No winner", await f.Compare());
        Assert.Equal(original, Assert.Single(f.Compared!));
        Assert.False(f.Batch.CanCompare);
        Assert.Equal(2, f.CompareCount);
        Assert.Single(f.Starts);
        Assert.Null(await f.Compare());
    }

    [Fact]
    public async Task RepeatedTransportLossDoesNotAllowUnboundedReadAttempts()
    {
        var f = new Fixture(0);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        f.DropComparison = true;
        Assert.Null(await f.Compare());
        Assert.Null(await f.Compare());
        Assert.False(f.Batch.CanCompare);
        Assert.Null(await f.Compare());
        Assert.Equal(2, f.CompareCount);
        Assert.Single(f.Starts);
    }

    [Fact]
    public async Task ContradictoryExactTerminalEvidenceRetiresTheComparisonWithoutRetry()
    {
        var f = new Fixture(0);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        f.Jobs.Values.Single().PerformanceWorkloadVersion--;
        Assert.Null(await f.Compare());
        Assert.False(f.Batch.CanCompare);
        Assert.Null(await f.Compare());
        Assert.Equal(0, f.CompareCount);
        Assert.Single(f.Starts);
    }
    [Theory]
    [InlineData("foreign receipt")]
    [InlineData("uncertain clock")]
    [InlineData("nonterminal observation")]
    public async Task UnconfirmedPrecomparisonObservationAllowsOneExplicitRetry(string observation)
    {
        var f = new Fixture(0);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        var job = f.Jobs.Values.Single();
        string jobId = job.JobId;
        DateTime? completedUtc = job.CompletedUtc;
        var ports = f.Ports;
        switch (observation)
        {
            case "foreign receipt": job.JobId = new('9', 32); break;
            case "uncertain clock": ports = ports with { NowUtc = () => Now.AddSeconds(1) }; break;
            case "nonterminal observation": job.Status = "Running"; job.CompletedUtc = null; break;
        }

        Assert.Null(await f.Batch.ReadMeasurementsAsync(true, ports, () => f.Owned, false, default));
        Assert.Equal(0, f.CompareCount);
        Assert.True(f.Batch.CanCompare);
        job.JobId = jobId;
        job.Status = "Completed";
        job.CompletedUtc = completedUtc;
        Assert.Contains("No winner", await f.Compare());
        Assert.False(f.Batch.CanCompare);
        Assert.Equal(1, f.CompareCount);
        Assert.Single(f.Starts);
    }

    [Fact]
    public async Task EachReceiptReadPhaseSharesOneCancellableBudgetDistinctFromCoreComparison()
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());

        var tokens = new List<CancellationToken>();
        using var owner = new CancellationTokenSource();
        var original = f.Ports;
        var ports = original with
        {
            Check = (receipt, token) =>
            {
                tokens.Add(token);
                return original.Check(receipt, token);
            },
            Compare = (peer, requests, token) =>
            {
                Assert.Equal(owner.Token, token);
                return original.Compare(peer, requests, token);
            }
        };

        Assert.Contains("No winner", await f.Batch.ReadMeasurementsAsync(true, ports, () => f.Owned, false, owner.Token));
        Assert.Equal(4, tokens.Count);
        Assert.True(tokens[0].CanBeCanceled);
        Assert.True(tokens[2].CanBeCanceled);
        Assert.Equal(tokens[0], tokens[1]);
        Assert.Equal(tokens[2], tokens[3]);
        Assert.NotEqual(tokens[0], tokens[2]);
        Assert.NotEqual(owner.Token, tokens[0]);
        Assert.NotEqual(owner.Token, tokens[2]);
        Assert.Equal(1, f.CompareCount);
    }

    [Theory]
    [InlineData("evaluation_history_unavailable")]
    [InlineData("server_stopping")]
    public async Task ExactPreScheduling503RetainsTheSameNextFileWithoutAutomaticallyRetrying(string code)
    {
        var fixture = new Fixture(0);
        var file = Assert.IsType<GeneralChatCandidateReview>(fixture.Batch.Next);
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
        { Content = new StringContent("{\"error\":\"" + code + "\"}", System.Text.Encoding.UTF8, "application/json") };
        fixture.AttestedRefusal = await SimpleCandidateEvaluation.ReadStartResponseAsync(response, default);
        Assert.Equal(code, await fixture.Batch.StartNextAsync(file, true, fixture.Ports, () => fixture.Owned, default));
        Assert.False(fixture.Batch.UnknownStart);
        Assert.False(fixture.Batch.Waiting);
        Assert.Equal(file, fixture.Batch.Next);
        Assert.Single(fixture.Starts);
        Assert.Empty(fixture.Jobs);

        fixture.AttestedRefusal = null;
        Assert.Equal("not_sent", await fixture.Batch.StartNextAsync(file, false, fixture.Ports, () => fixture.Owned, default));
        Assert.Single(fixture.Starts);
        Assert.Equal("accepted", await fixture.Batch.StartNextAsync(file, true, fixture.Ports, () => fixture.Owned, default));
        Assert.Equal(2, fixture.Starts.Count);
        Assert.Single(fixture.Jobs);
        Assert.False(fixture.Batch.CanCompare);
        Assert.Equal(0, fixture.CompareCount);
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("forged option")]
    [InlineData("declined")]
    [InlineData("new peer")]
    [InlineData("retired")]
    [InlineData("expired")]
    [InlineData("wrong workload")]
    [InlineData("wrong pin")]
    [InlineData("different gap")]
    [InlineData("host no longer exact")]
    [InlineData("reply lost")]
    [InlineData("old cohort job reused")]
    [InlineData("old cohort quality reused")]
    [InlineData("expires before explicit start")]
    [InlineData("expires during capability")]
    [InlineData("original peer file retired before start")]
    public async Task Preparation_rechecks_the_exact_dated_cohort_and_never_queues_a_rerun(string scenario)
    {
        var f = await CompletedRecoveryFixture();
        var options = f.Batch.RecoveryOptions(f.ObservedUtc);
        var option = Assert.Single(options); // A also needs incumbent evidence: never an automatic candidate for rerun.
        Assert.Equal("b.gguf", option.Reviewed.File.LocalFile.FileName);
        if (scenario == "forged option") option = option with { };
        if (scenario == "retired") f.Owned = false;
        if (scenario == "new peer") f.Observed = null;
        if (scenario == "expired") f.ObservedUtc = f.ObservedUtc.AddMinutes(2).AddTicks(1);
        if (scenario == "wrong workload")
            f.Comparison = f.Comparison! with { WorkloadVersion = 999 };
        if (scenario == "wrong pin")
        {
            var gaps = f.Comparison!.EvidenceRecoveryItems!.ToArray();
            gaps[1] = gaps[1] with { ReviewedPublisherPin = new(new string('e', 64), 1024) };
            f.Comparison = f.Comparison with { EvidenceRecoveryItems = gaps };
        }
        if (scenario == "different gap")
        {
            var gaps = f.Comparison!.EvidenceRecoveryItems!.ToArray();
            gaps[1] = gaps[1] with { ReasonCode = "quality_insufficient_runs", Recovery = new("challenger", "fresh_quality_runs") };
            f.Comparison = f.Comparison with { EvidenceRecoveryItems = gaps };
        }
        if (scenario == "host no longer exact")
            f.Comparison = new("NoWinner", "comparison_environment_not_exact", [], null, null, null, null);
        if (scenario == "reply lost") f.DropComparison = true;
        var prepared = await f.Batch.PrepareRecoveryAsync(option, scenario != "declined", f.Ports, () => f.Owned, default);
        Assert.Equal(2, f.Starts.Count); // Preparing or checking never admits an evaluation.
        bool neverRead = scenario is "forged option" or "declined" or "new peer" or "retired" or "expired";
        Assert.Equal(neverRead ? 1 : 2, f.CompareCount);
        if (scenario is not ("fresh" or "old cohort job reused" or "old cohort quality reused" or "expires before explicit start" or "expires during capability"
            or "original peer file retired before start"))
        {
            Assert.Null(prepared);
            if (!neverRead)
            {
                Assert.Empty(f.Batch.RecoveryOptions(f.ObservedUtc));
                Assert.Null(await f.Batch.PrepareRecoveryAsync(option, true, f.Ports, () => f.Owned, default));
                Assert.Equal(2, f.CompareCount);
            }
            return;
        }

        Assert.NotNull(prepared);
        Assert.Equal(1, prepared.PlannedRuns);
        Assert.Equal(0, prepared.CompletedRuns);
        Assert.False(prepared.CanCompare);
        Assert.Equal(option.Reviewed, prepared.Next);
        Assert.Equal("not_sent", await prepared.StartNextAsync(option.Reviewed, false, f.Ports, () => f.Owned, default));
        Assert.Equal(2, f.Starts.Count);
        if (scenario == "expires before explicit start") f.ObservedUtc = f.ObservedUtc.AddMinutes(2).AddTicks(1);
        f.ReuseJobId = scenario == "old cohort job reused";
        var startPorts = f.Ports;
        if (scenario == "expires during capability") startPorts = startPorts with
        {
            CheckCapability = (_, _) =>
            {
                f.ObservedUtc = f.ObservedUtc.AddMinutes(2).AddTicks(1);
                return Task.FromResult<SimpleCandidateEvaluation.Capability?>(new(StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol));
            }
        };
        Assert.True(prepared.MatchesCurrentReview(f.Catalog, f.ObservedUtc, f.Rows.GetValueOrDefault));
        if (scenario == "original peer file retired before start") f.Rows.Remove(new string('a', 64));
        string start = await prepared.StartNextAsync(option.Reviewed, true, startPorts,
            () => f.Owned && prepared.MatchesCurrentReview(f.Catalog, f.ObservedUtc, f.Rows.GetValueOrDefault), default);
        Assert.Equal(scenario switch { "old cohort job reused" => "start_unconfirmed",
            "expires before explicit start" or "original peer file retired before start" => "not_sent",
            "expires during capability" => "review_changed_before_dispatch", _ => "accepted" }, start);
        Assert.Equal(scenario is "expires before explicit start" or "expires during capability"
            or "original peer file retired before start" ? 2 : 3, f.Starts.Count);
        if (scenario == "old cohort quality reused")
        {
            f.Terminal("Completed");
            f.Jobs.Values.Last().QualityInvocationId = f.Jobs.Values.First().QualityInvocationId;
            Assert.Equal("batch_no_winner_duplicate_quality", await prepared.CheckAsync(f.Ports, () => f.Owned, default));
            Assert.Equal(0, prepared.CompletedRuns);
        }
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during capability")]
    [InlineData("missing during capability")]
    [InlineData("valid")]
    public async Task Confirmed_follow_up_rechecks_original_jobs_before_and_after_capability_without_duplicates(string when)
    {
        var f = await CompletedRecoveryFixture();
        var option = Assert.Single(f.Batch.RecoveryOptions(f.ObservedUtc));
        var prepared = Assert.IsType<SimpleTrendingEvaluationCohort>(
            await f.Batch.PrepareRecoveryAsync(option, true, f.Ports, () => f.Owned, default));
        Assert.Empty(f.Batch.RecoveryOptions(f.ObservedUtc));
        Assert.Null(await f.Batch.PrepareRecoveryAsync(option, true, f.Ports, () => f.Owned, default));
        Assert.Equal(2, f.CompareCount);
        Assert.Equal(2, f.Starts.Count);

        var firstReceipt = f.Jobs.Values.First();
        int reads = f.Checks;
        int capabilityChecks = 0;
        if (when == "before") firstReceipt.QualityInvocationId = new string('1', 32);
        var ports = f.Ports with
        {
            CheckCapability = (_, _) =>
            {
                capabilityChecks++;
                if (when == "during capability") firstReceipt.QualityInvocationId = new string('1', 32);
                if (when == "missing during capability") f.DropStatus = true;
                return Task.FromResult<SimpleCandidateEvaluation.Capability?>(new(StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol));
            }
        };
        string result = await prepared.StartNextAsync(option.Reviewed, true, ports, () => f.Owned, default);
        Assert.Equal(when switch
        {
            "valid" => "accepted",
            "missing during capability" => "previous_unverified",
            _ => "previous_evidence_changed"
        }, result);
        Assert.Equal(when == "before" ? 0 : 1, capabilityChecks);
        Assert.Equal(when switch { "before" => 1, "valid" => 4, _ => 3 }, f.Checks - reads);
        Assert.Equal(when == "valid" ? 3 : 2, f.Starts.Count);
        if (when == "valid")
        {
            var accepted = Assert.IsType<SimpleCandidateEvaluation.Receipt>(prepared.Stoppable);
            Assert.Equal("not_sent", await prepared.StartNextAsync(option.Reviewed, true, ports, () => f.Owned, default));
            Assert.Equal(accepted, prepared.Stoppable);
            Assert.Equal(3, f.Starts.Count);
        }
    }

    [Fact]
    public void Model_hub_prepares_recovery_separately_from_the_existing_explicit_run_action()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views",
            "ModelHubView.SimpleTrendingEvaluationCohort.cs"));
        int entry = view.IndexOf("else if (action == \"recovery\")", StringComparison.Ordinal);
        Assert.True(entry >= 0);
        int next = view.IndexOf("else if (action == \"compare\" && batch.CanCompare)", entry, StringComparison.Ordinal);
        Assert.True(next > entry);
        string prepare = view[entry..next];
        Assert.Contains("dialog.ShowAsync() != ContentDialogResult.Primary || !Owns()", prepare);
        Assert.Contains("batch.PrepareRecoveryAsync(options[picker.SelectedIndex], true, ports, Owns, operation.Token)", prepare);
        Assert.Contains("if (prepared is null || !Owns())", prepare);
        Assert.Contains("_simpleCohort = prepared", prepare);
        Assert.Contains("batch.MatchesCurrentReview(_discoveryCatalog, DateTime.UtcNow, GetCandidateManualChatReview)", view);
        Assert.DoesNotContain("StartNextAsync", prepare);
        Assert.DoesNotContain("StartReviewedSimpleEvaluationAsync", prepare);
        string saved = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views",
            "ModelHubView.SimpleTrendingReview.cs"));
        Assert.Contains("review.CompareAsync(true, ReviewCurrent, ReadComparison", saved);
        Assert.DoesNotContain("_simpleCohort =", saved);
        Assert.DoesNotContain("PrepareRecoveryAsync", saved);
    }

    [Fact]
    public async Task An_undated_legacy_recovery_can_explain_but_never_prepare_an_evaluation()
    {
        var f = await TwoCompletedRuns();
        f.Comparison = new("NoWinner", "quality_insufficient_runs", [], null, null, null, null)
        {
            EvidenceRecovery = new("challenger", "fresh_quality_runs"),
            EvidenceRecoveryChallengerKey = new string('b', 64)
        };
        Assert.Contains("b.gguf", await f.Compare());
        Assert.Empty(f.Batch.RecoveryOptions(f.ObservedUtc));
        Assert.Equal(2, f.Starts.Count);
    }

    private static async Task<Fixture> CompletedRecoveryFixture()
    {
        var f = await TwoCompletedRuns();
        string first = new('a', 64), second = new('b', 64);
        f.Comparison = new("NoWinner", CandidateShortlistEvidenceGap.CohortReason,
            [], new DateTimeOffset(f.ObservedUtc), CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, null)
        {
            EvidenceRecoveryItems =
            [
                new(first, new(first, 1024), "quality_insufficient_runs", new("both", "fresh_quality_runs")),
                new(second, new(second, 1024), "performance_evidence_incomplete_or_incomparable", new("challenger", "completed_performance"))
            ]
        };
        Assert.Contains("Both comparisons need evidence", await f.Compare());
        return f;
    }

    [Theory]
    [InlineData("same")]
    [InlineData("changed reference")]
    [InlineData("changed rates")]
    [InlineData("different leader")]
    [InlineData("co-qualified")]
    [InlineData("changed digest")]
    [InlineData("changed job")]
    [InlineData("changed peer")]
    [InlineData("retired")]
    [InlineData("expired")]
    [InlineData("expires during read")]
    public async Task Original_two_file_winner_cannot_inherit_a_changed_or_expired_handoff(string state)
    {
        var f = await TwoCompletedRuns();
        string first = new('a', 64), second = new('b', 64), reference = new('c', 64);
        var at = new DateTimeOffset(f.ObservedUtc);
        var winner = new CandidateMeasuredShortlistRow(second, false, 32, at, true)
            { ReviewedPublisherPin = new(second, 1024) };
        var baseline = new CandidateMeasuredShortlistRow(reference, true, 20, at, false);
        var other = new CandidateMeasuredShortlistRow(first, false, 12, at, false)
            { ReviewedPublisherPin = new(first, 1024), UnmetLatencyMargin = "completion" };
        var original = new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
            [winner, baseline, other], at, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, second);
        f.Comparison = original;
        Assert.NotNull(await f.Compare());
        var displayed = Assert.IsType<SimpleEvaluationComparison>(f.Batch.RecommendationReview);
        var pair = new CandidateDecodeSpeedComparison("HigherCandidateMeasuredThroughput", 32, 20, at, at, at);
        Assert.True(f.Batch.PairMatchesRecommendation(displayed, reference, pair, f.ObservedUtc));
        Assert.False(f.Batch.PairMatchesRecommendation(displayed, first, pair, f.ObservedUtc));
        Assert.False(f.Batch.PairMatchesRecommendation(displayed, reference,
            pair with { ReferenceTokensPerSecond = 21 }, f.ObservedUtc));
        Assert.False(f.Batch.PairMatchesRecommendation(displayed, reference,
            pair with { CandidateRecordedUtc = at.AddSeconds(1) }, f.ObservedUtc));

        f.ObservedUtc = f.ObservedUtc.AddSeconds(20);
        f.Comparison = original with { VerifiedUtc = f.ObservedUtc };
        switch (state)
        {
            case "changed reference":
                f.Comparison = f.Comparison with { Items = [winner, baseline with { CandidateKey = new string('d', 64) }, other] };
                break;
            case "changed rates":
                f.Comparison = f.Comparison with { Items = [winner, baseline, other with { DecodeTokensPerSecond = 13 }] };
                break;
            case "different leader":
                f.Comparison = f.Comparison with { Items = [
                    other with { DecodeTokensPerSecond = 40, MeetsPolicyMargin = true, UnmetLatencyMargin = null },
                    winner with { MeetsPolicyMargin = false, UnmetLatencyMargin = "completion" }, baseline
                ], ReviewCandidateKey = first };
                break;
            case "co-qualified":
                f.Comparison = f.Comparison with { Disposition = "NoWinner", ReasonCode = "multiple_policy_qualified",
                    Items = [winner, baseline, other with { MeetsPolicyMargin = true, UnmetLatencyMargin = null }], ReviewCandidateKey = null };
                break;
            case "changed digest":
                f.Comparison = f.Comparison with { Items = [winner, baseline, other with { ReviewedPublisherPin = new(new string('e', 64), 1024) }] };
                break;
            case "changed job": f.ChangeFirstReceiptDuringComparison = true; break;
            case "changed peer": f.Observed = Peer with { BootstrapUtcTicks = 42 }; break;
            case "retired": f.RetireDuringComparison = true; break;
            case "expired": f.ObservedUtc = at.UtcDateTime.AddMinutes(2).AddTicks(1); break;
            case "expires during read":
                f.ClockAfterComparison = at.UtcDateTime.AddMinutes(2).AddTicks(1);
                break;
        }
        bool admitted = await f.Batch.ReconfirmRecommendationAsync(displayed, f.Ports, () => f.Owned, default);
        Assert.Equal(state == "same", admitted);
        Assert.Equal(2, f.Starts.Count);
        if (!admitted)
        {
            f.Batch.WithdrawRecommendation(displayed);
            Assert.Null(f.Batch.RecommendationReview);
        }
        else
        {
            Assert.Same(displayed, f.Batch.RecommendationReview);
            Assert.Equal(2, f.CompareCount);
            Assert.False(f.Batch.OwnsFreshRecommendation(displayed, at.UtcDateTime.AddMinutes(2).AddTicks(1)));
        }
    }

    [Fact]
    public void The_existing_manual_UI_rechecks_the_exact_shortlist_before_pair_read_and_before_confirmation()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.SimpleManualAdoption.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        const string gate = "if (!await ConfirmCurrentCohortAsync()) return;";
        int readGate = view.IndexOf(gate, StringComparison.Ordinal);
        int pairRead = view.IndexOf("await workflow.PrepareAsync", StringComparison.Ordinal);
        int pairScope = view.IndexOf("compared.PairMatchesRecommendation", StringComparison.Ordinal);
        int show = view.IndexOf("await dialog.ShowAsync() != ContentDialogResult.Primary", StringComparison.Ordinal);
        int confirmGate = view.LastIndexOf(gate, StringComparison.Ordinal);
        int confirm = view.IndexOf("await workflow.ConfirmAsync", StringComparison.Ordinal);
        Assert.True(readGate >= 0 && readGate < pairRead && pairRead < pairScope
            && pairScope < show && show < confirmGate && confirmGate < confirm);
        Assert.Contains("ReferenceEquals(capturedBatch, _simpleCohort)", view);
        Assert.Contains("capturedBatch.WithdrawRecommendation(completed)", view);
        Assert.Contains("requests, peer, ct, trending: true", view);
    }

    private static async Task<Fixture> TwoCompletedRuns()
    {
        var f = new Fixture(0, 1);
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("next_ready", await f.Check());
        Assert.Equal("accepted", await f.Start());
        f.Terminal("Completed");
        Assert.Equal("batch_complete", await f.Check());
        return f;
    }

}
