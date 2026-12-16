using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameSaveRestoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-restore-test-" + Guid.NewGuid().ToString("N"));
    private readonly string _source;
    private readonly string _backups;
    private bool _gaming;

    public GameSaveRestoreTests()
    {
        _source = Path.Combine(_root, "Game", "Saves");
        _backups = Path.Combine(_root, "Managed");
        Directory.CreateDirectory(_source);
        Directory.CreateDirectory(_backups);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private GameSaveBackupService Make() => new(_backups, () => _gaming, () => CancellationToken.None);

    private async Task<GameSaveBackupDto> BackupOfSampleAsync(GameSaveBackupService service)
    {
        Directory.CreateDirectory(Path.Combine(_source, "slot1"));
        await File.WriteAllTextAsync(Path.Combine(_source, "slot1", "profile.dat"), "original-profile");
        await File.WriteAllTextAsync(Path.Combine(_source, "settings.ini"), "saves=true");
        return await service.CreateAsync(new GameSaveBackupRequest(_source, "Sample"), CancellationToken.None);
    }

    [Fact]
    public async Task Dry_run_lists_actions_and_writes_nothing()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        await File.WriteAllTextAsync(Path.Combine(_source, "settings.ini"), "changed");
        File.Delete(Path.Combine(_source, "slot1", "profile.dat"));

        var plan = await service.PlanRestoreAsync(backup.Id, _source, CancellationToken.None);

        Assert.True(plan.Ok, plan.Message);
        Assert.Equal("overwrite", plan.Items.Single(i => i.Name == "settings.ini").Action);
        Assert.Equal("create", plan.Items.Single(i => i.Name == "slot1/profile.dat").Action);
        Assert.Equal("changed", await File.ReadAllTextAsync(Path.Combine(_source, "settings.ini")));
        Assert.False(File.Exists(Path.Combine(_source, "slot1", "profile.dat")));
        Assert.Single(service.List()); // no pre-restore backup from a dry run
    }

    [Fact]
    public async Task Restore_needs_confirmation()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        await File.WriteAllTextAsync(Path.Combine(_source, "settings.ini"), "changed");

        var result = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(_source), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("changed", await File.ReadAllTextAsync(Path.Combine(_source, "settings.ini")));
    }

    [Fact]
    public async Task Restore_makes_pre_restore_backup_then_restores_and_verifies()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        await File.WriteAllTextAsync(Path.Combine(_source, "settings.ini"), "progress-after-backup");
        await File.WriteAllTextAsync(Path.Combine(_source, "extra.sav"), "keep-me");

        var result = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(_source, true), CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, result.FilesWritten);
        Assert.Equal("saves=true", await File.ReadAllTextAsync(Path.Combine(_source, "settings.ini")));
        Assert.Equal("keep-me", await File.ReadAllTextAsync(Path.Combine(_source, "extra.sav"))); // never deletes extras
        Assert.NotNull(result.PreRestoreBackupId);
        Assert.Equal(2, service.List().Count);
        Assert.True((await service.VerifyAsync(result.PreRestoreBackupId!, CancellationToken.None)).Valid);
        Assert.Empty(Directory.GetDirectories(_source, ".parux-restore-*")); // staging cleaned up

        // The pre-restore backup really holds the overwritten state.
        string other = Path.Combine(_root, "Elsewhere");
        Directory.CreateDirectory(other);
        var restoreOld = await service.RestoreAsync(result.PreRestoreBackupId!, new GameSaveRestoreRequest(other, true), CancellationToken.None);
        Assert.True(restoreOld.Success, restoreOld.Message);
        Assert.Equal("progress-after-backup", await File.ReadAllTextAsync(Path.Combine(other, "settings.ini")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unchanged_member_that_diverges_during_apply_prevents_verified_success(bool remove)
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        string changed = Path.Combine(_source, "settings.ini");
        string unchanged = Path.Combine(_source, "slot1", "profile.dat");
        await File.WriteAllTextAsync(changed, "progress");
        var plan = await service.PlanRestoreAsync(backup.Id, _source, default);
        Assert.True(plan.Ok);
        Assert.Equal("unchanged", plan.Items.Single(i => i.Name == "slot1/profile.dat").Action);

        bool diverged = false;
        bool ObserveIdle()
        {
            if (!diverged && File.ReadAllText(changed) == "saves=true")
            {
                diverged = true;
                if (remove) File.Delete(unchanged);
                else File.WriteAllText(unchanged, "modified-profile");
            }
            return false;
        }

        var result = await service.ApplyReviewedRestoreAsync(backup.Id,
            new GameSaveRestoreRequest(_source, true) { ReviewedFingerprint = plan.ReviewedFingerprint },
            default, ObserveIdle);

        Assert.True(diverged);
        Assert.False(result.Success);
        Assert.Equal(1, result.FilesWritten);
        Assert.Contains("marked unchanged", result.Message);
        Assert.Contains("No automatic rollback", result.Message);
        Assert.NotNull(result.PreRestoreBackupId);
        Assert.True((await service.VerifyAsync(result.PreRestoreBackupId, default)).Valid);
        Assert.Equal("saves=true", File.ReadAllText(changed));
        if (remove) Assert.False(File.Exists(unchanged));
        else Assert.Equal("modified-profile", File.ReadAllText(unchanged));
    }

    [Fact]
    public async Task A_regular_save_that_grows_after_move_keeps_the_safety_copy_and_stops_before_hashing()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        string restored = Path.Combine(_source, "settings.ini");
        const string concurrentSave = "larger local progress saved by another writer";
        await File.WriteAllTextAsync(restored, "earlier settings");
        var plan = await service.PlanRestoreAsync(backup.Id, _source, default);
        Assert.True(plan.Ok);
        bool changed = false;
        bool ObserveIdle()
        {
            if (!changed && File.ReadAllText(restored) == "saves=true")
            {
                changed = true;
                File.WriteAllText(restored, concurrentSave);
            }
            return false;
        }

        var result = await service.ApplyReviewedRestoreAsync(backup.Id,
            new GameSaveRestoreRequest(_source, true) { ReviewedFingerprint = plan.ReviewedFingerprint },
            default, ObserveIdle);

        Assert.True(changed);
        Assert.False(result.Success);
        Assert.Equal(1, result.FilesWritten);
        Assert.Contains("changed before its post-restore SHA-256 check", result.Message);
        Assert.Contains("No automatic rollback", result.Message);
        string preserved = Assert.IsType<string>(result.PreRestoreBackupId);
        Assert.True((await service.VerifyAsync(preserved, default)).Valid);
        Assert.Equal(concurrentSave, File.ReadAllText(restored));
        Assert.Empty(Directory.GetDirectories(_source, ".parux-restore-*"));
    }

    [Fact]
    public async Task Restore_into_empty_target_needs_no_pre_restore_backup()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        string empty = Path.Combine(_root, "Empty");
        Directory.CreateDirectory(empty);

        var result = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(empty, true), CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.FilesWritten);
        Assert.Null(result.PreRestoreBackupId);
        Assert.Equal("original-profile", await File.ReadAllTextAsync(Path.Combine(empty, "slot1", "profile.dat")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_appearing_after_the_safety_snapshot_is_never_overwritten(bool earlierWrite)
    {
        if (earlierWrite)
            File.WriteAllText(Path.Combine(_source, "a-first.dat"), "archived first slot");
        File.WriteAllText(Path.Combine(_source, "b-new.dat"), "archived later slot");
        var backup = await Make().CreateAsync(new GameSaveBackupRequest(_source, "Owned fixture"), default);
        string target = Directory.CreateDirectory(Path.Combine(_root, "NewSaves")).FullName;
        string first = Path.Combine(target, "a-first.dat");
        string late = Path.Combine(target, "b-new.dat");
        if (earlierWrite) File.WriteAllText(first, "pre-restore first slot");

        bool appeared = false;
        bool ObserveOrdinaryLocalWriter()
        {
            // Observe after backup and staged write admission, not merely
            // before the restore call when the path would be an overwrite.
            bool now = earlierWrite
                ? File.ReadAllText(first) == "archived first slot"
                : Directory.EnumerateDirectories(target, ".parux-restore-*").Any();
            if (!appeared && now)
            {
                using var fresh = new FileStream(late, FileMode.CreateNew);
                fresh.Write("fresh user save"u8);
                appeared = true;
            }
            return false; // no Gaming takeover: only an ordinary new file
        }

        var service = new GameSaveBackupService(_backups, ObserveOrdinaryLocalWriter, () => CancellationToken.None);
        var outcome = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(target, true), default);

        Assert.True(appeared);
        Assert.Equal("fresh user save", File.ReadAllText(late));
        Assert.False(outcome.Success);
        Assert.Equal(earlierWrite ? 1 : 0, outcome.FilesWritten);
        Assert.Empty(Directory.GetDirectories(target, ".parux-restore-*"));
        Assert.True((await Make().VerifyAsync(backup.Id, default)).Valid);
        if (earlierWrite)
        {
            Assert.Equal("archived first slot", File.ReadAllText(first));
            Assert.Contains("Partial restore", outcome.Message);
            string preserved = Assert.IsType<string>(outcome.PreRestoreBackupId);
            Assert.True((await Make().VerifyAsync(preserved, default)).Valid);
        }
        else
        {
            Assert.Null(outcome.PreRestoreBackupId);
            Assert.Contains("No save file was written", outcome.Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Destination_type_conflict_is_refused_before_any_save_is_written(bool parentIsFile)
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        string target = Directory.CreateDirectory(Path.Combine(_root, "ConflictingTarget")).FullName;
        string settings = Path.Combine(target, "settings.ini");
        await File.WriteAllTextAsync(settings, "current-settings");
        string slot = Path.Combine(target, "slot1");
        if (parentIsFile) await File.WriteAllTextAsync(slot, "keep-parent-file");
        else Directory.CreateDirectory(Path.Combine(slot, "profile.dat"));

        var review = await service.PlanRestoreAsync(backup.Id, target, default);
        Assert.False(review.Ok);
        var outcome = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(target, true), default);
        Assert.False(outcome.Success);
        Assert.Equal(0, outcome.FilesWritten);
        Assert.Null(outcome.PreRestoreBackupId);
        Assert.Equal("current-settings", await File.ReadAllTextAsync(settings));
        if (parentIsFile) Assert.Equal("keep-parent-file", await File.ReadAllTextAsync(slot));
        else Assert.True(Directory.Exists(Path.Combine(slot, "profile.dat")));
        Assert.Single(service.List());
    }

    [Fact]
    public async Task Gaming_interrupt_after_first_move_reports_partial_count_and_retains_snapshot()
    {
        var backup = await BackupOfSampleAsync(Make());
        string target = Directory.CreateDirectory(Path.Combine(_root, "InterruptedTarget")).FullName;
        string settings = Path.Combine(target, "settings.ini");
        string profile = Path.Combine(Directory.CreateDirectory(Path.Combine(target, "slot1")).FullName, "profile.dat");
        await File.WriteAllTextAsync(settings, "earlier-settings");
        await File.WriteAllTextAsync(profile, "earlier-profile");
        bool Gaming() => File.ReadAllText(settings) == "saves=true";
        var service = new GameSaveBackupService(_backups, Gaming, () => CancellationToken.None);

        var outcome = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(target, true), default);

        Assert.False(outcome.Success);
        Assert.Equal(1, outcome.FilesWritten);
        Assert.Contains("partial", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(outcome.PreRestoreBackupId);
        Assert.Equal("saves=true", await File.ReadAllTextAsync(settings));
        Assert.Equal("earlier-profile", await File.ReadAllTextAsync(profile));
        Assert.Empty(Directory.GetDirectories(target, ".parux-restore-*"));
        Assert.True((await Make().VerifyAsync(outcome.PreRestoreBackupId, default)).Valid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Observed_game_session_stops_restore_even_when_gaming_mode_is_off(bool afterFirstWrite)
    {
        var backup = await BackupOfSampleAsync(Make());
        string target = Directory.CreateDirectory(Path.Combine(_root, "PlayniteTarget")).FullName;
        string settings = Path.Combine(target, "settings.ini");
        string profile = Path.Combine(Directory.CreateDirectory(Path.Combine(target, "slot1")).FullName, "profile.dat");
        await File.WriteAllTextAsync(settings, "earlier-settings");
        await File.WriteAllTextAsync(profile, "earlier-profile");
        var service = Make();
        bool GameRunning() => afterFirstWrite
            ? File.ReadAllText(settings) == "saves=true"
            : Directory.EnumerateDirectories(target, ".parux-restore-*").Any();

        var outcome = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(target, true), default, GameRunning);

        Assert.False(outcome.Success);
        Assert.Equal(afterFirstWrite ? 1 : 0, outcome.FilesWritten);
        Assert.Equal(afterFirstWrite ? "saves=true" : "earlier-settings", File.ReadAllText(settings));
        Assert.Equal("earlier-profile", File.ReadAllText(profile));
        Assert.Contains(afterFirstWrite ? "Partial restore" : "No save file was written", outcome.Message);
        string previous = Assert.IsType<string>(outcome.PreRestoreBackupId);
        Assert.True((await service.VerifyAsync(previous, default)).Valid);
        Assert.Empty(Directory.GetDirectories(target, ".parux-restore-*"));
    }

    [Fact]
    public async Task A_game_start_during_the_safety_copy_does_not_publish_it_or_write_saves()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        string settings = Path.Combine(_source, "settings.ini");
        await File.WriteAllTextAsync(settings, "current settings");
        bool active = false;
        bool GameRunning() => active |= Directory.GetFiles(_backups, "*.partial").Length != 0;

        var outcome = await service.RestoreAsync(backup.Id, new(_source, true), default, GameRunning);

        Assert.True(active);
        Assert.False(outcome.Success);
        Assert.Equal(0, outcome.FilesWritten);
        Assert.Null(outcome.PreRestoreBackupId);
        Assert.Contains("No save file was written", outcome.Message);
        Assert.Equal("current settings", await File.ReadAllTextAsync(settings));
        Assert.Single(service.List());
        Assert.Empty(Directory.GetFiles(_backups, "*.partial"));
        Assert.Empty(Directory.GetDirectories(_source, ".parux-restore-*"));
    }

    [Fact]
    public async Task A_game_start_after_the_only_move_does_not_report_a_verified_restore()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        string settings = Path.Combine(_source, "settings.ini");
        await File.WriteAllTextAsync(settings, "current settings");
        bool GameRunning() => File.ReadAllText(settings) == "saves=true";

        var outcome = await service.RestoreAsync(backup.Id, new(_source, true), default, GameRunning);

        Assert.False(outcome.Success);
        Assert.Equal(1, outcome.FilesWritten);
        Assert.Contains("No automatic rollback", outcome.Message);
        string snapshot = Assert.IsType<string>(outcome.PreRestoreBackupId);
        Assert.True((await service.VerifyAsync(snapshot, default)).Valid);
        Assert.Equal("saves=true", await File.ReadAllTextAsync(settings));
        Assert.Empty(Directory.GetDirectories(_source, ".parux-restore-*"));
    }

    [Fact]
    public async Task Tampered_archive_is_refused_and_target_untouched()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        await File.WriteAllTextAsync(Path.Combine(_source, "settings.ini"), "newer");
        string zip = Path.Combine(_backups, "save-" + backup.Id + ".zip");
        byte[] bytes = await File.ReadAllBytesAsync(zip);
        bytes[bytes.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(zip, bytes);

        var plan = await service.PlanRestoreAsync(backup.Id, _source, CancellationToken.None);
        var result = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(_source, true), CancellationToken.None);

        Assert.False(plan.Ok);
        Assert.False(result.Success);
        Assert.Equal("newer", await File.ReadAllTextAsync(Path.Combine(_source, "settings.ini")));
        Assert.Single(service.List()); // no pre-restore backup either
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/abs.txt")]
    [InlineData(@"C:\evil.txt")]
    [InlineData("C:evil.txt")]
    [InlineData("back\\slash.txt")]
    [InlineData("stream.txt:hidden")]
    [InlineData("trailing.")]
    [InlineData("trailing /x")]
    [InlineData("")]
    [InlineData("a//b")]
    public void Names_that_could_escape_are_refused(string name)
    {
        string target = Path.Combine(_root, "T");
        Assert.False(GameSaveBackupService.TryResolveInside(target, name, out _));
    }

    [Fact]
    public void Plain_nested_name_resolves_inside_target()
    {
        string target = Path.Combine(_root, "T");
        Assert.True(GameSaveBackupService.TryResolveInside(target, "slot1/profile.dat", out string full));
        Assert.StartsWith(Path.GetFullPath(target), full);
    }

    [Fact]
    public async Task Hand_crafted_manifest_with_drive_relative_name_is_refused()
    {
        // ReadManifest only rejects "..", rooted-with-slash and empty parts; the restore layer must catch "C:x" itself.
        const string name = "C:evil.txt";
        byte[] content = "payload"u8.ToArray();
        string id = Guid.NewGuid().ToString("N");
        string zipPath = Path.Combine(_backups, "save-" + id + ".zip");
        using (var fs = new FileStream(zipPath, FileMode.CreateNew))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry(name);
            using var s = entry.Open();
            s.Write(content);
        }
        string zipHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(zipPath))).ToLowerInvariant();
        var manifest = new
        {
            Version = 1,
            Backup = new GameSaveBackupDto(id, "crafted", 1, content.Length, DateTime.UtcNow, zipHash),
            Items = new[] { new { Name = name, Bytes = (long)content.Length, Sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant() } }
        };
        await File.WriteAllTextAsync(Path.Combine(_backups, "save-" + id + ".json"), JsonSerializer.Serialize(manifest));
        string target = Path.Combine(_root, "Target");
        Directory.CreateDirectory(target);
        var service = Make();

        var plan = await service.PlanRestoreAsync(id, target, CancellationToken.None);
        var result = await service.RestoreAsync(id, new GameSaveRestoreRequest(target, true), CancellationToken.None);

        Assert.False(plan.Ok);
        Assert.False(result.Success);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Assert.False(File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "evil.txt")));
    }

    [Fact]
    public async Task Target_inside_managed_backup_folder_or_relative_is_refused()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);

        Assert.False((await service.PlanRestoreAsync(backup.Id, _backups, CancellationToken.None)).Ok);
        Assert.False((await service.PlanRestoreAsync(backup.Id, Path.Combine(_backups, "x"), CancellationToken.None)).Ok);
        Assert.False((await service.PlanRestoreAsync(backup.Id, _root, CancellationToken.None)).Ok); // contains the backup root
        Assert.False((await service.PlanRestoreAsync(backup.Id, "relative\\folder", CancellationToken.None)).Ok);
        Assert.False((await service.PlanRestoreAsync("not-an-id", _source, CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task Gaming_blocks_plan_and_restore()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);
        await File.WriteAllTextAsync(Path.Combine(_source, "settings.ini"), "newer");
        _gaming = true;

        Assert.False((await service.PlanRestoreAsync(backup.Id, _source, CancellationToken.None)).Ok);
        Assert.False((await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(_source, true), CancellationToken.None)).Success);
        Assert.Equal("newer", await File.ReadAllTextAsync(Path.Combine(_source, "settings.ini")));
    }

    [Fact]
    public async Task Unchanged_target_reports_nothing_to_do()
    {
        var service = Make();
        var backup = await BackupOfSampleAsync(service);

        var result = await service.RestoreAsync(backup.Id, new GameSaveRestoreRequest(_source, true), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, result.FilesWritten);
        Assert.Null(result.PreRestoreBackupId);
        Assert.Single(service.List());
    }
}
