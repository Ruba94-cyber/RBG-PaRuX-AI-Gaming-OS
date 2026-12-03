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
