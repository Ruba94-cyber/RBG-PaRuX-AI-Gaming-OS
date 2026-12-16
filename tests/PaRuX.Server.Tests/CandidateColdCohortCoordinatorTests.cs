using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateColdCohortCoordinatorTests : IDisposable
{
    private static readonly DateTime Utc = new(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);
    private readonly TestClock _clock = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-private-cohort-" + Guid.NewGuid().ToString("N"));
    private readonly CandidateColdCohortStore _admission;
    private readonly CandidateColdReceiptStore _receipts;
    private readonly CandidateColdCohort _reservation;
    private readonly Port _port;
    private readonly Lease _lease;
    private readonly CandidateColdCohortCoordinator _coordinator;

    public CandidateColdCohortCoordinatorTests()
    {
        _admission = new(_root);
        Assert.Equal(0, _admission.RecoverInterrupted(Utc));
        _receipts = new(_root);
        _reservation = CandidateColdCohort.TryReserve(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Utc, Utc.AddMinutes(20), Witness(Utc))!;
        _lease = new(_reservation.CohortId);
        _port = new()
        {
            Witness = (_, _) => Task.FromResult<ColdCohortWitness?>(Witness(_clock.GetUtcNow().UtcDateTime)),
            Run = (side, id, _, _) => Task.FromResult(Commit(side, id))
        };
        _coordinator = new(_admission, _receipts, _port, _clock);
    }

    [Fact]
    public async Task Exactly_one_reference_then_challenger_is_durably_running_before_each_inert_dispatch()
    {
        var seen = new List<ColdCohortSide>();
        _port.Run = (side, id, pin, _) =>
        {
            var stored = Assert.Single(_admission.Read());
            seen.Add(side);
            if (side == ColdCohortSide.Reference)
            {
                Assert.Equal(ColdCohortPhase.Running, stored.Reference.Phase);
                Assert.Equal(ColdCohortPhase.Reserved, stored.Challenger.Phase);
                Assert.Equal(_reservation.Reference.AttemptId, id);
                Assert.Equal(_reservation.AdmittedWitness.Reference.File, pin);
            }
            else
            {
                Assert.Equal(ColdCohortPhase.Observed, stored.Reference.Phase);
                Assert.Equal(ColdCohortPhase.Running, stored.Challenger.Phase);
                Assert.Equal(_reservation.Challenger.AttemptId, id);
                Assert.Equal(_reservation.AdmittedWitness.Challenger.File, pin);
            }
            _clock.Advance(1, 1);
            return Task.FromResult(Commit(side, id));
        };

        Assert.Equal(ColdCohortRunOutcome.Inspectable, await Run());
        Assert.Equal(new[] { ColdCohortSide.Reference, ColdCohortSide.Challenger }, seen);
        Assert.Equal(5, _port.Observations);
        Assert.True(Assert.Single(_admission.Read()).IsTerminal);
        Assert.Equal(2, _receipts.Read().Count);
        Assert.Equal(ColdCohortRunOutcome.Contended, await Run());
        Assert.Equal(2, _port.Runs);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("unknown")]
    [InlineData("no-stored-receipt")]
    [InlineData("different-returned-receipt")]
    [InlineData("warm")]
    [InlineData("host-changed")]
    [InlineData("between-sides")]
    [InlineData("unsupported")]
    public async Task Inconclusive_or_replaced_reference_cannot_start_the_challenger(string scenario)
    {
        _port.Witness = (_, _) =>
        {
            var witness = Witness(_clock.GetUtcNow().UtcDateTime);
            if (scenario == "unsupported") return Task.FromResult<ColdCohortWitness?>(null);
            return Task.FromResult<ColdCohortWitness?>(scenario == "host-changed" && _port.Observations == 2
                || scenario == "between-sides" && _port.Observations == 3
                ? witness with { ContinuitySha256 = new string('1', 64) } : witness);
        };
        _port.Run = (side, id, _, _) => Task.FromResult(scenario switch
        {
            "failed" => new CandidateColdRunResult("Failed", false, null),
            "cancelled" => new CandidateColdRunResult("Cancelled", false, null),
            "unknown" => new CandidateColdRunResult("Completed", false, null),
            "no-stored-receipt" => new CandidateColdRunResult("Completed", true, FakeReceipt(side, id)),
            "different-returned-receipt" => Commit(side, id) with { Receipt = FakeReceipt(side, Guid.NewGuid()) },
            "warm" => Commit(side, id, warm: true),
            _ => Commit(side, id)
        });
        Assert.NotEqual(ColdCohortRunOutcome.Inspectable, await Run());
        var ended = Assert.Single(_admission.Read());
        Assert.True(ended.IsTerminal);
        Assert.Equal(scenario == "between-sides" ? ColdCohortPhase.Unavailable : ColdCohortPhase.NotRun,
            ended.Challenger.Phase);
        Assert.Equal(scenario == "unsupported" ? 0 : 1, _port.Runs);
    }

    [Theory]
    [InlineData("monotonic-budget")]
    [InlineData("absolute-deadline")]
    [InlineData("wall-rollback")]
    [InlineData("monotonic-rollback")]
    [InlineData("revoked")]
    public async Task Deadline_or_lease_fence_never_uses_a_late_result_for_a_second_dispatch(string scenario)
    {
        _port.Run = (side, id, _, _) =>
        {
            var receipt = Commit(side, id);
            switch (scenario)
            {
                case "monotonic-budget": _clock.Advance(31, 1); break;
                case "absolute-deadline": _clock.Advance(1, 1201); break;
                case "wall-rollback": _clock.Advance(1, -1); break;
                case "monotonic-rollback": _clock.Advance(-1, 1); break;
                case "revoked": _lease.Current = false; break;
            }
            return Task.FromResult(receipt);
        };
        var outcome = await Run(TimeSpan.FromSeconds(30));
        Assert.Equal(scenario switch
        {
            "wall-rollback" or "monotonic-rollback" => ColdCohortRunOutcome.ClockUntrustworthy,
            "revoked" => ColdCohortRunOutcome.Interrupted,
            _ => ColdCohortRunOutcome.DeadlineExceeded
        }, outcome);
        Assert.Equal(1, _port.Runs);
        var row = Assert.Single(_admission.Read());
        Assert.Equal(outcome == ColdCohortRunOutcome.ClockUntrustworthy ? ColdCohortPhase.Running : ColdCohortPhase.Interrupted,
            row.Reference.Phase);
    }

    [Fact]
    public async Task Cumulative_budget_is_not_reset_for_the_challenger()
    {
        _port.Run = (side, id, _, _) =>
        {
            _clock.Advance(20, 1);
            return Task.FromResult(Commit(side, id));
        };
        Assert.Equal(ColdCohortRunOutcome.DeadlineExceeded, await Run(TimeSpan.FromSeconds(30)));
        Assert.Equal(2, _port.Runs);
        var row = Assert.Single(_admission.Read());
        Assert.Equal(ColdCohortPhase.Observed, row.Reference.Phase);
        Assert.Equal(ColdCohortPhase.Interrupted, row.Challenger.Phase);
    }

    [Fact]
    public async Task Cancel_waits_for_inert_runner_cleanup_before_owner_can_release_its_slot()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _port.Run = async (_, _, _, token) =>
        {
            using var observe = token.Register(() => sawCancel.SetResult());
            entered.SetResult();
            await cleaned.Task;
            return new("Cancelled", false, null);
        };
        var task = Run(token: cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await sawCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(task.IsCompleted);
        }
        finally { cleaned.TrySetResult(); }
        Assert.Equal(ColdCohortRunOutcome.Interrupted, await task);
        Assert.Equal(1, _port.Runs);
        Assert.True(Assert.Single(_admission.Read()).IsTerminal);
    }

    [Fact]
    public async Task Wrong_or_revoked_lease_does_not_persist_or_dispatch()
    {
        using var wrong = new Lease(Guid.NewGuid());
        Assert.Equal(ColdCohortRunOutcome.InvalidReservation,
            await _coordinator.AcquireAsync(_reservation, wrong, TimeSpan.FromMinutes(1), CancellationToken.None));
        _lease.Revoke();
        Assert.Equal(ColdCohortRunOutcome.Interrupted, await Run());
        Assert.Empty(_admission.Read());
        Assert.Equal(0, _port.Observations);
        Assert.Equal(0, _port.Runs);
    }

    [Fact]
    public async Task Lost_retained_reference_is_not_replaced_or_followed_by_a_challenger()
    {
        _port.Witness = (_, _) =>
        {
            if (_port.Observations == 3)
                File.Delete(Path.Combine(_root, CandidateColdReceiptStore.FileName));
            return Task.FromResult<ColdCohortWitness?>(Witness(_clock.GetUtcNow().UtcDateTime));
        };
        Assert.Equal(ColdCohortRunOutcome.ReceiptUnavailable, await Run());
        var stored = Assert.Single(_admission.Read());
        Assert.Equal(ColdCohortPhase.Observed, stored.Reference.Phase);
        Assert.Equal(ColdCohortPhase.Unavailable, stored.Challenger.Phase);
        Assert.Equal(1, _port.Runs);
    }

    [Fact]
    public async Task Losing_exact_store_CAS_never_replaces_the_other_terminal_or_dispatches_the_peer()
    {
        _port.Run = (side, id, _, _) =>
        {
            var written = Commit(side, id);
            var running = Assert.Single(_admission.Read());
            var obsolete = running.TryAbandon(side, id, _clock.GetUtcNow().UtcDateTime, ColdCohortPhase.Interrupted)!;
            Assert.Equal(ColdCohortWriteOutcome.Applied, _admission.TryReplace(running, obsolete));
            return Task.FromResult(written);
        };
        Assert.Equal(ColdCohortRunOutcome.Contended, await Run());
        var stored = Assert.Single(_admission.Read());
        Assert.Equal(ColdCohortPhase.Interrupted, stored.Reference.Phase);
        Assert.Equal(ColdCohortPhase.NotRun, stored.Challenger.Phase);
        Assert.Equal(1, _port.Runs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Final_read_does_not_borrow_mismatched_witness_or_newer_exact_attempt(bool changedWitness)
    {
        _port.Witness = (_, _) =>
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            if (_port.Observations == 5 && changedWitness)
                return Task.FromResult<ColdCohortWitness?>(Witness(now) with { ContinuitySha256 = new string('c', 64) });
            if (_port.Observations == 5)
            {
                var newer = FakeReceipt(ColdCohortSide.Reference, Guid.NewGuid()) with
                    { Status = "Unavailable", FailureReason = null, Samples = [] };
                Assert.True(_receipts.TryAdd(newer, () => true));
            }
            return Task.FromResult<ColdCohortWitness?>(Witness(now));
        };
        Assert.Equal(ColdCohortRunOutcome.NotComparable, await Run());
        var saved = Assert.Single(_admission.Read());
        Assert.Equal(ColdCohortPhase.Observed, saved.Reference.Phase);
        Assert.Equal(ColdCohortPhase.Observed, saved.Challenger.Phase);
        Assert.Equal(changedWitness ? 2 : 3, _receipts.Read().Count);
    }

    private Task<ColdCohortRunOutcome> Run(TimeSpan? budget = null, CancellationToken token = default) =>
        _coordinator.AcquireAsync(_reservation, _lease, budget ?? TimeSpan.FromMinutes(2), token);

    private CandidateColdRunResult Commit(ColdCohortSide side, Guid id, bool warm = false)
    {
        var receipt = FakeReceipt(side, id);
        if (warm) { receipt.Samples[0].CachedPromptTokens = 1; receipt.Samples[0].WholePromptTokens = 21; }
        Assert.True(_receipts.TryAdd(receipt, () => true, new CandidateColdPublicationGate()));
        return new("Completed", true, receipt);
    }

    private CandidateColdReceipt FakeReceipt(ColdCohortSide side, Guid id)
    {
        var selection = side == ColdCohortSide.Reference ? _reservation.AdmittedWitness.Reference : _reservation.AdmittedWitness.Challenger;
        var launch = selection.Launch;
        return new(id, _clock.GetUtcNow().UtcDateTime, _reservation.RecipeSha256,
            Identity(side), new CandidateEvaluationEnvironment
            {
                ConfigurationFingerprint = launch.LaunchFingerprint, HardwareFingerprint = launch.HardwareFingerprint,
                RuntimeFingerprint = launch.RuntimeFingerprint, BinaryFingerprint = launch.BinaryFingerprint,
                WorkloadFingerprint = "performance-workload-sha256:" + _reservation.RecipeSha256
            }, "Completed", null, Enumerable.Range(1, 3).Select(repetition => new CandidatePerformanceSample
            {
                Repetition = repetition, Outcome = "pass", FinishReason = "stop", PromptTokens = 20,
                CachedPromptTokens = 0, WholePromptTokens = 20, PromptMilliseconds = 120, GeneratedTokens = 20,
                DecodeMilliseconds = 120, CompletionMilliseconds = 300, TimeToFirstTokenMilliseconds = 120
            }).ToArray());
    }

    private static ColdCohortWitness Witness(DateTime now) =>
        new(now, new string('a', 64), Plan(ColdCohortSide.Reference), Plan(ColdCohortSide.Challenger));
    private static ColdCohortPlan Plan(ColdCohortSide side)
    {
        var identity = Identity(side);
        return new(ColdCohortFile.Capture(identity, new(identity.Revision, identity.LocalSha256, identity.SizeBytes))!,
            new("text-vulkan", "hw2-sha256:" + new string('a', 64), "text-vulkan:b102",
                "rtv2-sha256:" + new string('b', 64), "ld1-sha256:" + new string('c', 64)));
    }

    private static CandidateEvidenceIdentity Identity(ColdCohortSide side)
    {
        bool reference = side == ColdCohortSide.Reference;
        string file = reference ? "reference.gguf" : "challenger.gguf";
        string repo = reference ? "org/reference" : "org/challenger";
        string revision = new('a', 40);
        return new()
        {
            CandidateKey = ModelDiscoveryIdentity.Key(repo, revision, file), Provider = ModelDiscoveryIdentity.Provider,
            RepoId = repo, Revision = revision, RepoFilePath = file, ManagedFileName = file,
            PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, file), SizeBytes = 100,
            LocalSha256 = new(reference ? 'e' : 'f', 64)
        };
    }

    private sealed class TestClock : TimeProvider
    {
        private long _elapsed;
        private DateTimeOffset _wall = new(Utc);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed;
        public override DateTimeOffset GetUtcNow() => _wall;
        internal void Advance(int monotonicSeconds, int wallSeconds)
        {
            _elapsed += TimeSpan.FromSeconds(monotonicSeconds).Ticks;
            _wall = _wall.AddSeconds(wallSeconds);
        }
    }

    private sealed class Lease(Guid id) : IColdCohortExecutionLease, IDisposable
    {
        private readonly CancellationTokenSource _revocation = new();
        public Guid CohortId => id;
        public bool Current { get; set; } = true;
        public bool IsCurrent => Current;
        public CancellationToken Revoked => _revocation.Token;
        internal void Revoke() => _revocation.Cancel();
        public void Dispose() => _revocation.Dispose();
    }

    private sealed class Port : IColdCohortExecutionPort
    {
        internal int Observations { get; private set; }
        internal int Runs { get; private set; }
        internal required Func<CandidateColdCohort, CancellationToken, Task<ColdCohortWitness?>> Witness { get; set; }
        internal required Func<ColdCohortSide, Guid, ColdCohortFile, CancellationToken, Task<CandidateColdRunResult>> Run { get; set; }
        public Task<ColdCohortWitness?> ObserveAsync(CandidateColdCohort state, CancellationToken token)
        {
            Observations++;
            return Witness(state, token);
        }
        public Task<CandidateColdRunResult> RunReviewedAsync(ColdCohortSide side, Guid id, ColdCohortFile file, CancellationToken token)
        {
            Runs++;
            return Run(side, id, file, token);
        }
    }

    public void Dispose()
    {
        _lease.Dispose();
        _admission.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
