using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameSaveSyncAdmissionSnapshotTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-save-sync-admission-").FullName;
    private string Mirror => Path.Combine(_root, "Mirror");
    private string MirrorData => Path.Combine(Mirror, "PaRuX-save-backups");
    private string Backups(string pc) => Path.Combine(_root, pc, "backups");

    [Fact]
    public async Task A_new_mirror_member_of_a_held_fork_cannot_join_an_already_admitted_sync()
    {
        var a = Pc("A");
        var b = Pc("B");
        string mirrorHead = await Backup(a, "Game X", "mirror play");
        Assert.Equal(1, (await a.SyncAsync(default)).Pushed);
        string localHead = await Backup(b, "Game X", "local play");
        string late = await Backup(a, "Game X", "later mirror play");
        string independent = await Backup(b, "Game Y", "independent play");

        bool copied = false;
        bool PublishOrdinaryRemoteBackupDuringTransfer()
        {
            if (!copied && Directory.EnumerateFiles(MirrorData, ".parux-save-sync-*.zip").Any())
            {
                File.Copy(Archive(Backups("A"), late), Archive(MirrorData, late));
                File.Copy(Manifest(Backups("A"), late), Manifest(MirrorData, late));
                copied = true;
            }
            return false;
        }
        var sync = new GameSaveBackupService(Backups("B"), PublishOrdinaryRemoteBackupDuringTransfer,
            () => CancellationToken.None);

        GameSaveSyncResultDto result = await sync.SyncAsync(default);

        Assert.True(copied);
        Assert.Equal(new[] { "Game X" }, result.Conflicts);
        Assert.Equal(1, result.Pushed);
        Assert.Equal(0, result.Pulled);
        Assert.Equal(new[] { localHead, independent }.Order(StringComparer.Ordinal),
            b.List().Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Archive(MirrorData, independent)));
        Assert.True(File.Exists(Archive(MirrorData, late)));
        Assert.True(File.Exists(Archive(MirrorData, mirrorHead)));

        var preview = Assert.Single(b.SyncConflicts().Conflicts);
        Assert.Equal("Game X", preview.Label);
        Assert.Equal(2, preview.MirrorOnlyCount);
        Assert.Equal(0, (await b.SyncAsync(default)).Pulled); // requires review even in the next scan
    }

    [Fact]
    public async Task A_manifest_that_changes_after_admission_is_not_imported_but_the_exact_control_is()
    {
        var a = Pc("A");
        var b = Pc("B");
        string changed = await Backup(a, "Remote before", "remote one");
        string exact = await Backup(a, "Exact control", "remote two");
        Assert.Equal(2, (await a.SyncAsync(default)).Pushed);
        string unrelatedPush = await Backup(b, "Different local game", "local");
        string manifest = Manifest(MirrorData, changed);

        bool changedAfterAdmission = false;
        bool UpdateOrdinaryMetadataDuringTransfer()
        {
            if (!changedAfterAdmission && Directory.EnumerateFiles(MirrorData, ".parux-save-sync-*.zip").Any())
            {
                var document = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
                document["Backup"]!.AsObject()["Label"] = "Remote after";
                File.WriteAllText(manifest, document.ToJsonString());
                changedAfterAdmission = true;
            }
            return false;
        }
        var sync = new GameSaveBackupService(Backups("B"), UpdateOrdinaryMetadataDuringTransfer,
            () => CancellationToken.None);

        GameSaveSyncResultDto result = await sync.SyncAsync(default);

        Assert.True(changedAfterAdmission);
        Assert.Equal(1, result.Pushed);
        Assert.Equal(1, result.Pulled);
        Assert.Single(result.Problems);
        Assert.True(File.Exists(Archive(MirrorData, unrelatedPush)));
        Assert.True((await b.VerifyAsync(exact, default)).Valid);
        Assert.False(File.Exists(Archive(Backups("B"), changed)));
        Assert.False(File.Exists(Manifest(Backups("B"), changed)));
        Assert.Contains("Remote after", File.ReadAllText(manifest));
    }

    [Theory]
    [InlineData(true, 101)]
    [InlineData(false, 201)]
    public async Task An_over_capacity_inventory_is_not_treated_as_complete(bool local, int limitPlusOne)
    {
        var a = Pc("A");
        var b = Pc("B");
        string mirrorHead = await Backup(a, "Shared game", "mirror");
        Assert.Equal(1, (await a.SyncAsync(default)).Pushed);
        string localHead = await Backup(b, "Shared game", "local");
        string independent = await Backup(b, "Independent game", "local");
        var review = Assert.Single(b.SyncConflicts().Conflicts);
        string directory = local ? Backups("B") : MirrorData;
        int originalCount = Directory.GetFiles(directory, "save-*.json").Length;
        for (int i = originalCount; i < limitPlusOne; i++)
            File.WriteAllText(Path.Combine(directory, $"save-incomplete-{i}.json"), "{}");

        await Assert.ThrowsAsync<InvalidDataException>(() => b.SyncAsync(default));
        Assert.Throws<InvalidDataException>(() => b.SyncConflicts());
        Assert.Throws<InvalidDataException>(() => b.ResolveConflict(review.Label, "keep-both", review.ReviewRevision));
        Assert.False(File.Exists(Archive(MirrorData, independent)));
        Assert.False(File.Exists(Archive(Backups("B"), mirrorHead)));
        Assert.True(File.Exists(Archive(Backups("B"), localHead)));
        Assert.Equal(limitPlusOne, Directory.GetFiles(directory, "save-*.json").Length);
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 200)]
    public async Task Sync_respects_an_exactly_full_destination_even_with_incomplete_entries(bool local, int limit)
    {
        var a = Pc("A");
        var b = Pc("B");
        string existing = await Backup(a, "Existing", "existing");
        Assert.Equal(1, (await a.SyncAsync(default)).Pushed);
        string incoming = local ? existing : await Backup(a, "New", "new");
        string directory = local ? Directory.CreateDirectory(Backups("B")).FullName : MirrorData;
        int originalCount = Directory.GetFiles(directory, "save-*.json").Length;
        for (int i = originalCount; i < limit; i++)
            File.WriteAllText(Path.Combine(directory, $"save-incomplete-{i}.json"), "{}");

        var result = await (local ? b : a).SyncAsync(default);
        Assert.Equal(0, result.Pushed);
        Assert.Equal(0, result.Pulled);
        Assert.Equal(local ? 0 : 1, result.AlreadyThere);
        Assert.Single(result.Problems);
        Assert.False(File.Exists(Archive(directory, incoming)));
        Assert.Equal(limit, Directory.GetFiles(directory, "save-*.json").Length);
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 200)]
    public async Task Only_one_of_two_new_pairs_uses_the_last_destination_slot(bool local, int limit)
    {
        var a = Pc("A");
        var b = Pc("B");
        string first = await Backup(a, "One", "first");
        string second = await Backup(a, "Two", "second");
        if (local) Assert.Equal(2, (await a.SyncAsync(default)).Pushed);
        string directory = Directory.CreateDirectory(local ? Backups("B") : MirrorData).FullName;
        for (int i = 0; i < limit - 1; i++)
            File.WriteAllText(Path.Combine(directory, $"save-incomplete-{i}.json"), "{}");

        var result = await (local ? b : a).SyncAsync(default);
        Assert.Equal(local ? 0 : 1, result.Pushed);
        Assert.Equal(local ? 1 : 0, result.Pulled);
        Assert.Single(result.Problems);
        Assert.Single(new[] { first, second }.Where(id => File.Exists(Archive(directory, id))));
        Assert.Equal(limit, Directory.GetFiles(directory, "save-*.json").Length);
    }

    private GameSaveBackupService Pc(string pc)
    {
        Directory.CreateDirectory(Path.Combine(_root, pc));
        Directory.CreateDirectory(Mirror);
        var service = new GameSaveBackupService(Backups(pc), () => false, () => CancellationToken.None);
        service.SetSyncFolder(Mirror);
        return service;
    }

    private async Task<string> Backup(GameSaveBackupService service, string label, string content)
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(source, "slot.dat"), content);
        return (await service.CreateAsync(new GameSaveBackupRequest(source, label), default)).Id;
    }

    private static string Archive(string folder, string id) => Path.Combine(folder, "save-" + id + ".zip");
    private static string Manifest(string folder, string id) => Path.Combine(folder, "save-" + id + ".json");
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
