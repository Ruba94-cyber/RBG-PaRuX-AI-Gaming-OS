using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupSafetySnapshotPublicationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-snapshot-stage-").FullName;
    private static readonly byte[] Snapshot = [1, 2, 3];
    private static readonly byte[] Previous = [4, 5, 6];
    private string Final => Path.Combine(_root, "pre-restore-20260101T000000000Z.zip");

    [Fact]
    public async Task Foreign_stage_is_not_rewritten_or_removed()
    {
        Guid nonce = Guid.NewGuid();
        string stage = Final + "." + nonce.ToString("N") + ".tmp";
        File.WriteAllBytes(stage, Previous);
        // A pre-upgrade leftover is not owned by this attempt either.
        string olderStage = Final + ".tmp";
        File.WriteAllBytes(olderStage, Previous);

        await Assert.ThrowsAnyAsync<IOException>(() => Publish(Final, nonce));

        Assert.Equal(Previous, File.ReadAllBytes(stage));
        Assert.Equal(Previous, File.ReadAllBytes(olderStage));
        Assert.False(File.Exists(Final));
    }

    [Fact]
    public async Task Existing_safety_archive_survives_failed_publication_without_a_stage()
    {
        File.WriteAllBytes(Final, Previous);
        Guid nonce = Guid.NewGuid();

        await Assert.ThrowsAnyAsync<IOException>(() => Publish(Final, nonce));

        Assert.Equal(Previous, File.ReadAllBytes(Final));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task Independent_publishers_for_one_archive_never_replace_the_winner()
    {
        using var shared = new Barrier(2);
        var first = Task.Run(() => TryPublish(Snapshot));
        var second = Task.Run(() => TryPublish(Previous));
        bool[] accepted = await Task.WhenAll(first, second);

        Assert.Single(accepted.Where(result => result));
        Assert.Equal(accepted[0] ? Snapshot : Previous, File.ReadAllBytes(Final));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));

        async Task<bool> TryPublish(byte[] bytes)
        {
            try
            {
                await BackupService.PublishPreRestoreSnapshotAsync(Final, Guid.NewGuid(), bytes, true, () =>
                {
                    if (!shared.SignalAndWait(TimeSpan.FromSeconds(15)))
                        throw new TimeoutException("Two synthetic attempts did not reach the preparation barrier.");
                }, default);
                return true;
            }
            catch (IOException) { return false; }
        }
    }

    [Fact]
    public async Task Cancelled_write_removes_only_the_new_stage_and_does_not_publish()
    {
        using var cts = new CancellationTokenSource();
        string previous = Final + ".tmp";
        File.WriteAllBytes(previous, Previous);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BackupService.PublishPreRestoreSnapshotAsync(Final, Guid.NewGuid(), Snapshot, true,
                cts.Cancel, cts.Token));

        Assert.False(File.Exists(Final));
        Assert.Equal(Previous, File.ReadAllBytes(previous));
        Assert.Equal(previous, Assert.Single(Directory.GetFiles(_root, "*.tmp")));
    }

    [Fact]
    public async Task Corporate_refuses_an_observed_non_directory_ancestor_before_preparation()
    {
        string nonDirectory = Path.Combine(_root, "not-a-directory");
        File.WriteAllBytes(nonDirectory, Previous);
        string destination = Path.Combine(nonDirectory, "backups", Path.GetFileName(Final));
        bool prepared = false;

        await Assert.ThrowsAnyAsync<IOException>(() => BackupService.PublishPreRestoreSnapshotAsync(
            destination, Guid.NewGuid(), Snapshot, true, () => prepared = true, default));

        Assert.False(prepared);
        Assert.Equal(Previous, File.ReadAllBytes(nonDirectory));
    }

    [Fact]
    public async Task Creates_new_snapshot_in_an_ordinary_prepared_folder()
    {
        string directory = Path.Combine(_root, "backups");
        string path = Path.Combine(directory, Path.GetFileName(Final));
        await BackupService.PublishPreRestoreSnapshotAsync(path, Guid.NewGuid(), Snapshot, true,
            () => Directory.CreateDirectory(directory), default);

        Assert.Equal(Snapshot, File.ReadAllBytes(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(directory)));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    private static Task Publish(string path, Guid nonce) =>
        BackupService.PublishPreRestoreSnapshotAsync(path, nonce, Snapshot, true, () => { }, default);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
