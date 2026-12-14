using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameSaveSyncIdentityConflictTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-save-identity-" + Guid.NewGuid().ToString("N"));
    private string Mirror => Path.Combine(_root, "mirror");
    private string MirrorData => Path.Combine(Mirror, "PaRuX-save-backups");
    private string Backups(string pc) => Path.Combine(_root, pc, "backups");

    private GameSaveBackupService Pc(string name)
    {
        Directory.CreateDirectory(Mirror);
        Directory.CreateDirectory(Path.GetDirectoryName(Backups(name))!);
        var pc = new GameSaveBackupService(Backups(name), () => false, () => CancellationToken.None);
        pc.SetSyncFolder(Mirror);
        return pc;
    }

    private async Task<string> Backup(GameSaveBackupService pc, string label)
    {
        string source = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "slot.dat"), "synthetic save");
        return (await pc.CreateAsync(new GameSaveBackupRequest(source, label), default)).Id;
    }

    private static string Manifest(string directory, string id) => Path.Combine(directory, "save-" + id + ".json");

    [Theory]
    [InlineData("archive digest")]
    [InlineData("item digest")]
    [InlineData("binding")]
    [InlineData("other label")]
    public async Task Contradictory_shared_id_pauses_both_histories_but_unrelated_backups_still_sync(string change)
    {
        var a = Pc("A");
        var b = Pc("B");
        string common = await Backup(a, "Alpha");
        Assert.Equal(1, (await a.SyncAsync(default)).Pushed);
        Assert.Equal(1, (await b.SyncAsync(default)).Pulled);

        string otherLabel = change == "other label" ? "Beta" : "Alpha";
        string mirrorOnly = await Backup(a, otherLabel);
        Assert.Equal(1, (await a.SyncAsync(default)).Pushed);
        string localOnly = await Backup(b, "Alpha");
        string independent = await Backup(b, "Celeste");

        string localPath = Manifest(Backups("B"), common);
        string mirrorPath = Manifest(MirrorData, common);
        string original = await File.ReadAllTextAsync(localPath);
        var document = JsonNode.Parse(original)!.AsObject();
        switch (change)
        {
            case "archive digest": document["Backup"]!["ArchiveSha256"] = new string('a', 64); break;
            case "item digest": document["Items"]![0]!["Sha256"] = new string('b', 64); break;
            case "binding": document["ImportedGameId"] = new string('c', 32); break;
            case "other label": document["Backup"]!["Label"] = otherLabel; break;
        }
        // A semantically valid but contradictory completion record in a synthetic mirror.
        string changed = document.ToJsonString();
        await File.WriteAllTextAsync(mirrorPath, changed);

        var preview = b.SyncConflicts();
        var result = await b.SyncAsync(default);

        Assert.False(File.Exists(Manifest(MirrorData, localOnly)));
        Assert.False(File.Exists(Manifest(Backups("B"), mirrorOnly)));
        Assert.True(File.Exists(Manifest(MirrorData, independent)));
        Assert.Equal((1, 0, 0), (result.Pushed, result.Pulled, result.AlreadyThere));
        Assert.Empty(preview.Conflicts);
        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Problems);
        string[] labels = otherLabel == "Alpha" ? ["Alpha"] : ["Alpha", "Beta"];
        Assert.Equal(labels, preview.IdentityConflictLabels.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(labels, result.IdentityConflictLabels.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(original, await File.ReadAllTextAsync(localPath));
        Assert.Equal(changed, await File.ReadAllTextAsync(mirrorPath));
    }

    [Fact]
    public async Task A_contradictory_shared_timestamp_cannot_hide_a_fork_as_old_stragglers()
    {
        var a = Pc("A");
        var b = Pc("B");
        string common = await Backup(a, "Alpha");
        await a.SyncAsync(default);
        await b.SyncAsync(default);
        await Task.Delay(20);

        string mirrorOnly = await Backup(a, "Alpha");
        string localOnly = await Backup(b, "Alpha");
        await a.SyncAsync(default);
        string shared = Manifest(Backups("B"), common);
        var document = JsonNode.Parse(await File.ReadAllTextAsync(shared))!.AsObject();
        document["Backup"]!["CreatedUtc"] = JsonValue.Create(DateTime.UtcNow.AddDays(1));
        await File.WriteAllTextAsync(shared, document.ToJsonString());

        var result = await b.SyncAsync(default);
        Assert.Equal((0, 0), (result.Pushed, result.Pulled));
        Assert.False(File.Exists(Manifest(MirrorData, localOnly)));
        Assert.False(File.Exists(Manifest(Backups("B"), mirrorOnly)));
        Assert.Equal("Alpha", Assert.Single(result.IdentityConflictLabels));
    }

    [Fact]
    public async Task Previous_fork_choice_does_not_authorize_copy_during_an_identity_hold()
    {
        var a = Pc("A");
        var b = Pc("B");
        string common = await Backup(a, "Alpha");
        await a.SyncAsync(default);
        await b.SyncAsync(default);

        await Task.Delay(20);
        string fromA = await Backup(a, "Alpha");
        string fromB = await Backup(b, "Alpha");
        await a.SyncAsync(default);
        string revision = Assert.Single(b.SyncConflicts().Conflicts).ReviewRevision!;
        Assert.Equal(fromB, b.ResolveConflict("Alpha", GameSaveConflictChoices.KeepLocal, revision).PreferredId);

        string path = Manifest(MirrorData, common);
        string original = await File.ReadAllTextAsync(path);
        var document = JsonNode.Parse(original)!.AsObject();
        document["ImportedGameId"] = new string('d', 32);
        await File.WriteAllTextAsync(path, document.ToJsonString());

        var stopped = await b.SyncAsync(default);
        Assert.Equal((0, 0), (stopped.Pushed, stopped.Pulled));
        Assert.False(File.Exists(Manifest(MirrorData, fromB)));
        Assert.False(File.Exists(Manifest(Backups("B"), fromA)));
        Assert.Throws<GameSaveBackupService.StaleSaveConflictException>(
            () => b.ResolveConflict("Alpha", GameSaveConflictChoices.KeepBoth, revision));
        Assert.Single(b.SyncConflicts().Decisions); // historical, not permission for the identity hold
        Assert.Equal("Alpha", Assert.Single(stopped.IdentityConflictLabels));

        // A later explicit sync of genuinely identical completion records
        // does not require the user to repeat an unchanged ordinary choice.
        await File.WriteAllTextAsync(path, original);
        var resumed = await b.SyncAsync(default);
        Assert.Empty(resumed.IdentityConflictLabels);
        Assert.Equal((1, 1), (resumed.Pushed, resumed.Pulled));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
