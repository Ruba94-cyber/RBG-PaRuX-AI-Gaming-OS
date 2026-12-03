using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class HttpDownloadRecoveryAdmissionTests : IDisposable
{
    private const long Limit = 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-http-recovery-fixture-" + Guid.NewGuid().ToString("N"));

    public HttpDownloadRecoveryAdmissionTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void New_partial_slot_is_only_admitted_with_manual_resume_and_no_installer()
    {
        HttpDownloadRecoveryStore.Entry saved = Record("game.zip") with { Priority = 50 };
        GameDownloadJob recovered = Assert.Single(Admit(saved));

        Assert.Equal(saved.Id, recovered.Id);
        Assert.Equal(saved.Target, recovered.Target);
        Assert.Equal("fixture.invalid", recovered.Source);
        Assert.Equal(saved.CreatedUtc, recovered.CreatedUtc);
        Assert.Equal(10, recovered.Priority);
        Assert.Equal(0, recovered.BytesDone);
        Assert.Equal(GameDownloadStates.Paused, recovered.State);
        Assert.True(recovered.UserPause);
        Assert.Null(recovered.Run);
        Assert.Contains("Click Resume", recovered.Reason);
        Assert.False(recovered.AutoInstallPortable);
        Assert.Equal(GamePostInstallStates.None, recovered.PostInstallState);
        Assert.Null(recovered.InstallerRun);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void Existing_owned_partial_uses_measured_bytes_and_keeps_the_independent_expected_digest()
    {
        HttpDownloadRecoveryStore.Entry saved = Record("game.zip") with { ExpectedSha256 = new string('a', 64) };
        GameDownloadJob old = PreviousJob(saved);
        byte[] bytes = [1, 3, 5, 7];
        File.WriteAllBytes(old.PartPath, bytes);
        GameDownloadManager.WriteResumeIdentity(old);

        GameDownloadJob recovered = Assert.Single(Admit(saved));
        Assert.Equal(bytes.Length, recovered.BytesDone);
        Assert.Equal(saved.ExpectedSha256, recovered.ExpectedSha256);
        Assert.False(recovered.IntegrityChecked);
        Assert.Equal(GameDownloadStates.Paused, recovered.State);
        Assert.Equal(bytes, File.ReadAllBytes(old.PartPath));
    }

    [Theory]
    [InlineData("missing fingerprint")]
    [InlineData("different source")]
    [InlineData("different expected hash")]
    [InlineData("oversize")]
    public void Unowned_or_out_of_limit_partial_is_not_adopted_or_removed(string reason)
    {
        HttpDownloadRecoveryStore.Entry saved = Record("game.zip") with { ExpectedSha256 = new string('a', 64) };
        GameDownloadJob old = PreviousJob(reason switch
        {
            "different source" => saved with { Target = "https://fixture.invalid/games/other.zip?edition=base" },
            "different expected hash" => saved with { ExpectedSha256 = new string('b', 64) },
            _ => saved
        });
        byte[] bytes = new byte[reason == "oversize" ? Limit + 1 : 20];
        File.WriteAllBytes(old.PartPath, bytes);
        if (reason != "missing fingerprint") GameDownloadManager.WriteResumeIdentity(old);

        Assert.Empty(Admit(saved));
        Assert.Equal(bytes, File.ReadAllBytes(old.PartPath));
        Assert.Equal(reason != "missing fingerprint", File.Exists(GameDownloadManager.ResumeIdentityPath(old)));
    }

    [Fact]
    public void An_existing_final_and_no_partial_is_not_requeued_or_touched()
    {
        HttpDownloadRecoveryStore.Entry saved = Record("game.zip");
        string path = Path.Combine(_root, saved.FileName);
        File.WriteAllText(path, "Finished fixture file.");

        Assert.Empty(Admit(saved));
        Assert.Equal("Finished fixture file.", File.ReadAllText(path));
    }

    [Fact]
    public void Canonical_part_and_existing_id_each_have_only_one_owner()
    {
        Directory.CreateDirectory(Path.Combine(_root, "nested"));
        HttpDownloadRecoveryStore.Entry first = Record("game.zip");
        HttpDownloadRecoveryStore.Entry duplicatePart = first with
        {
            Id = Guid.NewGuid().ToString("N"),
            Target = "https://fixture.invalid/games/second.zip",
            Directory = Path.Combine(_root, "nested", "..")
        };
        HttpDownloadRecoveryStore.Entry history = Record("already-finished.zip");
        HttpDownloadRecoveryStore.Entry duplicateId = history with { FileName = "different.zip" };
        GameDownloadJob terminal = PreviousJob(history);
        terminal.State = GameDownloadStates.Completed;
        HttpDownloadRecoveryStore.Entry next = Record("separate.zip");

        IReadOnlyList<GameDownloadJob> accepted = GameDownloadManager.AdmitHttpRecoveryRecords(
            [first, duplicatePart, duplicateId, next], [terminal], Limit);

        Assert.Equal([first.Id, next.Id], accepted.Select(job => job.Id));
        Assert.All(accepted, job => Assert.Equal(_root, job.Directory));
        Assert.Equal(GameDownloadStates.Completed, terminal.State);
    }

    [Fact]
    public void Bad_local_destination_is_skipped_without_skipping_the_next_record()
    {
        HttpDownloadRecoveryStore.Entry unavailable = Record("unavailable.zip") with { Directory = Path.Combine(_root, "missing") };
        HttpDownloadRecoveryStore.Entry ordinary = Record("ordinary.zip");
        Assert.Equal(ordinary.Id, Assert.Single(Admit(unavailable, ordinary)).Id);
    }

    [Fact]
    public void Admission_never_exceeds_the_existing_active_job_budget()
    {
        GameDownloadJob[] alreadyActive = Enumerable.Range(0, 199)
            .Select(i => PreviousJob(Record("retained-" + i + ".zip"))).ToArray();
        HttpDownloadRecoveryStore.Entry first = Record("first.zip");
        HttpDownloadRecoveryStore.Entry second = Record("second.zip");
        Assert.Equal(first.Id, Assert.Single(GameDownloadManager.AdmitHttpRecoveryRecords([first, second], alreadyActive, Limit)).Id);
    }

    private IReadOnlyList<GameDownloadJob> Admit(params HttpDownloadRecoveryStore.Entry[] records) =>
        GameDownloadManager.AdmitHttpRecoveryRecords(records, [], Limit);

    private HttpDownloadRecoveryStore.Entry Record(string fileName) =>
        new(Guid.NewGuid().ToString("N"), "https://fixture.invalid/games/" + fileName + "?edition=base",
            fileName, _root, null, 0, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

    private static GameDownloadJob PreviousJob(HttpDownloadRecoveryStore.Entry saved) => new()
    {
        Id = saved.Id, Url = new Uri(saved.Target), Target = saved.Target, Directory = saved.Directory,
        FileName = saved.FileName, ExpectedSha256 = saved.ExpectedSha256
    };

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
