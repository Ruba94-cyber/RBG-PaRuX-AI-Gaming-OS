using System.Security.Cryptography;
using Xunit;
using Journal = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreJournal;
using Plan = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreReviewedPlan;

namespace PaRuX.Server.Tests;

public sealed class ScopedEmulatorRestoreJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-journal-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _operation = Guid.NewGuid();
    private string JournalDirectory => Path.Combine(_root, "private-journal");
    private string SaveDirectory => Path.Combine(_root, "fixture-saves");
    private string Existing => Path.Combine(SaveDirectory, "existing.dat");
    private string Created => Path.Combine(SaveDirectory, "new.dat");
    private static readonly byte[] Old = "old fixture"u8.ToArray();
    private static readonly byte[] Updated = "updated fixture"u8.ToArray();
    private static readonly byte[] Empty = [];

    public ScopedEmulatorRestoreJournalTests()
    {
        Directory.CreateDirectory(JournalDirectory);
        Directory.CreateDirectory(SaveDirectory);
        File.WriteAllBytes(Existing, Old);
    }

    [Fact]
    public void Prepared_review_and_per_file_digests_survive_reopen_then_applied_is_verified()
    {
        Plan plan = Review();
        Journal.Checkpoint prepared = Prepare(plan);
        Journal.Checkpoint read = Assert.IsType<Journal.Checkpoint>(Journal.Read(JournalDirectory, _operation, default));
        Assert.Equal(Journal.Phase.Prepared, read.Stage);
        Assert.Equal(prepared.FileSha256, read.FileSha256);
        Assert.Equal(plan.Fingerprint, read.Review.Fingerprint);
        Assert.Equal(Content(Old), read.Review.Files[0].Before);
        Assert.Equal(Content(Updated), read.Review.Files[0].After);
        Assert.Null(read.Review.Files[1].Before);
        Assert.Equal(Content(Empty), read.Review.Files[1].After);

        Assert.Throws<InvalidDataException>(() => Advance(prepared, Journal.Phase.Applied));
        File.WriteAllBytes(Existing, Updated);
        File.WriteAllBytes(Created, Empty);
        Journal.Checkpoint applied = Advance(prepared, Journal.Phase.Applied);

        read = Assert.IsType<Journal.Checkpoint>(Journal.Read(JournalDirectory, _operation, default));
        Assert.Equal(Journal.Phase.Applied, read.Stage);
        Assert.Equal(applied.FileSha256, read.FileSha256);
        Assert.Equal(1, read.Revision);
        Assert.Equal(Content(Empty), read.Observed[1].Actual);
        Assert.Equal(2, Directory.GetFiles(JournalDirectory, "checkpoint-*.json").Length);
    }

    [Fact]
    public void Interrupted_partial_progress_remains_distinct_from_a_confirmed_rollback()
    {
        Plan plan = Review();
        Journal.Checkpoint prepared = Prepare(plan);
        File.WriteAllBytes(Existing, Updated);
        File.WriteAllText(Path.Combine(JournalDirectory, ".checkpoint-incomplete.tmp"), "partial write fixture");

        Journal.Checkpoint read = Assert.IsType<Journal.Checkpoint>(Journal.Read(JournalDirectory, _operation, default));
        Assert.Equal(Journal.Phase.Prepared, read.Stage);
        Assert.Equal(prepared.FileSha256, read.FileSha256);
        Assert.Equal(Journal.DestinationState.MixedKnown, Journal.Classify(read.Review, Observe()));
        Assert.Throws<InvalidDataException>(() => Advance(read, Journal.Phase.Applied));

        Journal.Checkpoint needsRollback = Advance(read, Journal.Phase.RollbackNeeded);
        Assert.Equal(Journal.Phase.RollbackNeeded, needsRollback.Stage);
        Assert.Throws<InvalidDataException>(() => Advance(needsRollback, Journal.Phase.RolledBack));
        File.WriteAllBytes(Existing, Old); // fixture simulates an independently verified undo; the journal writes no game data
        Journal.Checkpoint rolledBack = Advance(needsRollback, Journal.Phase.RolledBack);

        Assert.Equal(Journal.Phase.RolledBack, Journal.Read(JournalDirectory, _operation, default)?.Stage);
        Assert.Equal(2, rolledBack.Revision);
        Assert.Equal(3, Directory.GetFiles(JournalDirectory, "checkpoint-*.json").Length);
        Assert.Equal(Old, File.ReadAllBytes(Existing));
        Assert.False(File.Exists(Created));
    }

    [Fact]
    public void Unexpected_or_unobserved_files_never_advance_or_discard_the_pending_checkpoint()
    {
        Plan plan = Review();
        Journal.Checkpoint prepared = Prepare(plan);
        File.WriteAllText(Existing, "a different benign fixture");
        Assert.Equal(Journal.DestinationState.Conflict, Journal.Classify(plan, Observe()));
        Assert.Throws<InvalidDataException>(() => Advance(prepared, Journal.Phase.RollbackNeeded));
        Assert.Throws<InvalidDataException>(() => Journal.Advance(JournalDirectory, _operation, prepared.FileSha256,
            Journal.Phase.Applied, [new("existing.dat", Content(Updated))], default));
        Assert.Equal(prepared.FileSha256, Journal.Read(JournalDirectory, _operation, default)?.FileSha256);
        Assert.Single(Directory.GetFiles(JournalDirectory, "checkpoint-*.json"));
    }

    [Fact]
    public async Task Concurrent_publication_cannot_overwrite_the_winner_or_reuse_old_evidence()
    {
        Plan plan = Review();
        Journal.Checkpoint prepared = Prepare(plan);
        File.WriteAllBytes(Existing, Updated);
        File.WriteAllBytes(Created, Empty);
        Journal.Observation[] observed = Observe();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Journal.Checkpoint?> one = TryPublish(Journal.Phase.Applied);
        Task<Journal.Checkpoint?> two = TryPublish(Journal.Phase.RollbackNeeded);
        go.SetResult();

        Journal.Checkpoint winner = Assert.IsType<Journal.Checkpoint>(
            Assert.Single(await Task.WhenAll(one, two), record => record is not null));
        Assert.Equal(winner.FileSha256, Journal.Read(JournalDirectory, _operation, default)?.FileSha256);
        Assert.Throws<InvalidDataException>(() => Advance(prepared, Journal.Phase.Applied));
        Assert.Equal(2, Directory.GetFiles(JournalDirectory, "checkpoint-*.json").Length);
        Assert.Empty(Directory.GetFiles(JournalDirectory, "*.tmp"));

        async Task<Journal.Checkpoint?> TryPublish(Journal.Phase next)
        {
            await go.Task;
            try { return Journal.Advance(JournalDirectory, _operation, prepared.FileSha256, next, observed, default); }
            catch (InvalidDataException) { return null; }
        }
    }

    [Fact]
    public void Held_publication_lease_rejects_the_write_and_releases_without_removing_the_sidecar()
    {
        Plan plan = Review();
        Journal.Checkpoint prepared = Prepare(plan);
        File.WriteAllBytes(Existing, Updated);
        File.WriteAllBytes(Created, Empty);
        string lease = Path.Combine(JournalDirectory, ".checkpoint-publication.lock");

        using (var holder = new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<InvalidDataException>(() => Advance(prepared, Journal.Phase.Applied));
            Assert.Single(Directory.GetFiles(JournalDirectory, "checkpoint-*.json"));
            Assert.Empty(Directory.GetFiles(JournalDirectory, "*.tmp"));
        }

        Assert.Equal(Journal.Phase.Applied, Advance(prepared, Journal.Phase.Applied).Stage);
        Assert.True(File.Exists(lease));
    }

    [Fact]
    public void Wrong_review_scope_operation_or_cancelled_work_creates_no_new_checkpoint()
    {
        Plan plan = Review();
        Assert.Throws<InvalidDataException>(() => Journal.Prepare(JournalDirectory, _operation, plan, new string('0', 64), Observe(), default));
        Assert.Throws<InvalidDataException>(() => Journal.Prepare(SaveDirectory, _operation, plan, plan.Fingerprint, Observe(), default));
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Journal.Prepare(JournalDirectory, _operation,
            plan, plan.Fingerprint, Observe(), stopped.Token));
        Assert.Empty(Directory.EnumerateFiles(JournalDirectory));

        Journal.Checkpoint prepared = Prepare(plan);
        Assert.Throws<InvalidDataException>(() => Journal.Read(JournalDirectory, Guid.NewGuid(), default));
        Assert.Throws<InvalidDataException>(() => Prepare(plan));
        Assert.Equal(prepared.FileSha256, Journal.Read(JournalDirectory, _operation, default)?.FileSha256);
    }

    [Fact]
    public void Truncated_receipt_fails_closed_without_replacing_or_erasing_remaining_evidence()
    {
        Journal.Checkpoint prepared = Prepare(Review());
        File.WriteAllBytes(Existing, Updated);
        File.WriteAllBytes(Created, Empty);
        Advance(prepared, Journal.Phase.Applied);

        string first = Path.Combine(JournalDirectory, "checkpoint-0.json");
        string second = Path.Combine(JournalDirectory, "checkpoint-1.json");
        byte[] retained = File.ReadAllBytes(second);
        File.WriteAllText(first, "{"); // accidental truncation of a disposable file
        Assert.Throws<InvalidDataException>(() => Journal.Read(JournalDirectory, _operation, default));
        Assert.Equal(retained, File.ReadAllBytes(second));
        Assert.Equal(Updated, File.ReadAllBytes(Existing));
    }

    [Fact]
    public void An_older_receipt_that_changes_bytes_cannot_be_replaced_in_the_committed_chain()
    {
        Journal.Checkpoint prepared = Prepare(Review());
        File.WriteAllBytes(Existing, Updated);
        File.WriteAllBytes(Created, Empty);
        Advance(prepared, Journal.Phase.Applied);

        string first = Path.Combine(JournalDirectory, "checkpoint-0.json");
        byte[] saved = File.ReadAllBytes(first);
        File.AppendAllText(first, "\n"); // still valid JSON and same logical review, but not the checkpoint committed by step 1
        Assert.Throws<InvalidDataException>(() => Journal.Read(JournalDirectory, _operation, default));
        File.WriteAllBytes(first, saved);
        Assert.Equal(Journal.Phase.Applied, Journal.Read(JournalDirectory, _operation, default)?.Stage);
    }

    private Plan Review() => Plan.Build(new string('a', 32), new string('b', 32), new string('c', 64), SaveDirectory,
        [new("existing.dat", Content(Old), Content(Updated)), new("new.dat", null, Content(Empty))]);

    private Journal.Checkpoint Prepare(Plan plan) =>
        Journal.Prepare(JournalDirectory, _operation, plan, plan.Fingerprint, Observe(), default);

    private Journal.Checkpoint Advance(Journal.Checkpoint previous, Journal.Phase next) =>
        Journal.Advance(JournalDirectory, _operation, previous.FileSha256, next, Observe(), default);

    private Journal.Observation[] Observe() =>
        [new("new.dat", ReadContent(Created)), new("existing.dat", ReadContent(Existing))]; // order is not trusted

    private static Plan.Content? ReadContent(string path) => File.Exists(path) ? Content(File.ReadAllBytes(path)) : null;
    private static Plan.Content Content(byte[] bytes) => new(bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
