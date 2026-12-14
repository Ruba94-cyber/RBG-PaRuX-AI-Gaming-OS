using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameSaveBackupSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-save-sync-" + Guid.NewGuid().ToString("N"));
    private bool _gaming;

    public GameSaveBackupSyncTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Each "PC" has its own managed backup directory (and its own config file beside it).
    private GameSaveBackupService Pc(string name)
    {
        string home = Path.Combine(_root, name);
        Directory.CreateDirectory(home);
        return new GameSaveBackupService(Path.Combine(home, "backups"), () => _gaming, () => CancellationToken.None);
    }

    private async Task<string> Backup(GameSaveBackupService pc, string label, string content)
    {
        string source = Path.Combine(_root, "saves-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "slot.dat"), content);
        return (await pc.CreateAsync(new GameSaveBackupRequest(source, label), CancellationToken.None)).Id;
    }

    private string Mirror()
    {
        string mirror = Path.Combine(_root, "cloud-folder");
        Directory.CreateDirectory(mirror);
        return mirror;
    }

    [Fact]
    public async Task A_backup_made_on_one_pc_reaches_another_pc_through_the_mirror_folder_and_verifies_there()
    {
        var a = Pc("A"); var b = Pc("B");
        string id = await Backup(a, "Slot 1", "progress=42");
        string mirror = Mirror();
        a.SetSyncFolder(mirror); b.SetSyncFolder(mirror);

        GameSaveSyncResultDto pushed = await a.SyncAsync(CancellationToken.None);
        Assert.Equal(1, pushed.Pushed);
        Assert.Empty(pushed.Problems);
        Assert.True(File.Exists(Path.Combine(mirror, "PaRuX-save-backups", "save-" + id + ".zip")));

        GameSaveSyncResultDto pulled = await b.SyncAsync(CancellationToken.None);
        Assert.Equal(1, pulled.Pulled);
        GameSaveBackupDto arrived = Assert.Single(b.List());
        Assert.Equal(id, arrived.Id);
        Assert.True((await b.VerifyAsync(id, CancellationToken.None)).Valid);
    }

    [Fact]
    public async Task A_second_sync_changes_nothing_and_never_overwrites()
    {
        var a = Pc("A");
        await Backup(a, "One", "a");
        a.SetSyncFolder(Mirror());
        await a.SyncAsync(CancellationToken.None);
        GameSaveSyncResultDto again = await a.SyncAsync(CancellationToken.None);
        Assert.Equal(0, again.Pushed);
        Assert.Equal(0, again.Pulled);
        Assert.Equal(1, again.AlreadyThere);
    }

    [Fact]
    public async Task Existing_pair_counts_presence_without_reading_payload_but_not_with_a_different_length()
    {
        var a = Pc("A");
        var b = Pc("B");
        string id = await Backup(a, "Slot", "original archive");
        string mirror = Mirror();
        a.SetSyncFolder(mirror);
        b.SetSyncFolder(mirror);
        Assert.Equal(1, (await a.SyncAsync(default)).Pushed);

        string zip = Path.Combine(mirror, "PaRuX-save-backups", "save-" + id + ".zip");
        byte[] bytes = File.ReadAllBytes(zip);
        byte[] sameLength = new byte[bytes.Length];
        File.WriteAllBytes(zip, sameLength);
        var present = await a.SyncAsync(default);
        Assert.Equal(1, present.AlreadyThere); // no hashing/inflating a no-op
        Assert.Equal(0, present.Pushed);
        Assert.Equal(sameLength, File.ReadAllBytes(zip));

        var refusedImport = await b.SyncAsync(default);
        Assert.Equal(0, refusedImport.Pulled); // actual new transfer still verifies all bytes
        Assert.Single(refusedImport.Problems);
        Assert.Empty(b.List());

        byte[] differentLength = new byte[bytes.Length + 1];
        File.WriteAllBytes(zip, differentLength);
        var different = await a.SyncAsync(default);
        Assert.Equal(0, different.AlreadyThere);
        Assert.Equal(0, different.Pushed);
        Assert.Single(different.Problems);
        Assert.Equal(differentLength, File.ReadAllBytes(zip));
    }

    [Fact]
    public async Task A_mirror_archive_that_was_tampered_with_is_refused_and_leaves_nothing_behind()
    {
        var a = Pc("A"); var b = Pc("B");
        string id = await Backup(a, "Slot", "good");
        string mirror = Mirror();
        a.SetSyncFolder(mirror); b.SetSyncFolder(mirror);
        await a.SyncAsync(CancellationToken.None);

        string zip = Path.Combine(mirror, "PaRuX-save-backups", "save-" + id + ".zip");
        byte[] bytes = await File.ReadAllBytesAsync(zip);
        bytes[bytes.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(zip, bytes);

        GameSaveSyncResultDto result = await b.SyncAsync(CancellationToken.None);
        Assert.Equal(0, result.Pulled);
        Assert.NotEmpty(result.Problems);
        Assert.Empty(b.List());
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "B", "backups"), "save-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_existing_orphan_archive_is_neither_adopted_nor_deleted_in_either_direction(bool fromMirror)
    {
        var a = Pc("A");
        var b = Pc("B");
        string id = await Backup(a, "Slot", "portable backup");
        string mirror = Mirror();
        a.SetSyncFolder(mirror);
        b.SetSyncFolder(mirror);
        string mirrorData = Directory.CreateDirectory(Path.Combine(mirror, "PaRuX-save-backups")).FullName;
        if (fromMirror) Assert.Equal(1, (await a.SyncAsync(default)).Pushed);
        string destination = fromMirror
            ? Directory.CreateDirectory(Path.Combine(_root, "B", "backups")).FullName
            : mirrorData;
        string zip = Path.Combine(destination, "save-" + id + ".zip");
        string json = Path.Combine(destination, "save-" + id + ".json");
        byte[] owned = "previously retained user backup bytes"u8.ToArray();
        File.WriteAllBytes(zip, owned);

        GameSaveSyncResultDto result = await (fromMirror ? b : a).SyncAsync(default);

        Assert.Equal(0, result.Pulled);
        Assert.Equal(0, result.Pushed);
        Assert.Single(result.Problems);
        Assert.Equal(owned, File.ReadAllBytes(zip));
        Assert.False(File.Exists(json));
        Assert.Empty(Directory.EnumerateFiles(destination, ".parux-save-sync-*"));
        Assert.True((await a.VerifyAsync(id, default)).Valid);
    }

    private static void OccupyArchiveSlots(string directory, int first, int count)
    {
        Directory.CreateDirectory(directory);
        for (int i = first; i < first + count; i++)
            File.WriteAllText(Path.Combine(directory, $"save-{i:x32}.zip"), "previously retained bytes");
    }

    [Fact]
    public async Task A_mirror_pair_counts_once_but_archive_only_slots_are_not_free()
    {
        var pc = Pc("A");
        string mirror = Mirror();
        pc.SetSyncFolder(mirror);
        await Backup(pc, "Existing", "paired");
        Assert.Equal(1, (await pc.SyncAsync(default)).Pushed);
        string data = Path.Combine(mirror, "PaRuX-save-backups");
        OccupyArchiveSlots(data, first: 1, count: 198);

        await Backup(pc, "New", "second complete pair");
        var admitted = await pc.SyncAsync(default);
        Assert.Equal(1, admitted.Pushed);
        Assert.Equal(1, admitted.AlreadyThere);
        Assert.Empty(admitted.Problems);

        string blocked = await Backup(pc, "Blocked", "remaining unrelated save");
        var atLimit = await pc.SyncAsync(default);
        Assert.Equal(0, atLimit.Pushed);
        Assert.Equal(2, atLimit.AlreadyThere);
        Assert.Contains("capacity", Assert.Single(atLimit.Problems));
        Assert.False(File.Exists(Path.Combine(data, $"save-{blocked}.zip")));
        Assert.Equal(200, Directory.EnumerateFiles(data, "*.zip").Count());
        Assert.Equal(2, Directory.EnumerateFiles(data, "*.json").Count());
        Assert.Equal("previously retained bytes", File.ReadAllText(Path.Combine(data, $"save-{1:x32}.zip")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Archive_only_local_records_count_for_both_pulling_and_creating(bool pull)
    {
        var origin = Pc("A");
        var destination = Pc("B");
        await Backup(origin, "Slot", "owned backup");
        string mirror = Mirror();
        origin.SetSyncFolder(mirror);
        destination.SetSyncFolder(mirror);
        Assert.Equal(1, (await origin.SyncAsync(default)).Pushed);
        string local = Path.Combine(_root, "B", "backups");
        OccupyArchiveSlots(local, first: 1, count: 100);

        if (pull)
        {
            var result = await destination.SyncAsync(default);
            Assert.Equal(0, result.Pulled);
            Assert.Contains("capacity", Assert.Single(result.Problems));
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Backup(destination, "New", "new local backup"));
            Assert.Contains("capacity", error.Message);
        }
        Assert.Equal(100, Directory.EnumerateFiles(local, "*.zip").Count());
        Assert.Empty(Directory.EnumerateFiles(local, "*.json"));
    }

    [Fact]
    public async Task A_case_variant_archive_occupies_its_exact_logical_slot_without_holding_unrelated_slots()
    {
        var pc = Pc("A");
        string held = await Backup(pc, "Existing", "local bytes");
        string independent = await Backup(pc, "Independent", "another save");
        string mirror = Mirror();
        pc.SetSyncFolder(mirror);
        string data = Directory.CreateDirectory(Path.Combine(mirror, "PaRuX-save-backups")).FullName;
        string occupied = Path.Combine(data, $"SAVE-{held}.ZIP");
        File.WriteAllText(occupied, "previously retained");
        var result = await pc.SyncAsync(default);
        Assert.Equal(1, result.Pushed);
        Assert.Single(result.Problems);
        Assert.Equal("previously retained", File.ReadAllText(occupied));
        Assert.False(File.Exists(Path.Combine(data, $"save-{held}.json")));
        Assert.True(File.Exists(Path.Combine(data, $"save-{independent}.json")));
    }

    [Fact]
    public async Task A_newly_retained_destination_archive_consumes_the_last_slot_in_the_same_sync()
    {
        var origin = Pc("A");
        string oldest = await Backup(origin, "Older", "first source archive");
        string newest = await Backup(origin, "Newer", "second source archive");
        string mirror = Mirror();
        origin.SetSyncFolder(mirror);
        string data = Path.Combine(mirror, "PaRuX-save-backups");
        OccupyArchiveSlots(data, first: 1, count: 199);
        string? collidedId = null;
        bool ObserveOtherWriter()
        {
            if (collidedId is not null) return false;
            foreach (string candidate in new[] { oldest, newest })
            {
                string zip = Path.Combine(data, $"save-{candidate}.zip");
                string manifest = Path.Combine(data, $"save-{candidate}.json");
                if (!File.Exists(zip) || File.Exists(manifest)) continue;
                File.WriteAllText(manifest, "another sync writer's marker");
                collidedId = candidate;
                break;
            }
            return false;
        }
        var sync = new GameSaveBackupService(Path.Combine(_root, "A", "backups"), ObserveOtherWriter, () => CancellationToken.None);
        var result = await sync.SyncAsync(default);
        Assert.NotNull(collidedId);
        Assert.Equal(0, result.Pushed);
        Assert.Equal(2, result.Problems.Count);
        Assert.Contains(result.Problems, problem => problem.Contains("capacity", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(data, $"save-{collidedId}.zip")));
        Assert.Equal("another sync writer's marker", File.ReadAllText(Path.Combine(data, $"save-{collidedId}.json")));
        string blocked = collidedId == newest ? oldest : newest;
        Assert.False(File.Exists(Path.Combine(data, $"save-{blocked}.zip")));
        Assert.Equal(200, Directory.EnumerateFiles(data, "*.zip").Count());
    }

    [Fact]
    public async Task A_manifest_collision_after_verified_archive_publication_preserves_both_files_for_owner_review()
    {
        var a = Pc("A");
        string id = await Backup(a, "Slot", "archive bytes");
        string mirror = Mirror();
        a.SetSyncFolder(mirror);
        string mirrorData = Directory.CreateDirectory(Path.Combine(mirror, "PaRuX-save-backups")).FullName;
        string zip = Path.Combine(mirrorData, "save-" + id + ".zip");
        string json = Path.Combine(mirrorData, "save-" + id + ".json");
        string backup = Path.Combine(_root, "A", "backups", "save-" + id + ".zip");
        byte[] expected = File.ReadAllBytes(backup);
        bool appeared = false;
        bool ObserveLocalWriter()
        {
            if (!appeared && File.Exists(zip) && !File.Exists(json))
            {
                // Another ordinary writer wins the destination name at the
                // manifest publication boundary, without touching the ZIP.
                using var occupied = new FileStream(json, FileMode.CreateNew);
                occupied.Write("other owner metadata"u8);
                appeared = true;
            }
            return false;
        }
        var service = new GameSaveBackupService(Path.GetDirectoryName(backup)!, ObserveLocalWriter, () => CancellationToken.None);

        GameSaveSyncResultDto result = await service.SyncAsync(default);

        Assert.True(appeared);
        Assert.Equal(0, result.Pushed);
        Assert.Single(result.Problems);
        Assert.Equal(expected, File.ReadAllBytes(zip));
        Assert.Equal("other owner metadata", File.ReadAllText(json));
        Assert.Empty(Directory.EnumerateFiles(mirrorData, ".parux-save-sync-*"));
        Assert.True((await a.VerifyAsync(id, default)).Valid);

        GameSaveSyncResultDto repeated = await a.SyncAsync(default);
        Assert.Equal(0, repeated.Pushed);
        Assert.Equal(0, repeated.AlreadyThere);
        Assert.Single(repeated.Problems);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Sync_defers_for_observed_playnite_game_even_with_gaming_mode_off(bool pull, bool midCopy)
    {
        var a = Pc("A");
        var b = Pc("B");
        string id = await Backup(a, "Slot", "saved progress");
        string mirror = Mirror();
        a.SetSyncFolder(mirror);
        b.SetSyncFolder(mirror);
        if (pull) Assert.Equal(1, (await a.SyncAsync(default)).Pushed);
        var syncing = pull ? b : a;
        string destination = pull ? Path.Combine(_root, "B", "backups") : Path.Combine(mirror, "PaRuX-save-backups");
        bool observed = false;
        bool GameRunning()
        {
            if (observed) return false; // A short signal must still stop this admitted sync.
            return observed = !midCopy || (Directory.Exists(destination) &&
                Directory.EnumerateFiles(destination, ".parux-save-sync-*.zip").Any());
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => syncing.SyncWithSessionGuardAsync(default, GameRunning));

        Assert.True(observed);
        if (Directory.Exists(destination))
        {
            Assert.Empty(Directory.GetFiles(destination, "save-*"));
            Assert.Empty(Directory.GetFiles(destination, ".parux-save-sync-*"));
        }
        Assert.True((await a.VerifyAsync(id, default)).Valid);
        var retry = await syncing.SyncWithSessionGuardAsync(default, () => false);
        Assert.Equal(1, pull ? retry.Pulled : retry.Pushed);
        Assert.True(File.Exists(Path.Combine(destination, "save-" + id + ".json")));
    }

    [Fact]
    public async Task Sync_needs_a_folder_and_refuses_the_managed_directory_and_Gaming()
    {
        var a = Pc("A");
        await Assert.ThrowsAsync<InvalidDataException>(() => a.SyncAsync(CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => a.SetSyncFolder(Path.Combine(_root, "does-not-exist")));
        Directory.CreateDirectory(Path.Combine(_root, "A", "backups"));
        Assert.Throws<InvalidDataException>(() => a.SetSyncFolder(Path.Combine(_root, "A", "backups")));
        Assert.Throws<InvalidDataException>(() => a.SetSyncFolder("relative\\path"));

        a.SetSyncFolder(Mirror());
        _gaming = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SyncAsync(CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => a.SetSyncFolder(null));
    }

    [Fact]
    public async Task The_folder_cannot_change_until_the_admitted_sync_releases_it()
    {
        var a = Pc("A");
        string mirror = Mirror();
        string replacement = Directory.CreateDirectory(Path.Combine(_root, "replacement")).FullName;
        a.SetSyncFolder(mirror);
        string managed = Directory.CreateDirectory(Path.Combine(_root, "A", "backups")).FullName;
        using var diskLease = new FileStream(Path.Combine(managed, ".backup-lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var cts = new CancellationTokenSource();
        Task<GameSaveSyncResultDto> pending = a.SyncAsync(cts.Token);

        try
        {
            Assert.False(pending.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => a.SetSyncFolder(replacement));
            Assert.Throws<InvalidOperationException>(() => a.SetSyncFolder(null));
            Assert.Equal(mirror, a.SyncStatus().Folder);
        }
        finally
        {
            cts.Cancel();
            // The token may already be canceled when the pending disk lease wakes.
            try { await pending; } catch (OperationCanceledException) { }
        }

        Assert.Equal(replacement, a.SetSyncFolder(replacement).Folder);
        Assert.Equal(replacement, Pc("A").SyncStatus().Folder);
    }

    [Fact]
    public void A_failed_clear_does_not_report_success()
    {
        var a = Pc("A");
        string occupied = Directory.CreateDirectory(Path.Combine(_root, "A", "game-save-sync.json")).FullName;
        string witness = Path.Combine(occupied, "keep.txt");
        File.WriteAllText(witness, "not a config file");

        Exception? failure = Record.Exception(() => a.SetSyncFolder(null));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal("not a config file", File.ReadAllText(witness));
    }

    [Fact]
    public void A_failed_folder_update_does_not_leave_private_staging_files()
    {
        var a = Pc("A");
        string home = Path.Combine(_root, "A");
        string occupied = Directory.CreateDirectory(Path.Combine(home, "game-save-sync.json")).FullName;

        Exception? failure = Record.Exception(() => a.SetSyncFolder(Mirror()));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal(occupied, Assert.Single(Directory.EnumerateFileSystemEntries(home)));
    }

    [Fact]
    public async Task Corrupt_settings_are_not_disabled_and_cannot_trigger_sync_or_clear_conflict_review()
    {
        var a = Pc("A");
        string path = Path.Combine(_root, "A", "game-save-sync.json");
        const string broken = "{malformed saved configuration";
        File.WriteAllText(path, broken);
        var status = a.SyncStatus();
        Assert.True(status.ConfigurationUnavailable);
        Assert.False(status.Configured);
        Assert.Equal("", status.Folder);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => a.SyncAsync(default));
        Assert.Contains("saved sync settings", failure.Message);
        Assert.Throws<InvalidDataException>(() => a.SyncConflicts());
        Assert.Equal(broken, File.ReadAllText(path));
        Assert.False(Directory.Exists(Path.Combine(_root, "A", "backups")));

        string chosen = Mirror();
        Assert.True(a.SetSyncFolder(chosen).Configured); // explicit owner recovery
        Assert.Equal(chosen, a.SyncStatus().Folder);
        Assert.False(a.SyncStatus().ConfigurationUnavailable);
    }

    [Fact]
    public void A_directory_at_the_settings_path_is_unavailable_not_disabled()
    {
        var a = Pc("A");
        Directory.CreateDirectory(Path.Combine(_root, "A", "game-save-sync.json"));
        Assert.True(a.SyncStatus().ConfigurationUnavailable);
    }

    [Fact]
    public void Missing_settings_are_distinct_from_an_invalid_path_or_oversized_saved_settings()
    {
        var a = Pc("A");
        string path = Path.Combine(_root, "A", "game-save-sync.json");
        Assert.False(a.SyncStatus().ConfigurationUnavailable);
        File.WriteAllText(path, """{"Folder":"relative/path"}""");
        Assert.True(a.SyncStatus().ConfigurationUnavailable);

        string chosen = Mirror();
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { Folder = chosen }) + new string(' ', 8192));
        Assert.True(a.SyncStatus().ConfigurationUnavailable);

        a.SetSyncFolder(null); // explicit owner recovery
        Assert.False(a.SyncStatus().Configured);
        Assert.False(a.SyncStatus().ConfigurationUnavailable);
    }

    [Fact]
    public void Sync_status_remains_compatible_with_older_payloads()
    {
        const string oldPayload = """{"Folder":"","Configured":false}""";
        var old = System.Text.Json.JsonSerializer.Deserialize<GameSaveSyncStatusDto>(oldPayload)!;
        Assert.False(old.ConfigurationUnavailable);
        Assert.Equal(oldPayload, System.Text.Json.JsonSerializer.Serialize(old));
        var unavailable = old with { ConfigurationUnavailable = true };
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<GameSaveSyncStatusDto>(
            System.Text.Json.JsonSerializer.Serialize(unavailable))!.ConfigurationUnavailable);
    }

    [Fact]
    public void The_folder_choice_is_remembered_and_can_be_cleared()
    {
        var a = Pc("A");
        string mirror = Mirror();
        Assert.False(a.SyncStatus().Configured);
        a.SetSyncFolder(mirror);
        Assert.Equal(Path.GetFullPath(mirror), Pc("A").SyncStatus().Folder);
        Assert.False(a.SetSyncFolder("").Configured);
        Assert.False(Pc("A").SyncStatus().Configured);
    }
}
