using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateColdCohortTests
{
    private static readonly DateTime T = new(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);
    private static readonly Guid CohortId = Guid.Parse("11111111111111111111111111111111");
    private static readonly Guid ReferenceId = Guid.Parse("22222222222222222222222222222222");
    private static readonly Guid ChallengerId = Guid.Parse("33333333333333333333333333333333");
    private static readonly ColdCohortLaunch Launch = new("text-vulkan", "hw2-sha256:" + new string('a', 64),
        "text-vulkan:b101", "rtv2-sha256:" + new string('b', 64), "ld1-sha256:" + new string('c', 64));
    private static readonly ColdCohortWitness Witness = new(T, new string('d', 64),
        new(File(ColdCohortSide.Reference), Launch), new(File(ColdCohortSide.Challenger), Launch));

    [Theory]
    [InlineData("attempt-collision")]
    [InlineData("same-candidate")]
    [InlineData("aliases-on-windows")]
    [InlineData("same-bytes")]
    [InlineData("different-launch")]
    [InlineData("vulkan-tag-empty")]
    [InlineData("different-backend")]
    [InlineData("stale-witness")]
    [InlineData("future-witness")]
    [InlineData("overlong")]
    [InlineData("raw-continuity")]
    public void Initial_envelope_refuses_ambiguous_identity_or_incomparable_scope(string scenario)
    {
        Guid challengerAttempt = scenario == "attempt-collision" ? ReferenceId : ChallengerId;
        var witness = scenario switch
        {
            "same-candidate" => Witness with { Challenger = Witness.Reference },
            "aliases-on-windows" => Witness with { Challenger = new(File(ColdCohortSide.Challenger, "REF.gguf"), Launch) },
            "same-bytes" => Witness with { Challenger = new(File(ColdCohortSide.Challenger, hash: 'e'), Launch) },
            "different-launch" => Witness with { Challenger = Witness.Challenger with
                { Launch = Launch with { LaunchFingerprint = "ld1-sha256:" + new string('a', 64) } } },
            "different-backend" => Witness with { Challenger = Witness.Challenger with
                { Launch = Launch with { Backend = "text-cuda", RuntimeFingerprint = "text-cuda:b101" } } },
            "vulkan-tag-empty" => Witness with { Reference = Witness.Reference with
                { Launch = Launch with { RuntimeFingerprint = "text-vulkan:" } },
                Challenger = Witness.Challenger with { Launch = Launch with { RuntimeFingerprint = "text-vulkan:" } } },
            "stale-witness" => Witness with { ObservedUtc = T.AddSeconds(-31) },
            "future-witness" => Witness with { ObservedUtc = T.AddTicks(1) },
            "raw-continuity" => Witness with { ContinuitySha256 = "not a digest" },
            _ => Witness
        };
        var result = CandidateColdCohort.TryReserve(CohortId, ReferenceId, challengerAttempt, T,
            T.AddMinutes(scenario == "overlong" ? 21 : 20), witness);
        Assert.Null(result);
    }

    [Fact]
    public void Publisher_file_capture_requires_exact_pin_and_one_file()
    {
        var exact = Identity(ColdCohortSide.Reference);
        var reviewed = Pin(exact);
        Assert.NotNull(ColdCohortFile.Capture(exact, reviewed));
        Assert.Null(ColdCohortFile.Capture(exact, reviewed with { SizeBytes = 99 }));
        Assert.Null(ColdCohortFile.Capture(Identity(ColdCohortSide.Reference, "ref-00001-of-00002.gguf"), reviewed));
        exact.PinnedSourceUrl = "https://example.invalid/model";
        Assert.Null(ColdCohortFile.Capture(exact, reviewed));
    }

    [Fact]
    public void Exact_reservation_and_reference_first_order_are_immutable()
    {
        var reserved = Reserve();
        Assert.Null(reserved.TryStart(ColdCohortSide.Challenger, ChallengerId, At(1), AtWitness(1)));
        Assert.Null(reserved.TryStart(ColdCohortSide.Reference, ChallengerId, At(1), AtWitness(1)));
        var running = Assert.IsType<CandidateColdCohort>(reserved.TryStart(ColdCohortSide.Reference, ReferenceId, At(1), AtWitness(1)));
        Assert.Equal(ColdCohortPhase.Reserved, reserved.Reference.Phase);
        Assert.Equal(ColdCohortPhase.Running, running.Reference.Phase);
        Assert.Null(running.TryStart(ColdCohortSide.Reference, ReferenceId, At(2), AtWitness(2)));
        Assert.Null(running.TryStart(ColdCohortSide.Challenger, ChallengerId, At(2), AtWitness(2)));
        var finished = FinishReference(running, Receipt(ColdCohortSide.Reference, At(2)));
        Assert.Null(finished.TryStart(ColdCohortSide.Challenger, ChallengerId, At(2), AtWitness(1)));
        Assert.NotNull(finished.TryStart(ColdCohortSide.Challenger, ChallengerId, At(3), AtWitness(3)));
        Assert.Null(finished.TryFinish(ColdCohortSide.Reference, ReferenceId, At(3), ColdCohortPhase.Observed, null, AtWitness(3)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-job")]
    [InlineData("warm")]
    [InlineData("unknown")]
    [InlineData("censored")]
    [InlineData("stale-identity")]
    [InlineData("no-natural-finish")]
    [InlineData("incoherent-prompt")]
    [InlineData("stale-scope")]
    [InlineData("future-receipt")]
    [InlineData("scope-drift")]
    public void Reference_evidence_refusal_retires_the_unrun_challenger_without_retry(string scenario)
    {
        var running = Reserve().TryStart(ColdCohortSide.Reference, ReferenceId, At(1), AtWitness(1))!;
        var reference = Receipt(ColdCohortSide.Reference, At(2));
        switch (scenario)
        {
            case "wrong-job": reference = reference with { AttemptId = ChallengerId }; break;
            case "warm": reference.Samples[1].CachedPromptTokens = 1; reference.Samples[1].WholePromptTokens = 21; break;
            case "unknown": reference.Samples[1].CachedPromptTokens = null; break;
            case "censored": reference.Samples[1].FinishReason = "length"; break;
            case "stale-identity": reference.Identity.LocalSha256 = new string('1', 64); break;
            case "no-natural-finish": reference.Samples[1].FinishReason = "tool_calls"; break;
            case "incoherent-prompt": reference.Samples[1].WholePromptTokens = 21; break;
            case "future-receipt": reference = reference with { RecordedUtc = At(3) }; break;
            case "scope-drift": reference.Environment!.RuntimeFingerprint = "text-vulkan:b102"; break;
        }
        var ended = running.TryFinish(ColdCohortSide.Reference, ReferenceId, At(2), ColdCohortPhase.Observed,
            scenario == "missing" ? null : reference, scenario == "stale-scope" ? AtWitness(0) : AtWitness(2));
        Assert.Equal(ColdCohortPhase.Unverifiable, ended!.Reference.Phase);
        Assert.Equal(ColdCohortPhase.NotRun, ended.Challenger.Phase);
        Assert.Null(ended.Reference.ReceiptSha256);
        Assert.Null(ended.TryStart(ColdCohortSide.Challenger, ChallengerId, At(3), AtWitness(3)));
    }

    [Theory]
    [InlineData(0)] // Cancelled before it could start.
    [InlineData(1)] // Interrupted after it started.
    [InlineData(2)] // Bounded store unavailable after it started.
    public void Lost_attempts_have_explicit_terminal_tombstones_and_no_implicit_dispatch(int scenario)
    {
        var cohort = Reserve();
        var status = scenario == 0 ? ColdCohortPhase.Cancelled
            : scenario == 1 ? ColdCohortPhase.Interrupted : ColdCohortPhase.Unavailable;
        if (scenario != 0) cohort = cohort.TryStart(ColdCohortSide.Reference, ReferenceId, At(1), AtWitness(1))!;
        var ended = cohort.TryAbandon(ColdCohortSide.Reference, ReferenceId, At(2), status);
        Assert.Equal(status, ended!.Reference.Phase);
        Assert.Equal(ColdCohortPhase.NotRun, ended.Challenger.Phase);
        Assert.Null(ended.Reference.ReceiptSha256);
        Assert.False(ended.CanInspectRetainedDiagnostics([], At(2), AtWitness(2)));
    }

    [Fact]
    public void Real_bounded_store_can_only_supply_the_two_exact_retained_diagnostics()
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-cold-cohort-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new CandidateColdReceiptStore(directory);
            var reference = Receipt(ColdCohortSide.Reference, At(2));
            var challenger = Receipt(ColdCohortSide.Challenger, At(4));
            var cohort = Complete(reference, challenger);
            Assert.False(cohort.CanInspectRetainedDiagnostics(store.Read(), At(5), AtWitness(5)));
            Assert.True(store.TryAdd(reference, () => true, new CandidateColdPublicationGate()));
            Assert.True(store.TryAdd(challenger, () => true, new CandidateColdPublicationGate()));
            Assert.True(cohort.CanInspectRetainedDiagnostics(store.Read(), At(5), AtWitness(5)));
            var unrelated = Receipt(ColdCohortSide.Challenger, At(5)) with { AttemptId = Guid.NewGuid(),
                Identity = Identity(ColdCohortSide.Challenger, "unrelated.gguf") };
            Assert.True(store.TryAdd(unrelated, () => true, new CandidateColdPublicationGate()));
            Assert.True(cohort.CanInspectRetainedDiagnostics(store.Read(), At(6), AtWitness(6)));
            var stale = reference with { AttemptId = Guid.NewGuid(), Status = "Failed", FailureReason = "runtime_failed", RecordedUtc = At(6) };
            Assert.True(store.TryAdd(stale, () => true));
            Assert.False(cohort.CanInspectRetainedDiagnostics(store.Read(), At(6), AtWitness(6)));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Bounded_store_pruning_cannot_resurrect_a_missing_cohort_member()
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-cold-cohort-retention-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new CandidateColdReceiptStore(directory);
            var reference = Receipt(ColdCohortSide.Reference, At(2));
            var challenger = Receipt(ColdCohortSide.Challenger, At(4));
            var cohort = Complete(reference, challenger);
            Assert.True(store.TryAdd(reference, () => true, new CandidateColdPublicationGate()));
            Assert.True(store.TryAdd(challenger, () => true, new CandidateColdPublicationGate()));
            for (int i = 0; i < CandidateColdReceiptStore.MaximumReceipts - 1; i++)
                Assert.True(store.TryAdd(challenger with { AttemptId = Guid.NewGuid(),
                    Identity = Identity(ColdCohortSide.Challenger, "unrelated.gguf") },
                    () => true, new CandidateColdPublicationGate()));
            var snapshot = store.Read();
            Assert.Equal(CandidateColdReceiptStore.MaximumReceipts, snapshot.Count);
            Assert.DoesNotContain(snapshot, row => row.AttemptId == ReferenceId);
            Assert.Contains(snapshot, row => row.AttemptId == ChallengerId);
            Assert.False(cohort.CanInspectRetainedDiagnostics(snapshot, At(5), AtWitness(5)));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("modified-receipt")]
    [InlineData("tied-receipt-time")]
    [InlineData("duplicate-attempt")]
    [InlineData("missing-after-prune")]
    [InlineData("expired")]
    [InlineData("continuity-changed")]
    [InlineData("plans-changed")]
    [InlineData("pre-terminal-witness")]
    public void Read_only_verifier_never_rescues_changed_or_missing_exact_receipts(string scenario)
    {
        var reference = Receipt(ColdCohortSide.Reference, At(2));
        var challenger = Receipt(ColdCohortSide.Challenger, At(4));
        var cohort = Complete(reference, challenger);
        IReadOnlyList<CandidateColdReceipt> rows = [reference, challenger];
        DateTime now = At(5);
        var witness = AtWitness(5);
        switch (scenario)
        {
            case "modified-receipt": challenger.Samples[1].DecodeMilliseconds += 10; break;
            case "tied-receipt-time": rows = [reference, challenger, reference with { AttemptId = Guid.NewGuid() }]; break;
            case "duplicate-attempt": rows = [reference, challenger, reference]; break;
            case "missing-after-prune": rows = [challenger]; break;
            case "expired": now = T.AddMinutes(21); witness = witness with { ObservedUtc = now }; break;
            case "continuity-changed": witness = witness with { ContinuitySha256 = new string('a', 64) }; break;
            case "plans-changed": witness = witness with { Challenger = witness.Challenger with
                { Launch = Launch with { LaunchFingerprint = "ld1-sha256:" + new string('a', 64) } } }; break;
            case "pre-terminal-witness": witness = AtWitness(3); break;
        }
        Assert.False(cohort.CanInspectRetainedDiagnostics(rows, now, witness));
    }

    private static CandidateColdCohort Reserve() => CandidateColdCohort.TryReserve(CohortId, ReferenceId, ChallengerId, T,
        T.AddMinutes(20), Witness)!;
    private static CandidateColdCohort FinishReference(CandidateColdCohort running, CandidateColdReceipt reference) =>
        running.TryFinish(ColdCohortSide.Reference, ReferenceId, At(2), ColdCohortPhase.Observed, reference, AtWitness(2))!;
    private static CandidateColdCohort Complete(CandidateColdReceipt reference, CandidateColdReceipt challenger) =>
        FinishReference(Reserve().TryStart(ColdCohortSide.Reference, ReferenceId, At(1), AtWitness(1))!, reference)
            .TryStart(ColdCohortSide.Challenger, ChallengerId, At(3), AtWitness(3))!
            .TryFinish(ColdCohortSide.Challenger, ChallengerId, At(4), ColdCohortPhase.Observed, challenger, AtWitness(4))!;

    private static DateTime At(int seconds) => T.AddSeconds(seconds);
    private static ColdCohortWitness AtWitness(int seconds) => Witness with { ObservedUtc = At(seconds) };

    private static ColdCohortFile File(ColdCohortSide side, string? name = null, char? hash = null)
    {
        var identity = Identity(side, name, hash);
        return ColdCohortFile.Capture(identity, Pin(identity))!;
    }

    private static CandidateEvaluationReviewedPublisherPin Pin(CandidateEvidenceIdentity identity) =>
        new(identity.Revision, identity.LocalSha256, identity.SizeBytes);

    private static CandidateEvidenceIdentity Identity(ColdCohortSide side, string? name = null, char? hash = null)
    {
        bool reference = side == ColdCohortSide.Reference;
        string file = name ?? (reference ? "ref.gguf" : "challenger.gguf");
        string repo = reference ? "publisher/reference" : "publisher/challenger";
        string revision = new(reference ? 'a' : 'b', 40);
        return new()
        {
            CandidateKey = ModelDiscoveryIdentity.Key(repo, revision, file), Provider = ModelDiscoveryIdentity.Provider,
            RepoId = repo, Revision = revision, RepoFilePath = file,
            PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, file),
            ManagedFileName = file, SizeBytes = 1234, LocalSha256 = new(hash ?? (reference ? 'e' : 'f'), 64)
        };
    }

    private static CandidateColdReceipt Receipt(ColdCohortSide side, DateTime now) => new(
        side == ColdCohortSide.Reference ? ReferenceId : ChallengerId, now,
        CandidateColdPerformanceRecipe.V1.Sha256, Identity(side), new CandidateEvaluationEnvironment
        {
            ConfigurationFingerprint = Launch.LaunchFingerprint, HardwareFingerprint = Launch.HardwareFingerprint,
            RuntimeFingerprint = Launch.RuntimeFingerprint, BinaryFingerprint = Launch.BinaryFingerprint,
            WorkloadFingerprint = "performance-workload-sha256:" + CandidateColdPerformanceRecipe.V1.Sha256
        }, "Completed", null, Enumerable.Range(1, CandidateTextPerformanceWorkload.Repetitions)
            .Select(repetition => new CandidatePerformanceSample
            {
                Repetition = repetition, Outcome = "pass", FinishReason = "stop", PromptTokens = 20,
                WholePromptTokens = 20, CachedPromptTokens = 0, PromptMilliseconds = 100, GeneratedTokens = 30,
                DecodeMilliseconds = 150, CompletionMilliseconds = 350, TimeToFirstTokenMilliseconds = 120
            }).ToArray());
}
