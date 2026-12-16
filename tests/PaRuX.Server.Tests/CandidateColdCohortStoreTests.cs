using System.Text.Json.Nodes;
using PaRuX.Contracts;
using Xunit;
namespace PaRuX.Server.Tests;

public sealed class CandidateColdCohortStoreTests : IDisposable
{
    private static readonly DateTime T = new(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);
    private readonly string _path = Path.Combine(Path.GetTempPath(), "parux-cohort-cas-" + Guid.NewGuid().ToString("N"));
    private string Ledger => Path.Combine(_path, CandidateColdCohortStore.FileName);

    [Fact]
    public void Exclusive_owner_blocks_overlapping_open_and_only_startup_may_recover()
    {
        using var owner = new CandidateColdCohortStore(_path);
        Assert.ThrowsAny<IOException>(() => new CandidateColdCohortStore(_path));
        var reserved = Reserve();
        Assert.Equal(ColdCohortWriteOutcome.RecoveryRequired, owner.TryReserve(reserved));
        Assert.Equal(0, owner.RecoverInterrupted(T));
        Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReserve(reserved));
        Assert.Throws<InvalidOperationException>(() => owner.RecoverInterrupted(T.AddSeconds(1)));
        Assert.True(Assert.Single(owner.Read()).IsReserved);
        owner.Dispose();
        using var reopened = new CandidateColdCohortStore(_path);
        Assert.Equal(1, reopened.RecoverInterrupted(T.AddSeconds(1)));
    }

    [Fact]
    public void Exact_CAS_preserves_one_running_pair_and_refuses_stale_skipped_or_different_state()
    {
        using var owner = Open();
        var reserved = Reserve();
        var reference = Start(reserved, ColdCohortSide.Reference, 1);
        var interrupted = reference.TryAbandon(ColdCohortSide.Reference, reference.Reference.AttemptId,
            T.AddSeconds(2), ColdCohortPhase.Interrupted)!;
        Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReserve(reserved));
        Assert.Equal(ColdCohortWriteOutcome.Conflict, owner.TryReserve(Reserve()));
        byte[] initial = File.ReadAllBytes(Ledger);
        Assert.Equal(ColdCohortWriteOutcome.Conflict, owner.TryReplace(reserved, interrupted));
        Assert.Equal(ColdCohortWriteOutcome.Conflict, owner.TryReplace(reserved, Start(Reserve(), ColdCohortSide.Reference, 1)));
        Assert.Equal(initial, File.ReadAllBytes(Ledger));
        Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(reserved, reference));
        Assert.Equal(ColdCohortWriteOutcome.Conflict, owner.TryReplace(reserved, reference));
        Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(reference, interrupted));
        Assert.Equal(ColdCohortWriteOutcome.Conflict, owner.TryReplace(reference, interrupted));
        Assert.Equal(ColdCohortPhase.NotRun, Assert.Single(owner.Read()).Challenger.Phase);
        Assert.Equal(ColdCohortWriteOutcome.Conflict, owner.TryReserve(Reserve(attempt: reference.Reference.AttemptId)));
    }

    [Theory]
    [InlineData("reserved")]
    [InlineData("reference")]
    [InlineData("reference-observed")]
    [InlineData("challenger")]
    public void Newly_acquired_owner_records_exact_interrupted_and_not_run_tombstones(string scenario)
    {
        var reserved = Reserve();
        CandidateColdCohort last = reserved;
        using (var owner = Open())
        {
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReserve(reserved));
            if (scenario != "reserved") Advance(owner, Start(last, ColdCohortSide.Reference, 1));
            if (scenario is "reference-observed" or "challenger")
                Advance(owner, last.TryFinish(ColdCohortSide.Reference, last.Reference.AttemptId, T.AddSeconds(2),
                    ColdCohortPhase.Observed, Receipt(last, ColdCohortSide.Reference, 2), AtWitness(2))!);
            if (scenario == "challenger") Advance(owner, Start(last, ColdCohortSide.Challenger, 3));
        }
        using (var reopened = new CandidateColdCohortStore(_path))
        {
            var original = Assert.Single(reopened.Read());
            Assert.True(last.SameState(original));
            Assert.Equal(ColdCohortWriteOutcome.RecoveryRequired, reopened.TryReplace(last, last));
            Assert.Equal(1, reopened.RecoverInterrupted(T.AddSeconds(10)));
            var recovered = Assert.Single(reopened.Read());
            Assert.Equal(reserved.Reference.AttemptId, recovered.Reference.AttemptId);
            Assert.Equal(reserved.Challenger.AttemptId, recovered.Challenger.AttemptId);
            bool activatedReference = scenario is "reference-observed" or "challenger";
            Assert.Equal(activatedReference ? ColdCohortPhase.Observed : ColdCohortPhase.Interrupted, recovered.Reference.Phase);
            Assert.Equal(activatedReference ? ColdCohortPhase.Interrupted : ColdCohortPhase.NotRun, recovered.Challenger.Phase);
            Assert.Null(recovered.Challenger.ReceiptSha256);
            Assert.True(recovered.IsTerminal);
        }
        using var third = Open(11);
        Assert.True(Assert.Single(third.Read()).IsTerminal);

        void Advance(CandidateColdCohortStore owner, CandidateColdCohort next)
        {
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(last, next));
            last = next;
        }
    }

    [Fact]
    public void Receipt_published_before_a_crash_cannot_reconstruct_an_uncommitted_observed_transition()
    {
        var reserved = Reserve();
        var running = Start(reserved, ColdCohortSide.Reference, 1);
        string receiptPath = Path.Combine(_path, CandidateColdReceiptStore.FileName);
        byte[] written;
        using (var owner = Open())
        {
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReserve(reserved));
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(reserved, running));
            var store = new CandidateColdReceiptStore(_path);
            Assert.True(store.TryAdd(Receipt(running, ColdCohortSide.Reference, 2), () => true,
                new CandidateColdPublicationGate()));
            written = File.ReadAllBytes(receiptPath);
            // Owner is lost here: the exact Observed envelope transition was never saved.
        }

        using var reopened = new CandidateColdCohortStore(_path);
        Assert.Equal(1, reopened.RecoverInterrupted(T.AddSeconds(3)));
        var closed = Assert.Single(reopened.Read());
        Assert.Equal(ColdCohortPhase.Interrupted, closed.Reference.Phase);
        Assert.Null(closed.Reference.ReceiptSha256);
        Assert.Equal(ColdCohortPhase.NotRun, closed.Challenger.Phase);
        Assert.Equal(written, File.ReadAllBytes(receiptPath));
        Assert.False(closed.CanInspectRetainedDiagnostics(new CandidateColdReceiptStore(_path).Read(),
            T.AddSeconds(3), AtWitness(3)));
    }

    [Fact]
    public void Complete_pair_and_exact_recipe_survive_reopen_without_touching_other_ledgers()
    {
        Directory.CreateDirectory(_path);
        string ordinary = Path.Combine(_path, CandidateEvidenceStore.FileName);
        string diagnostic = Path.Combine(_path, CandidateColdReceiptStore.FileName);
        File.WriteAllText(ordinary, "separate ordinary fixture bytes");
        File.WriteAllText(diagnostic, "separate diagnostic fixture bytes");
        var reserved = Reserve();
        CandidateColdCohort end;
        using (var owner = Open())
        {
            var r = Start(reserved, ColdCohortSide.Reference, 1);
            var s = r.TryFinish(ColdCohortSide.Reference, r.Reference.AttemptId, T.AddSeconds(2), ColdCohortPhase.Observed,
                Receipt(r, ColdCohortSide.Reference, 2), AtWitness(2))!;
            var c = Start(s, ColdCohortSide.Challenger, 3);
            end = c.TryFinish(ColdCohortSide.Challenger, c.Challenger.AttemptId, T.AddSeconds(4), ColdCohortPhase.Observed,
                Receipt(c, ColdCohortSide.Challenger, 4), AtWitness(4))!;
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReserve(reserved));
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(reserved, r));
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(r, s));
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(s, c));
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(c, end));
        }
        using var reopened = Open(10);
        Assert.True(end.SameState(Assert.Single(reopened.Read())));
        Assert.Equal("separate ordinary fixture bytes", File.ReadAllText(ordinary));
        Assert.Equal("separate diagnostic fixture bytes", File.ReadAllText(diagnostic));
        Assert.DoesNotContain("://", File.ReadAllText(Ledger));
        Assert.DoesNotContain("ownerToken", File.ReadAllText(Ledger));
    }

    [Theory]
    [InlineData("duplicate-root")]
    [InlineData("case-alias")]
    [InlineData("new-schema")]
    [InlineData("missing-field")]
    [InlineData("unknown-field")]
    [InlineData("bad-order")]
    [InlineData("fake-observed")]
    [InlineData("duplicate-attempt")]
    [InlineData("unsafe-file")]
    public void Malformed_document_is_not_resumed_or_replaced(string mutation)
    {
        var reserve = Reserve();
        using (var owner = Open()) Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReserve(reserve));
        string json = File.ReadAllText(Ledger);
        var root = JsonNode.Parse(json)!.AsObject();
        var value = root["envelopes"]!.AsArray()[0]!.AsObject();
        switch (mutation)
        {
            case "duplicate-root": json = json.Insert(1, JsonValue.Create("schemaVersion")!.ToJsonString() + ":1,"); break;
            case "case-alias": root["SchemaVersion"] = 1; break;
            case "new-schema": root["schemaVersion"] = 2; break;
            case "missing-field": value["reference"]!.AsObject().Remove("startedUtc"); break;
            case "unknown-field": value["externalPath"] = "must-not-be-read"; break;
            case "bad-order":
                value["challenger"]!["phase"] = "Running";
                value["challenger"]!["startedUtc"] = T.AddSeconds(1);
                break;
            case "fake-observed":
                value["reference"]!["phase"] = "Observed";
                value["reference"]!["startedUtc"] = T.AddSeconds(1);
                value["reference"]!["terminalUtc"] = T.AddSeconds(2);
                break;
            case "duplicate-attempt": value["challenger"]!["attemptId"] = value["reference"]!["attemptId"]!.DeepClone(); break;
            case "unsafe-file": value["referencePlan"]!["managedFileName"] = "../outside.gguf"; break;
        }
        if (mutation != "duplicate-root") json = root.ToJsonString();
        File.WriteAllText(Ledger, json);
        using var reopened = new CandidateColdCohortStore(_path);
        Assert.Throws<InvalidDataException>(() => reopened.RecoverInterrupted(T.AddSeconds(10)));
        Assert.Throws<InvalidDataException>(() => reopened.Read());
        Assert.Equal(json, File.ReadAllText(Ledger));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Oversized_or_invalid_UTF8_is_preserved(bool oversized)
    {
        Directory.CreateDirectory(_path);
        byte[] malformed = oversized ? new byte[129 * 1024] : [0x7b, 0x22, 0xff, 0x22, 0x7d];
        File.WriteAllBytes(Ledger, malformed);
        using var store = new CandidateColdCohortStore(_path);
        Assert.Throws<InvalidDataException>(() => store.RecoverInterrupted(T));
        Assert.Equal(malformed, File.ReadAllBytes(Ledger));
    }

    [Fact]
    public void Capacity_refuses_instead_of_evicting_or_reusing_ids()
    {
        using var owner = Open();
        var first = Reserve();
        for (int i = 0; i < CandidateColdCohortStore.MaximumCohorts; i++)
        {
            var reserved = i == 0 ? first : Reserve();
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReserve(reserved));
            var ended = reserved.TryAbandon(ColdCohortSide.Reference, reserved.Reference.AttemptId,
                T.AddSeconds(1), ColdCohortPhase.Cancelled)!;
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(reserved, ended));
        }
        byte[] before = File.ReadAllBytes(Ledger);
        Assert.Equal(ColdCohortWriteOutcome.Capacity, owner.TryReserve(Reserve()));
        Assert.Equal(ColdCohortWriteOutcome.Conflict, owner.TryReserve(Reserve(attempt: first.Reference.AttemptId)));
        Assert.Equal(before, File.ReadAllBytes(Ledger));
        Assert.Equal(CandidateColdCohortStore.MaximumCohorts, owner.Read().Count);
    }

    [Fact]
    public void Clock_rollback_keeps_raw_state_until_a_valid_startup_recovery()
    {
        var reserved = Reserve();
        using (var owner = Open())
        {
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReserve(reserved));
            Assert.Equal(ColdCohortWriteOutcome.Applied, owner.TryReplace(reserved, Start(reserved, ColdCohortSide.Reference, 2)));
        }
        byte[] before = File.ReadAllBytes(Ledger);
        using var reopened = new CandidateColdCohortStore(_path);
        Assert.Throws<InvalidDataException>(() => reopened.RecoverInterrupted(T.AddSeconds(1)));
        Assert.Equal(before, File.ReadAllBytes(Ledger));
        Assert.Equal(ColdCohortWriteOutcome.RecoveryRequired, reopened.TryReserve(Reserve()));
        Assert.Equal(1, reopened.RecoverInterrupted(T.AddSeconds(3)));
    }

    [Fact]
    public void Existing_directory_instead_of_ledger_is_not_replaced()
    {
        using var owner = Open();
        Directory.CreateDirectory(Ledger);
        Assert.Throws<InvalidDataException>(() => owner.TryReserve(Reserve()));
        Assert.True(Directory.Exists(Ledger));
        Assert.Empty(Directory.GetFiles(_path, "*.tmp"));
    }

    private CandidateColdCohortStore Open(int now = 0)
    {
        var store = new CandidateColdCohortStore(_path);
        try { Assert.Equal(0, store.RecoverInterrupted(T.AddSeconds(now))); return store; }
        catch { store.Dispose(); throw; }
    }

    private static CandidateColdCohort Reserve(Guid? attempt = null) =>
        CandidateColdCohort.TryReserve(Guid.NewGuid(), attempt ?? Guid.NewGuid(), Guid.NewGuid(), T, T.AddMinutes(20), AtWitness(0))!;
    private static CandidateColdCohort Start(CandidateColdCohort value, ColdCohortSide side, int time) =>
        value.TryStart(side, side == ColdCohortSide.Reference ? value.Reference.AttemptId : value.Challenger.AttemptId,
            T.AddSeconds(time), AtWitness(time))!;
    private static ColdCohortWitness AtWitness(int time) =>
        new(T.AddSeconds(time), new string('c', 64), Plan("reference"), Plan("challenger"));
    private static ColdCohortPlan Plan(string name)
    {
        var identity = Identity(name);
        return new(ColdCohortFile.Capture(identity, new(identity.Revision, identity.LocalSha256, identity.SizeBytes))!,
            new("text-vulkan", "hw2-sha256:" + new string('a', 64), "text-vulkan:b101",
                "rtv2-sha256:" + new string('b', 64), "ld1-sha256:" + new string('c', 64)));
    }

    private static CandidateEvidenceIdentity Identity(string name)
    {
        string repo = "org/" + name;
        string file = name + ".gguf";
        string revision = new('a', 40);
        return new()
        {
            Provider = ModelDiscoveryIdentity.Provider, CandidateKey = ModelDiscoveryIdentity.Key(repo, revision, file),
            RepoId = repo, Revision = revision, RepoFilePath = file,
            ManagedFileName = file, PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, file),
            SizeBytes = 17, LocalSha256 = new(name == "reference" ? 'b' : 'c', 64)
        };
    }

    private static CandidateColdReceipt Receipt(CandidateColdCohort cohort, ColdCohortSide side, int time)
    {
        bool reference = side == ColdCohortSide.Reference;
        var launch = (reference ? cohort.AdmittedWitness.Reference : cohort.AdmittedWitness.Challenger).Launch;
        var environment = new CandidateEvaluationEnvironment
        {
            ConfigurationFingerprint = launch.LaunchFingerprint, HardwareFingerprint = launch.HardwareFingerprint,
            RuntimeFingerprint = launch.RuntimeFingerprint, BinaryFingerprint = launch.BinaryFingerprint,
            WorkloadFingerprint = "performance-workload-sha256:" + cohort.RecipeSha256
        };
        return new(reference ? cohort.Reference.AttemptId : cohort.Challenger.AttemptId, T.AddSeconds(time),
            cohort.RecipeSha256, Identity(reference ? "reference" : "challenger"), environment, "Completed", null,
            Enumerable.Range(1, 3).Select(i => new CandidatePerformanceSample
            {
                Repetition = i, Outcome = "pass", FinishReason = "stop", PromptTokens = 20, CachedPromptTokens = 0,
                WholePromptTokens = 20, PromptMilliseconds = 120, GeneratedTokens = 20, DecodeMilliseconds = 100,
                CompletionMilliseconds = 240, TimeToFirstTokenMilliseconds = 120
            }).ToArray());
    }

    public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true); }
}
