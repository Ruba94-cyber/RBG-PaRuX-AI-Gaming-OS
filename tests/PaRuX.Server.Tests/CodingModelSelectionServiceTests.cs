using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingModelSelectionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-coding-selection-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store;
    private string _hardware = "hw-a";

    public CodingModelSelectionServiceTests()
    {
        Directory.CreateDirectory(_root);
        _store = new TaskStore(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private CodingModelSelectionService CreateService() => new(
        _store,
        _ => Task.FromResult(new List<CandidateEvidenceDto>
        {
            new() { FileName = "small.gguf", FilePath = @"C:\m\small.gguf", IsCurrentAssignment = true, HardwareCompatible = true },
            new() { FileName = "large.gguf", FilePath = @"C:\m\large.gguf", IsCurrentAssignment = false, HardwareCompatible = true }
        }),
        () => _hardware,
        _root);

    private AgentTaskDto RunningCodingTask(string role = "coding")
    {
        AgentTaskDto task = _store.Create(new CreateAgentTaskRequest { Goal = "Fix the bug", Role = role });
        _store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest { Status = AgentTaskStatus.Running });
        return task;
    }

    private void Finish(AgentTaskDto task, bool verified, double seconds = 120)
    {
        _store.UpdateStatus(task.Id, verified
            ? new UpdateAgentTaskStatusRequest
            {
                Status = AgentTaskStatus.Completed, VerificationStatus = "pass",
                ResultJson = "{\"verifiedByCommand\":true,\"agentElapsedSeconds\":" + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}"
            }
            : new UpdateAgentTaskStatusRequest
            {
                Status = AgentTaskStatus.Failed, VerificationStatus = "fail",
                ResultJson = "{\"verifiedByCommand\":false,\"verificationAvailable\":true}"
            });
    }

    private CodingModelSelectionService CreateRevisionService(
        Func<long> revision, Func<Task<bool>> observedFit)
    {
        const string assigned = "/fixture/small.gguf";
        const string challenger = "/fixture/large.gguf";
        var service = new CodingModelSelectionService(_store, async _ =>
        {
            bool fit = await observedFit();
            return
            [
                new() { FileName = "small.gguf", FilePath = assigned, IsCurrentAssignment = true, HardwareCompatible = true },
                new() { FileName = "large.gguf", FilePath = challenger, IsCurrentAssignment = false, HardwareCompatible = fit }
            ];
        }, () => _hardware, _root, revision);
        service.SetMode(CodingModelSelectionMode.Auto);
        for (int i = 0; i < CodingModelSelector.MinimumAttempts; i++)
        {
            AgentTaskDto baseline = RunningCodingTask();
            service.RecordCodingResolution(assigned, null);
            Finish(baseline, verified: false);
            AgentTaskDto contender = RunningCodingTask();
            service.RecordCodingResolution(challenger, null);
            Finish(contender, verified: true);
        }
        return service;
    }

    [Fact]
    public async Task Warm_measured_coding_choice_is_reused_only_for_the_same_routing_revision()
    {
        long revision = 0;
        int reads = 0;
        CodingModelSelectionService service = CreateRevisionService(() => revision, () =>
        {
            reads++;
            return Task.FromResult(revision == 0);
        });

        CodingModelSelectionDto first = await service.GetDecisionAsync(CancellationToken.None);
        Assert.Equal(CodingModelSelectionMode.Auto, first.EffectiveSource);
        Assert.Same(first, await service.GetDecisionAsync(CancellationToken.None));
        Assert.Equal(1, reads);

        revision++;
        CodingModelSelectionDto next = await service.GetDecisionAsync(CancellationToken.None);
        Assert.Equal(CodingModelSelectionMode.Assigned, next.EffectiveSource);
        Assert.Equal("small.gguf", next.SelectedFileName);
        Assert.Same(next, await service.GetDecisionAsync(CancellationToken.None));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Inflight_positive_coding_fit_is_discarded_after_a_revision_change()
    {
        long revision = 0;
        int reads = 0;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CodingModelSelectionService service = CreateRevisionService(() => revision,
            () => ++reads == 1 ? pending.Task : Task.FromResult(false));

        Task<CodingModelSelectionDto> awaitingFit = service.GetDecisionAsync(CancellationToken.None);
        Assert.False(awaitingFit.IsCompleted);
        Interlocked.Increment(ref revision);
        pending.SetResult(true);

        CodingModelSelectionDto decision = await awaitingFit;
        Assert.Equal(CodingModelSelectionMode.Assigned, decision.EffectiveSource);
        Assert.Equal("small.gguf", decision.SelectedFileName);
        Assert.Same(decision, await service.GetDecisionAsync(CancellationToken.None));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Two_stale_coding_cohorts_leave_no_warm_automatic_choice_and_allow_a_stable_retry()
    {
        long revision = 0;
        int reads = 0;
        CodingModelSelectionService service = CreateRevisionService(() => revision, () =>
        {
            if (++reads <= 2) revision++;
            return Task.FromResult(true);
        });

        CodingModelSelectionDto fallback = await service.GetDecisionAsync(CancellationToken.None);
        Assert.Equal(CodingModelSelectionMode.Auto, fallback.Mode);
        Assert.Equal(CodingModelSelectionMode.Assigned, fallback.EffectiveSource);
        Assert.Null(fallback.SelectedFileName);
        Assert.Empty(fallback.Candidates);
        Assert.Contains("execution profile changed", fallback.Reason, StringComparison.Ordinal);
        Assert.Equal(2, reads);

        CodingModelSelectionDto stable = await service.GetDecisionAsync(CancellationToken.None);
        Assert.Equal("large.gguf", stable.SelectedFileName);
        Assert.Equal(CodingModelSelectionMode.Auto, stable.EffectiveSource);
        Assert.Equal(3, reads);
    }

    [Fact]
    public void Outcomes_come_from_core_task_state_attributed_to_the_model_that_served_the_task()
    {
        CodingModelSelectionService service = CreateService();
        AgentTaskDto verified = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\large.gguf", "auto: test");
        Finish(verified, verified: true);
        AgentTaskDto failed = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\small.gguf", null);
        _store.AppendLog(failed.Id, "Step 4: invalid action protocol — missing field");
        Finish(failed, verified: false);

        List<CodingModelSelector.Outcome> outcomes = service.CollectOutcomes("hw-a");

        Assert.Equal(2, outcomes.Count);
        Assert.Contains(outcomes, o => o.FileName == "large.gguf" && o.Verified && !o.ProtocolTrouble && o.WallSeconds == 120);
        Assert.Contains(outcomes, o => o.FileName == "small.gguf" && !o.Verified && o.ProtocolTrouble);
        Assert.Contains(_store.GetLogs(verified.Id), l => l.Message.StartsWith("Coding model: large.gguf — auto: test", StringComparison.Ordinal));
    }

    [Fact]
    public void Cancelled_infrastructure_mixed_other_hardware_and_non_coding_tasks_are_not_model_evidence()
    {
        CodingModelSelectionService service = CreateService();
        AgentTaskDto cancelled = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\small.gguf", null);
        _store.UpdateStatus(cancelled.Id, new UpdateAgentTaskStatusRequest { Status = AgentTaskStatus.Cancelled });

        AgentTaskDto infra = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\small.gguf", null);
        _store.UpdateStatus(infra.Id, new UpdateAgentTaskStatusRequest { Status = AgentTaskStatus.Failed, Stage = "Coding sandbox unavailable" });

        AgentTaskDto mixed = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\small.gguf", null);
        service.RecordCodingResolution(@"C:\m\large.gguf", null);
        Finish(mixed, verified: true);


        AgentTaskDto verifierOnly = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\large.gguf", null);
        _store.UpdateStatus(verifierOnly.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Completed, VerificationStatus = "pass",
            ResultJson = "{\"verifiedByCommand\":false,\"agentElapsedSeconds\":30}"
        });

        AgentTaskDto verifierError = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\large.gguf", null);
        _store.UpdateStatus(verifierError.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Failed, VerificationStatus = "error", Stage = "Verification crashed"
        });

        AgentTaskDto concurrentA = RunningCodingTask();
        AgentTaskDto concurrentB = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\large.gguf", null);
        Finish(concurrentA, verified: true);
        Finish(concurrentB, verified: true);

        AgentTaskDto review = RunningCodingTask(role: "review");
        service.RecordCodingResolution(@"C:\m\large.gguf", null);
        Finish(review, verified: true);

        Assert.Empty(service.CollectOutcomes("hw-a"));

        // Another GPU (e.g. an external GPU attached later): a new Core instance fingerprints it
        // and its evidence stays separate from the first hardware's.
        _hardware = "hw-b";
        CodingModelSelectionService otherCore = CreateService();
        AgentTaskDto otherHardware = RunningCodingTask();
        otherCore.RecordCodingResolution(@"C:\m\large.gguf", null);
        Finish(otherHardware, verified: true);
        Assert.Single(otherCore.CollectOutcomes("hw-b"));
        Assert.Empty(otherCore.CollectOutcomes("hw-a"));
    }

    [Fact]
    public void Verifier_fail_without_deterministic_verification_and_repair_timing_are_not_trusted()
    {
        CodingModelSelectionService service = CreateService();
        AgentTaskDto untestable = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\small.gguf", null);
        _store.UpdateStatus(untestable.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Failed, VerificationStatus = "fail",
            ResultJson = "{\"verifiedByCommand\":false,\"verificationAvailable\":false}"
        });
        AgentTaskDto repaired = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\large.gguf", null);
        _store.UpdateStatus(repaired.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Completed, VerificationStatus = "pass",
            ResultJson = "{\"verifiedByCommand\":true,\"verificationAvailable\":true,\"repairAttempt\":1,\"agentElapsedSeconds\":15}"
        });

        CodingModelSelector.Outcome outcome = Assert.Single(service.CollectOutcomes("hw-a"));
        Assert.Equal("large.gguf", outcome.FileName);
        Assert.True(outcome.Verified);
        Assert.Equal(0, outcome.WallSeconds);
    }

    [Fact]
    public void Cancellation_is_neutral_even_after_model_steps()
    {
        CodingModelSelectionService service = CreateService();
        AgentTaskDto slow = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\large.gguf", null);
        _store.AppendLog(slow.Id, "Step 1: read_file \"src/A.cs\"");
        _store.UpdateStatus(slow.Id, new UpdateAgentTaskStatusRequest { Status = AgentTaskStatus.Cancelled, Stage = "Coding agent stopped" });
        AgentTaskDto early = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\large.gguf", null);
        _store.UpdateStatus(early.Id, new UpdateAgentTaskStatusRequest { Status = AgentTaskStatus.Cancelled });

        // Universal STOP, a change of mind or an external time limit say nothing reliable about
        // the model; loops end as "paused without verification", which does count.
        Assert.Empty(service.CollectOutcomes("hw-a"));
    }

    [Fact]
    public void Unverified_pause_counts_against_the_model_that_produced_it()
    {
        CodingModelSelectionService service = CreateService();
        AgentTaskDto task = RunningCodingTask();
        service.RecordCodingResolution(@"C:\m\small.gguf", null);
        _store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Failed, Stage = "Coding attempt paused without verification"
        });

        CodingModelSelector.Outcome outcome = Assert.Single(service.CollectOutcomes("hw-a"));
        Assert.False(outcome.Verified);
        Assert.Equal("small.gguf", outcome.FileName);
    }

    [Fact]
    public void Stored_Windows_path_evidence_is_read_as_a_leaf_without_rewriting_history()
    {
        AgentTaskDto task = RunningCodingTask();
        Finish(task, verified: true);
        string record = Path.Combine(_root, "coding-model-attribution.json");
        const string historicalPath = @"Q:\fixture-private\large.gguf";
        string serialized = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new CodingModelSelectionService.Attribution
            {
                TaskId = task.Id, FileName = historicalPath, ModelPath = historicalPath,
                HardwareFingerprint = "hw-a", FirstUtc = DateTime.UtcNow
            }
        });
        File.WriteAllText(record, serialized);

        CodingModelSelector.Outcome outcome = Assert.Single(CreateService().CollectOutcomes("hw-a"));
        Assert.Equal("large.gguf", outcome.FileName);
        Assert.True(outcome.Verified);
        Assert.Equal(serialized, File.ReadAllText(record));
    }

    [Fact]
    public void Same_leaf_on_distinct_paths_is_not_pooled_within_or_across_tasks()
    {
        CodingModelSelectionService service = CreateService();
        const string assigned = @"Q:\fixture-private\small.gguf";
        const string distinct = "/fixture-distinct/small.gguf";
        AgentTaskDto ambiguous = RunningCodingTask();
        service.RecordCodingResolution(assigned, null);
        service.RecordCodingResolution(distinct, null);
        Finish(ambiguous, verified: true);
        Assert.Empty(service.CollectOutcomes("hw-a"));

        AgentTaskDto first = RunningCodingTask();
        service.RecordCodingResolution(assigned, null);
        Finish(first, verified: true);
        Assert.Equal("small.gguf", Assert.Single(service.CollectOutcomes("hw-a")).FileName);

        AgentTaskDto second = RunningCodingTask();
        service.RecordCodingResolution(distinct, null);
        Finish(second, verified: true);
        Assert.Empty(service.CollectOutcomes("hw-a"));
        Assert.All(_store.GetLogs(first.Id), l => Assert.DoesNotContain("fixture-private", l.Message));
    }

    [Fact]
    public void Invalid_leaf_is_not_an_outcome_or_a_log_path()
    {
        CodingModelSelectionService service = CreateService();
        AgentTaskDto task = RunningCodingTask();
        service.RecordCodingResolution(@"Q:\fixture-private\", null);
        Finish(task, verified: true);

        Assert.Empty(service.CollectOutcomes("hw-a"));
        Assert.DoesNotContain(_store.GetLogs(task.Id), l => l.Message.Contains("fixture-private", StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_leaf_cannot_be_relabelled_after_restart()
    {
        AgentTaskDto task = RunningCodingTask();
        CreateService().RecordCodingResolution(@"Q:\fixture-private\", null);
        CodingModelSelectionService restarted = CreateService();
        restarted.RecordCodingResolution(@"Q:\fixture-private\large.gguf", null);
        Finish(task, verified: true);

        Assert.Empty(restarted.CollectOutcomes("hw-a"));
    }

    [Fact]
    public async Task A_shared_leaf_in_the_inventory_does_not_vote_for_both_physical_candidates()
    {
        var service = new CodingModelSelectionService(
            _store,
            _ => Task.FromResult(new List<CandidateEvidenceDto>
            {
                new() { FileName = "small.gguf", FilePath = "/fixture/small.gguf", IsCurrentAssignment = true, HardwareCompatible = true },
                new() { FileName = "large.gguf", FilePath = "/fixture/large.gguf", IsCurrentAssignment = false, HardwareCompatible = true },
                new() { FileName = "large.gguf", FilePath = "/fixture-distinct/large.gguf", IsCurrentAssignment = false, HardwareCompatible = true }
            }),
            () => _hardware,
            _root);
        for (int i = 0; i < 3; i++)
        {
            AgentTaskDto small = RunningCodingTask();
            service.RecordCodingResolution("/fixture/small.gguf", null);
            Finish(small, verified: i == 0);
            AgentTaskDto large = RunningCodingTask();
            service.RecordCodingResolution("/fixture/large.gguf", null);
            Finish(large, verified: true);
        }

        Assert.Equal(6, service.CollectOutcomes("hw-a").Count);
        CodingModelSelectionDto decision = await service.GetDecisionAsync(CancellationToken.None, refresh: true);
        Assert.Equal(CodingModelSelectionMode.Assigned, decision.EffectiveSource);
        Assert.Equal("/fixture/small.gguf", decision.SelectedFilePath);
        Assert.All(decision.Candidates.Where(c => c.FileName == "large.gguf"), c => Assert.Equal(0, c.Attempts));
    }

    [Fact]
    public async Task Historical_same_leaf_at_a_different_path_does_not_promote_the_current_file()
    {
        CodingModelSelectionService service = CreateService();
        for (int i = 0; i < 3; i++)
        {
            AgentTaskDto small = RunningCodingTask();
            service.RecordCodingResolution(@"C:\m\small.gguf", null);
            Finish(small, verified: i == 0);
            AgentTaskDto otherLarge = RunningCodingTask();
            service.RecordCodingResolution(@"Q:\fixture-archive\large.gguf", null);
            Finish(otherLarge, verified: true);
        }

        Assert.Equal(3, service.CollectOutcomes("hw-a").Count(o => o.FileName == "large.gguf" && o.Verified));
        CodingModelSelectionDto decision = await service.GetDecisionAsync(CancellationToken.None, refresh: true);
        Assert.Equal(CodingModelSelectionMode.Assigned, decision.EffectiveSource);
        Assert.Equal(@"C:\m\small.gguf", decision.SelectedFilePath);
        Assert.Equal(0, Assert.Single(decision.Candidates, c => c.FileName == "large.gguf").Attempts);
    }

    [Theory]
    [InlineData(null, "excluded: hardware fit is not confirmed")]
    [InlineData(false, "excluded: does not fit this hardware")]
    [InlineData(true, "ranked")]
    public async Task Measured_coding_challenger_requires_positive_fit(bool? fit, string expectedStatus)
    {
        const string assignedPath = "/fixture/small.gguf";
        const string challengerPath = "/fixture/large.gguf";
        var service = new CodingModelSelectionService(
            _store,
            _ => Task.FromResult(new List<CandidateEvidenceDto>
            {
                new() { FileName = "small.gguf", FilePath = assignedPath, IsCurrentAssignment = true, HardwareCompatible = true },
                new() { FileName = "large.gguf", FilePath = challengerPath, IsCurrentAssignment = false, HardwareCompatible = fit }
            }),
            () => _hardware,
            _root);
        service.SetMode(CodingModelSelectionMode.Auto);
        for (int i = 0; i < CodingModelSelector.MinimumAttempts; i++)
        {
            AgentTaskDto assigned = RunningCodingTask();
            service.RecordCodingResolution(assignedPath, null);
            Finish(assigned, verified: i == 0);
            AgentTaskDto challenger = RunningCodingTask();
            service.RecordCodingResolution(challengerPath, null);
            Finish(challenger, verified: true);
        }

        CodingModelSelectionDto decision = await service.GetDecisionAsync(CancellationToken.None, refresh: true);

        Assert.Equal(fit == true ? CodingModelSelectionMode.Auto : CodingModelSelectionMode.Assigned, decision.EffectiveSource);
        Assert.Equal(fit == true ? challengerPath : assignedPath, decision.SelectedFilePath);
        CodingModelScoreDto score = Assert.Single(decision.Candidates, c => c.FilePath == challengerPath);
        Assert.Equal(fit == true, score.HardwareCompatible);
        Assert.Equal(expectedStatus, score.Status);
        Assert.Equal(CodingModelSelector.MinimumAttempts, score.Verified);
    }

    [Fact]
    public async Task Decision_uses_measured_outcomes_and_mode_is_persisted()
    {
        CodingModelSelectionService service = CreateService();
        for (int i = 0; i < 3; i++)
        {
            AgentTaskDto small = RunningCodingTask();
            service.RecordCodingResolution(@"C:\m\small.gguf", null);
            Finish(small, verified: i == 0);
            AgentTaskDto large = RunningCodingTask();
            service.RecordCodingResolution(@"C:\m\large.gguf", null);
            Finish(large, verified: true);
        }

        CodingModelSelectionDto auto = await service.GetDecisionAsync(CancellationToken.None, refresh: true);
        Assert.Equal(CodingModelSelectionMode.Auto, auto.EffectiveSource);
        Assert.Equal("large.gguf", auto.SelectedFileName);
        Assert.Equal(@"C:\m\large.gguf", auto.SelectedFilePath);

        service.SetMode("assigned");
        CodingModelSelectionDto assigned = await CreateService().GetDecisionAsync(CancellationToken.None, refresh: true);
        Assert.Equal(CodingModelSelectionMode.Assigned, assigned.Mode);
        Assert.Equal("small.gguf", assigned.SelectedFileName);
        Assert.Throws<InvalidDataException>(() => service.SetMode("fastest"));
    }
}
