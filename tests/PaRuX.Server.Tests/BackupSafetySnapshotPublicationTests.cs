using System.IO.Compression;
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

    [Fact]
    public async Task Streaming_callback_failure_after_writing_preserves_foreign_files_and_publishes_nothing()
    {
        Guid nonce = Guid.NewGuid();
        string unrelated = Stage(Guid.NewGuid());
        File.WriteAllBytes(unrelated, Previous);
        var original = new IOException("Synthetic archive writer failure.");

        var failure = await Assert.ThrowsAsync<IOException>(() => PublishStream(nonce, async (stream, ct) =>
        {
            await stream.WriteAsync(Snapshot, ct);
            Assert.True(File.Exists(Stage(nonce)));
            Assert.False(File.Exists(Final));
            throw original;
        }));

        Assert.Same(original, failure);
        Assert.False(File.Exists(Final));
        Assert.False(File.Exists(Stage(nonce)));
        Assert.Equal(unrelated, Assert.Single(Directory.GetFiles(_root)));
        Assert.Equal(Previous, File.ReadAllBytes(unrelated));
    }

    [Fact]
    public async Task Cancellation_after_partial_write_cannot_publish_even_when_callback_returns_normally()
    {
        Guid nonce = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        string unrelated = Stage(Guid.NewGuid());
        File.WriteAllBytes(unrelated, Previous);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PublishStream(nonce, async (stream, ct) =>
        {
            await stream.WriteAsync(Snapshot, ct);
            Assert.True(File.Exists(Stage(nonce)));
            cts.Cancel();
            // The archive writer returns normally despite cancellation.
        }, cts.Token));

        Assert.False(File.Exists(Final));
        Assert.False(File.Exists(Stage(nonce)));
        Assert.Equal(unrelated, Assert.Single(Directory.GetFiles(_root)));
        Assert.Equal(Previous, File.ReadAllBytes(unrelated));
    }

    [Fact]
    public async Task A_foreign_stage_blocks_the_streaming_callback_and_keeps_its_bytes()
    {
        Guid nonce = Guid.NewGuid();
        File.WriteAllBytes(Stage(nonce), Previous);
        bool called = false;

        await Assert.ThrowsAnyAsync<IOException>(() => PublishStream(nonce, (_, _) =>
        {
            called = true;
            return Task.CompletedTask;
        }));

        Assert.False(called);
        Assert.False(File.Exists(Final));
        Assert.Equal(Stage(nonce), Assert.Single(Directory.GetFiles(_root)));
        Assert.Equal(Previous, File.ReadAllBytes(Stage(nonce)));
    }

    [Fact]
    public async Task Final_path_claimed_during_streaming_never_gets_replaced()
    {
        Guid nonce = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<IOException>(() => PublishStream(nonce, async (stream, ct) =>
        {
            await stream.WriteAsync(Snapshot, ct);
            await File.WriteAllBytesAsync(Final, Previous, ct);
        }));

        Assert.False(File.Exists(Stage(nonce)));
        Assert.Equal(Final, Assert.Single(Directory.GetFiles(_root)));
        Assert.Equal(Previous, File.ReadAllBytes(Final));
    }

    [Fact]
    public async Task Finished_stream_publishes_one_complete_readable_private_zip()
    {
        Guid nonce = Guid.NewGuid();
        await PublishStream(nonce, async (stream, ct) =>
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            await using Stream member = archive.CreateEntry("synthetic.bin").Open();
            await member.WriteAsync(Snapshot, ct);
            await member.WriteAsync(Previous, ct);
            Assert.False(File.Exists(Final));
        });

        Assert.Equal(Final, Assert.Single(Directory.GetFiles(_root)));
        using ZipArchive result = ZipFile.OpenRead(Final);
        var entry = Assert.Single(result.Entries);
        Assert.Equal("synthetic.bin", entry.FullName);
        await using Stream payload = entry.Open();
        using var memory = new MemoryStream();
        await payload.CopyToAsync(memory);
        Assert.Equal(Snapshot.Concat(Previous).ToArray(), memory.ToArray());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Final));
    }

    [Fact]
    public async Task A_callback_returning_no_archive_never_publishes_an_empty_snapshot()
    {
        Guid nonce = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<IOException>(() => PublishStream(nonce, (_, _) => Task.CompletedTask));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Verified_snapshot_rewinds_the_same_read_handle_for_ZIP_consumption()
    {
        byte[] expected = FixtureZip("published");
        int split = expected.Length / 2;
        BackupRollbackSnapshot evidence = await BackupService.PublishPreRestoreSnapshotAsync(Final, Guid.NewGuid(),
            async (stream, ct) =>
            {
                stream.Write(expected, 0, split);
                await stream.WriteAsync(expected.AsMemory(split), ct);
            }, true, () => { }, default);

        Assert.Equal(expected.LongLength, evidence.CompressedLength);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(expected)), evidence.Sha256);
        await using FileStream held = await evidence.OpenVerifiedAsync(Final, true, default);
        Assert.Equal(0, held.Position);
        using var archive = new ZipArchive(held, ZipArchiveMode.Read, leaveOpen: true);
        using var contents = new StreamReader(Assert.Single(archive.Entries).Open());
        Assert.Equal("published", await contents.ReadToEndAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Same_path_and_length_cannot_authorize_changed_or_valid_alternate_ZIP(bool structurallyValid)
    {
        byte[] original = FixtureZip("published");
        byte[] changed = structurallyValid ? FixtureZip("alternate")
            : Enumerable.Repeat((byte)0, original.Length).ToArray();
        Assert.Equal(original.Length, changed.Length);
        BackupRollbackSnapshot evidence = await BackupService.PublishPreRestoreSnapshotAsync(
            Final, Guid.NewGuid(), original, true, () => { }, default);

        // A separate local operation can replace the content before automatic
        // recovery opens it. A valid ZIP and the same visible name are not evidence.
        await File.WriteAllBytesAsync(Final, changed);
        if (structurallyValid)
        {
            using ZipArchive other = ZipFile.OpenRead(Final);
            using var contents = new StreamReader(Assert.Single(other.Entries).Open());
            Assert.Equal("alternate", await contents.ReadToEndAsync());
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => evidence.OpenVerifiedAsync(Final, true, default));
        Assert.Equal(changed, File.ReadAllBytes(Final));
    }

    [Fact]
    public async Task A_missing_or_cancelled_snapshot_cannot_yield_an_open_verified_handle()
    {
        BackupRollbackSnapshot evidence = await BackupService.PublishPreRestoreSnapshotAsync(
            Final, Guid.NewGuid(), Snapshot, true, () => { }, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evidence.OpenVerifiedAsync(Final, true, new CancellationToken(true)));
        File.Delete(Final);
        await Assert.ThrowsAnyAsync<IOException>(() => evidence.OpenVerifiedAsync(Final, true, default));
    }

    private static byte[] FixtureZip(string text)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = zip.CreateEntry("synthetic.txt", CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(text);
        }
        return output.ToArray();
    }

    private string Stage(Guid nonce) => Final + "." + nonce.ToString("N") + ".tmp";

    private Task PublishStream(Guid nonce, Func<Stream, CancellationToken, Task> writer, CancellationToken ct = default) =>
        BackupService.PublishPreRestoreSnapshotAsync(Final, nonce, writer, true, () => { }, ct);

    private static Task Publish(string path, Guid nonce) =>
        BackupService.PublishPreRestoreSnapshotAsync(path, nonce, Snapshot, true, () => { }, default);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
