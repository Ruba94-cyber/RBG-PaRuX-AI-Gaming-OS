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

    private sealed record Fixture(GameSaveBackupService Backup, ManualGameLibrary Library, string Game,
        string Folder, string Stage, GameSaveBackupDto Archive, string Fingerprint);

    private async Task<Fixture> Setup()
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
        File.WriteAllText(progress, "current bytes");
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
