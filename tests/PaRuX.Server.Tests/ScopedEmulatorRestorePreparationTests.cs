using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ScopedEmulatorRestorePreparationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-restore-preparer-").FullName;

    [Fact]
    public async Task Prepares_exact_bytes_and_manifest_without_mutating_the_game_folder()
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        string published = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));
        Assert.Equal(published, Assert.Single(Directory.GetDirectories(f.Stage)));
        var manifestBytes = File.ReadAllBytes(Path.Combine(published, "manifest.json"));
        Assert.Equal(prepared.ManifestSha256, Sha(manifestBytes));
        using var manifest = JsonDocument.Parse(manifestBytes);
        var record = manifest.RootElement;
        Assert.Equal(f.Game, record.GetProperty("GameId").GetString());
        Assert.Equal(f.Archive.Id, record.GetProperty("ArchiveId").GetString());
        Assert.Equal(f.Archive.ArchiveSha256, record.GetProperty("ArchiveSha256").GetString());
        Assert.Equal(f.Fingerprint, record.GetProperty("ReviewedFingerprint").GetString());
        var files = record.GetProperty("Files").EnumerateArray().ToArray();
        Assert.Equal(2, files.Length);
        Assert.Equal(JsonValueKind.Null, files[0].GetProperty("BeforeFile").ValueKind);
        Assert.Equal("archived missing", File.ReadAllText(Path.Combine(published, "000.after")));
        Assert.Equal("current bytes", File.ReadAllText(Path.Combine(published, "001.before")));
        Assert.Equal("archived original", File.ReadAllText(Path.Combine(published, "001.after")));
        foreach (var item in files)
        {
            var change = item.GetProperty("Change");
            foreach ((string property, string details) in new[] { ("BeforeFile", "Before"), ("AfterFile", "After") })
            {
                if (item.GetProperty(property).GetString() is not { } name) continue;
                Assert.Equal(change.GetProperty(details).GetProperty("Sha256").GetString(),
                    Sha(File.ReadAllBytes(Path.Combine(published, name))));
            }
        }
        CheckGameUnchanged(f);
    }

    [Fact]
    public async Task Missing_confirmation_and_stale_review_publish_nothing()
    {
        var f = await Setup();
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f, confirmed: false));
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f, reviewed: new string('0', 64)));
        Assert.False(Directory.Exists(f.Stage));
        CheckGameUnchanged(f);
    }

    [Fact]
    public async Task Interrupted_after_staging_started_does_not_publish_a_ready_operation()
    {
        var f = await Setup();
        bool observedStaging = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Prepare(f, gameRunning: () =>
        {
            if (!Directory.Exists(f.Stage)) return false;
            observedStaging = Directory.EnumerateDirectories(f.Stage, "*.building")
                .Any(dir => Directory.EnumerateFiles(dir).Any(path => new FileInfo(path).Length > 0));
            return observedStaging;
        }));
        Assert.True(observedStaging);
        Assert.Empty(Directory.GetFileSystemEntries(f.Stage));
        CheckGameUnchanged(f);
    }

    [Fact]
    public async Task Changed_same_length_target_and_changed_archive_fail_closed()
    {
        var f = await Setup();
        string dest = Path.Combine(f.Folder, "progress.dat");
        File.WriteAllText(dest, "foreign bytes");
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f));
        Assert.False(Directory.Exists(f.Stage));
        Assert.Equal("foreign bytes", File.ReadAllText(dest));
        File.WriteAllText(dest, "current bytes");
        string source = Path.Combine(Path.GetDirectoryName(f.Stage)!, "save-" + f.Archive.Id + ".zip");
        using (var stream = File.OpenWrite(source)) { stream.Position = 0; stream.WriteByte(0); }
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f));
        Assert.False(Directory.Exists(f.Stage));
        CheckGameUnchanged(f);
    }

    [Fact]
    public async Task Reopens_the_same_durable_checkpoint_without_writing_any_game_save()
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        var first = await Checkpoint(f, prepared);
        string published = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));
        var persisted = ScopedEmulatorRestoreJournal.Read(published, prepared.OperationId, default);
        Assert.NotNull(persisted);
        Assert.Equal(ScopedEmulatorRestoreJournal.Phase.Prepared, persisted.Stage);
        Assert.Equal(first.CheckpointSha256, persisted.FileSha256);

        var reopened = new GameSaveBackupService(Path.GetDirectoryName(f.Stage)!, () => false, () => default);
        Assert.Equal(first, await Checkpoint(f with { Backup = reopened }, prepared));
        Assert.Single(Directory.GetFiles(published, "checkpoint-*.json"));
        CheckGameUnchanged(f);
    }

    [Theory]
    [InlineData("001.before")]
    [InlineData("000.after")]
    [InlineData("manifest.json")]
    public async Task Same_length_staged_mutation_refuses_checkpoint(string leaf)
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        string ready = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));
        string path = Path.Combine(ready, leaf);
        byte[] bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => Checkpoint(f, prepared));
        Assert.Null(ScopedEmulatorRestoreJournal.Read(ready, prepared.OperationId, default));
        CheckGameUnchanged(f);
    }

    [Fact]
    public async Task Retry_refuses_changed_live_save_and_preserves_existing_checkpoint()
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        var first = await Checkpoint(f, prepared);
        string dest = Path.Combine(f.Folder, "progress.dat");
        File.WriteAllText(dest, "foreign bytes");
        string ready = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));

        await Assert.ThrowsAsync<InvalidDataException>(() => Checkpoint(f, prepared));
        Assert.Equal(first.CheckpointSha256, ScopedEmulatorRestoreJournal.Read(ready, prepared.OperationId, default)?.FileSha256);
        Assert.Equal("foreign bytes", File.ReadAllText(dest));
        Assert.False(File.Exists(Path.Combine(f.Folder, "missing.dat")));
    }

    [Fact]
    public async Task Checkpoint_requires_exact_confirmation_and_refuses_cancellation_or_changed_archive()
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        await Assert.ThrowsAsync<InvalidDataException>(() => Checkpoint(f, prepared, confirmed: false));
        await Assert.ThrowsAsync<InvalidDataException>(() => Checkpoint(f, prepared, reviewed: new string('0', 64)));
        using var cancellation = new CancellationTokenSource();
        int idleChecks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Checkpoint(f, prepared,
            gameRunning: () => { if (++idleChecks == 4) cancellation.Cancel(); return false; }, ct: cancellation.Token));
        Assert.Equal(4, idleChecks);

        string archive = Path.Combine(Path.GetDirectoryName(f.Stage)!, "save-" + f.Archive.Id + ".zip");
        using (var stream = File.OpenWrite(archive)) stream.WriteByte(0);
        await Assert.ThrowsAsync<InvalidDataException>(() => Checkpoint(f, prepared));
        string ready = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));
        Assert.Null(ScopedEmulatorRestoreJournal.Read(ready, prepared.OperationId, default));
        CheckGameUnchanged(f);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("partial")]
    [InlineData("after")]
    [InlineData("conflict")]
    public async Task Reopened_recovery_observes_live_content_without_advancing_or_writing(string state)
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        var checkpoint = await Checkpoint(f, prepared);
        string live = Path.Combine(f.Folder, "progress.dat");
        string missing = Path.Combine(f.Folder, "missing.dat");
        if (state is "partial" or "after") File.WriteAllText(live, "archived original");
        if (state == "after") File.WriteAllText(missing, "archived missing");
        if (state == "conflict") File.WriteAllText(live, "foreign bytes");
        string ready = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));
        var reopened = new GameSaveBackupService(Path.GetDirectoryName(f.Stage)!, () => false, () => default);
        string[] SaveSnapshot() => Directory.GetFiles(f.Folder).Order().Select(p => Sha(File.ReadAllBytes(p))).ToArray();
        var before = SaveSnapshot();

        var observed = await Observe(f with { Backup = reopened }, prepared, checkpoint);

        Assert.Equal(ScopedEmulatorRestoreJournal.Phase.Prepared, observed.CheckpointPhase);
        Assert.Equal(GameSaveBackupService.ScopedStageEvidence.VerifiedAtRead, observed.StagedBefore);
        Assert.Equal(GameSaveBackupService.ScopedStageEvidence.VerifiedAtRead, observed.StagedAfter);
        Assert.Equal(state switch
        {
            "before" => ScopedEmulatorRestoreJournal.DestinationState.Before,
            "partial" => ScopedEmulatorRestoreJournal.DestinationState.MixedKnown,
            "after" => ScopedEmulatorRestoreJournal.DestinationState.After,
            _ => ScopedEmulatorRestoreJournal.DestinationState.Conflict
        }, observed.ObservedContents);
        Assert.Equal(before, SaveSnapshot());
        Assert.Equal(checkpoint.CheckpointSha256,
            ScopedEmulatorRestoreJournal.Read(ready, prepared.OperationId, default)?.FileSha256);
        Assert.Single(Directory.GetFiles(ready, "checkpoint-*.json"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Recovery_reports_damaged_staging_separately_from_live_save_contents(bool before, bool after)
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        var checkpoint = await Checkpoint(f, prepared);
        string ready = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));
        string stagedBefore = Assert.Single(Directory.GetFiles(ready, "*.before"));
        string stagedAfter = Directory.GetFiles(ready, "*.after").Order().Last();

        if (before)
        {
            // Different content at exactly the same length and recorded timestamp.
            DateTime stamp = File.GetLastWriteTimeUtc(stagedBefore);
            File.WriteAllBytes(stagedBefore, new byte[File.ReadAllBytes(stagedBefore).Length]);
            File.SetLastWriteTimeUtc(stagedBefore, stamp);
        }
        if (after) File.Delete(stagedAfter);
        var stagedBeforeSnapshot = File.ReadAllBytes(stagedBefore);

        var result = await Observe(f, prepared, checkpoint);

        Assert.Equal(ScopedEmulatorRestoreJournal.DestinationState.Before, result.ObservedContents);
        Assert.Equal(before ? GameSaveBackupService.ScopedStageEvidence.Unavailable :
            GameSaveBackupService.ScopedStageEvidence.VerifiedAtRead, result.StagedBefore);
        Assert.Equal(after ? GameSaveBackupService.ScopedStageEvidence.Unavailable :
            GameSaveBackupService.ScopedStageEvidence.VerifiedAtRead, result.StagedAfter);
        Assert.Equal(stagedBeforeSnapshot, File.ReadAllBytes(stagedBefore));
        Assert.Equal(!after, File.Exists(stagedAfter));
        CheckGameUnchanged(f);
        Assert.Equal(checkpoint.CheckpointSha256,
            ScopedEmulatorRestoreJournal.Read(ready, prepared.OperationId, default)?.FileSha256);
    }

    [Fact]
    public async Task Recovery_refuses_live_content_that_changes_while_staging_is_verified()
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        var checkpoint = await Checkpoint(f, prepared);
        string live = Path.Combine(f.Folder, "progress.dat");
        string ready = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));
        DateTime stamp = File.GetLastWriteTimeUtc(live);
        byte[] replacement = File.ReadAllBytes(live).Select(value => (byte)(value ^ 1)).ToArray();
        int idleChecks = 0;
        bool changed = false;

        bool ChangeDuringStageRead()
        {
            // Initial checkpoint + selection, two live entries, then the
            // single live read and EOF checks. The next check enters staging.
            if (++idleChecks == 7)
            {
                File.WriteAllBytes(live, replacement);
                File.SetLastWriteTimeUtc(live, stamp);
                changed = true;
            }
            return false; // Change a closed local save, not the Gaming signal.
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Observe(f, prepared, checkpoint, gameRunning: ChangeDuringStageRead));
        Assert.True(changed);
        Assert.Equal(replacement, File.ReadAllBytes(live));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(live));
        Assert.Equal(checkpoint.CheckpointSha256,
            ScopedEmulatorRestoreJournal.Read(ready, prepared.OperationId, default)?.FileSha256);
    }

    [Fact]
    public async Task Recovery_distinguishes_no_prior_files_from_missing_staged_rollback_copies()
    {
        var f = await Setup(noPriorSaves: true);
        var prepared = await Prepare(f);
        var checkpoint = await Checkpoint(f, prepared);

        var result = await Observe(f, prepared, checkpoint);

        Assert.Equal(ScopedEmulatorRestoreJournal.DestinationState.Before, result.ObservedContents);
        Assert.Equal(GameSaveBackupService.ScopedStageEvidence.NotRequired, result.StagedBefore);
        Assert.Equal(GameSaveBackupService.ScopedStageEvidence.VerifiedAtRead, result.StagedAfter);
        Assert.False(File.Exists(Path.Combine(f.Folder, "progress.dat")));
        Assert.False(File.Exists(Path.Combine(f.Folder, "missing.dat")));
    }

    [Fact]
    public async Task Recovery_refuses_unapproved_or_stale_checkpoint_and_changed_selection()
    {
        var f = await Setup();
        var prepared = await Prepare(f);
        var checkpoint = await Checkpoint(f, prepared);
        await Assert.ThrowsAsync<InvalidDataException>(() => Observe(f, prepared, checkpoint, confirmed: false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Observe(f, prepared, checkpoint, gameRunning: () => true));
        string ready = Path.Combine(f.Stage, prepared.OperationId.ToString("N"));
        // Test the journal's real revision mechanics with independently prepared fixture contents.
        File.WriteAllText(Path.Combine(f.Folder, "progress.dat"), "archived original");
        File.WriteAllText(Path.Combine(f.Folder, "missing.dat"), "archived missing");
        var prior = Assert.IsType<ScopedEmulatorRestoreJournal.Checkpoint>(
            ScopedEmulatorRestoreJournal.Read(ready, prepared.OperationId, default));
        var advanced = ScopedEmulatorRestoreJournal.Advance(ready, prepared.OperationId, checkpoint.CheckpointSha256,
            ScopedEmulatorRestoreJournal.Phase.Applied, prior.Review.Files.Select(item =>
                new ScopedEmulatorRestoreJournal.Observation(item.Name, item.After)).ToArray(), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => Observe(f, prepared, checkpoint));

        var exact = checkpoint with { CheckpointSha256 = advanced.FileSha256 };
        Assert.Equal(ScopedEmulatorRestoreJournal.Phase.Applied, (await Observe(f, prepared, exact)).CheckpointPhase);
        string other = Directory.CreateDirectory(Path.Combine(_root, "different-save-folder")).FullName;
        Assert.True(f.Library.SetEmulatorSaveFolder(f.Game, other, f.Backup));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Observe(f, prepared, exact));
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.Equal(advanced.FileSha256, ScopedEmulatorRestoreJournal.Read(ready, prepared.OperationId, default)?.FileSha256);
    }

    private static Task<GameSaveBackupService.ScopedRestoreRecoveryObservation> Observe(Fixture f,
        GameSaveBackupService.ScopedRestorePreparation prepared, GameSaveBackupService.ScopedRestoreCheckpoint checkpoint,
        bool confirmed = true, Func<bool>? gameRunning = null) =>
        f.Backup.ObserveScopedEmulatorRecoveryAsync(f.Library, prepared, checkpoint, f.Fingerprint, confirmed,
            gameRunning ?? (() => false), default);

    private static Task<GameSaveBackupService.ScopedRestoreCheckpoint> Checkpoint(Fixture f,
        GameSaveBackupService.ScopedRestorePreparation prepared, bool confirmed = true,
        string? reviewed = null, Func<bool>? gameRunning = null, CancellationToken ct = default) =>
        f.Backup.CheckpointScopedEmulatorRestoreAsync(f.Library, prepared, reviewed ?? f.Fingerprint, confirmed,
            gameRunning ?? (() => false), ct);

    private sealed record Fixture(GameSaveBackupService Backup, ManualGameLibrary Library, string Game,
        string Folder, string Stage, GameSaveBackupDto Archive, string Fingerprint);

    private async Task<Fixture> Setup(bool noPriorSaves = false)
    {
        string managed = Path.Combine(_root, "backups");
        var backup = new GameSaveBackupService(managed, () => false, () => default);
        var library = new ManualGameLibrary(Path.Combine(_root, "games.json"));
        string Write(string directory, string name, string text)
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, directory)).FullName, name);
            File.WriteAllText(path, text);
            return path;
        }
        var game = library.Add(new("Synthetic fixture", Write("fixture", "Dolphin.exe", "inert"),
            "", "", ManualEntryKinds.Game, "GameCube / Wii", "dolphin", Write("fixture", "fixture.gcm", "not a game")));
        string progress = Write("saves", "progress.dat", "archived original");
        string missing = Write("saves", "missing.dat", "archived missing");
        string folder = Path.GetDirectoryName(progress)!;
        Assert.True(library.SetEmulatorSaveFolder(game.Id, folder, backup));
        var archive = await backup.CreateReviewedEmulatorBackupAsync(game.Id, folder, game.Name, () => false, default);
        if (noPriorSaves) File.Delete(progress);
        else File.WriteAllText(progress, "current bytes");
        File.Delete(missing);
        Write("saves", "unrelated.dat", "untouched content");
        var preview = await backup.PlanScopedEmulatorRestoreAsync(game.Id, archive.Id, archive.ArchiveSha256, folder, () => false, default);
        Assert.True(preview?.Ok);
        return new(backup, library, game.Id, folder, Path.Combine(managed, GameSaveBackupService.ScopedRestoreStagingFolder),
            archive, Assert.IsType<string>(preview.ReviewedFingerprint));
    }

    private static Task<GameSaveBackupService.ScopedRestorePreparation> Prepare(Fixture f, bool confirmed = true,
        string? reviewed = null, Func<bool>? gameRunning = null) =>
        f.Backup.PrepareScopedEmulatorRestoreAsync(f.Library, f.Game, f.Archive.Id, f.Archive.ArchiveSha256,
            f.Folder, reviewed ?? f.Fingerprint, confirmed, gameRunning ?? (() => false), default);

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void CheckGameUnchanged(Fixture f)
    {
        Assert.Equal("current bytes", File.ReadAllText(Path.Combine(f.Folder, "progress.dat")));
        Assert.Equal("untouched content", File.ReadAllText(Path.Combine(f.Folder, "unrelated.dat")));
        Assert.False(File.Exists(Path.Combine(f.Folder, "missing.dat")));
        Assert.Equal(2, Directory.GetFileSystemEntries(f.Folder).Length);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
