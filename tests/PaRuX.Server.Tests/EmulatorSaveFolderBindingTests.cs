using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Emulators;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EmulatorSaveFolderBindingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-save-binding-" + Guid.NewGuid().ToString("N"));
    private string LibraryFile => Path.Combine(_root, "library.json");
    private string BackupRoot => Path.Combine(_root, "archive-bank");
    private bool _gaming;

    private string DirectoryFixture(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private string FileFixture(string folder, string basename, string text)
    {
        string path = Path.Combine(DirectoryFixture(folder), basename);
        File.WriteAllText(path, text);
        return path;
    }

    private ManualGameDto AddImportedGame(ManualGameLibrary library, string name = "Fixture title") =>
        library.Add(new(name, FileFixture(name, "Dolphin.exe", "inert executable name fixture"), "",
            "", ManualEntryKinds.Game, "GameCube / Wii", "dolphin", FileFixture(name, "Dummy game.gcm", "not a game image")));

    private GameSaveBackupService Backup()
    {
        Directory.CreateDirectory(_root);
        return new GameSaveBackupService(BackupRoot, () => _gaming, () => CancellationToken.None);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Owner_selected_path_reopens_and_works_with_existing_backup_preview_and_confirmed_restore()
    {
        var library = new ManualGameLibrary(LibraryFile);
        var game = AddImportedGame(library);
        var other = AddImportedGame(library, "Other inert title");
        var backup = Backup();
        string folder = DirectoryFixture("Emulator saves; été");
        string path = FileFixture("Emulator saves; été", "progress.dat", "first inert save");
        Assert.Equal((true, (string?)null), library.GetEmulatorSaveFolder(game.Id));

        Assert.True(library.SetEmulatorSaveFolder(game.Id, folder + Path.DirectorySeparatorChar, backup));
        var restarted = new ManualGameLibrary(LibraryFile);
        Assert.Equal((true, (string?)folder), restarted.GetEmulatorSaveFolder(game.Id));
        Assert.Null(restarted.GetEmulatorSaveFolder(other.Id).Folder);
        Assert.False(Directory.Exists(BackupRoot)); // selection itself did not scan or copy contents

        string selected = restarted.GetEmulatorSaveFolder(game.Id).Folder!;
        var snapshot = await backup.CreateAsync(new GameSaveBackupRequest(selected, game.Name), CancellationToken.None);
        Assert.True((await backup.VerifyAsync(snapshot.Id, CancellationToken.None)).Valid);
        File.WriteAllText(path, "second inert save");
        var preview = await backup.PlanRestoreAsync(snapshot.Id, selected, CancellationToken.None);
        Assert.True(preview.Ok);
        Assert.Equal("overwrite", Assert.Single(preview.Items).Action);
        Assert.Equal("second inert save", File.ReadAllText(path)); // preview made no writes
        var restored = await backup.RestoreAsync(snapshot.Id, new GameSaveRestoreRequest(selected, Confirm: true), CancellationToken.None);
        Assert.True(restored.Success);
        Assert.Equal(1, restored.FilesWritten);
        Assert.Equal("first inert save", File.ReadAllText(path));
        Assert.NotNull(restored.PreRestoreBackupId);
        Assert.True((await backup.VerifyAsync(restored.PreRestoreBackupId, CancellationToken.None)).Valid);

        Assert.True(restarted.SetEmulatorSaveFolder(game.Id, null, backup));
        Assert.Null(new ManualGameLibrary(LibraryFile).GetEmulatorSaveFolder(game.Id).Folder);
        Assert.Equal("first inert save", File.ReadAllText(path));
        Assert.Contains(backup.List(), entry => entry.Id == snapshot.Id); // clearing only metadata never deletes data
    }

    [Fact]
    public void Native_entry_invalid_path_or_active_gaming_cannot_replace_the_selection()
    {
        var library = new ManualGameLibrary(LibraryFile);
        var game = AddImportedGame(library);
        var native = library.Add(new("Native game", FileFixture("Native", "native.exe", "inert executable name fixture")));
        var backup = Backup();
        string selected = DirectoryFixture("Selected");
        string replacement = DirectoryFixture("Replacement");
        Directory.CreateDirectory(BackupRoot);
        Assert.True(library.SetEmulatorSaveFolder(game.Id, selected, backup));
        Assert.False(library.SetEmulatorSaveFolder(native.Id, selected, backup));
        Assert.Throws<InvalidDataException>(() => library.SetEmulatorSaveFolder(game.Id, "unqualified", backup));
        Assert.Throws<InvalidDataException>(() => library.SetEmulatorSaveFolder(game.Id, BackupRoot, backup));

        _gaming = true;
        Assert.Throws<InvalidOperationException>(() => library.SetEmulatorSaveFolder(game.Id, replacement, backup));
        Assert.Throws<InvalidOperationException>(() => library.SetEmulatorSaveFolder(game.Id, null, backup));
        _gaming = false;
        int checks = 0;
        var transition = new GameSaveBackupService(BackupRoot, () => ++checks >= 4, () => CancellationToken.None);
        Assert.Throws<InvalidOperationException>(() => library.SetEmulatorSaveFolder(game.Id, replacement, transition));

        Assert.Equal(selected, new ManualGameLibrary(LibraryFile).GetEmulatorSaveFolder(game.Id).Folder);
        Assert.Equal((false, (string?)null), library.GetEmulatorSaveFolder(native.Id));
        Assert.Empty(Directory.EnumerateFiles(BackupRoot));
        Assert.True(library.Remove(game.Id));
        Assert.Equal((false, (string?)null), library.GetEmulatorSaveFolder(game.Id));
        Assert.True(Directory.Exists(selected));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFixturePipe(
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, uint mode);

    [Theory]
    [InlineData("desktop", HttpStatusCode.OK, HttpStatusCode.NoContent)]
    [InlineData("paired", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData("browser", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    public async Task Save_folder_route_is_owner_only_and_put_requires_explicit_confirmation(
        string principal, HttpStatusCode readStatus, HttpStatusCode writeStatus)
    {
        var library = new ManualGameLibrary(LibraryFile);
        var game = AddImportedGame(library);
        var backup = Backup();
        string folder = DirectoryFixture("Owner-picked save folder");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton(backup);
        builder.Services.AddSingleton(new PaRuX.Server.Orchestration.Gaming.Playnite.PlayniteSessionService(null!, null!, null!, null!, null!));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = principal;
            await next(context);
        });
        GameSaveBackupEndpoints.MapEmulatorSaveFolders(app);
        await app.StartAsync();

        using var client = app.GetTestClient();
        string route = "/api/v1/gaming/emulators/library/" + game.Id + "/save-folder";
        using var initial = await client.GetAsync(route);
        Assert.Equal(readStatus, initial.StatusCode);

        using var noConsent = await client.PutAsJsonAsync(route, new SetEmulatorSaveFolderRequest(folder));
        Assert.Equal(principal == "desktop" ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden, noConsent.StatusCode);
        Assert.Null(library.GetEmulatorSaveFolder(game.Id).Folder);

        using var set = await client.PutAsJsonAsync(route, new SetEmulatorSaveFolderRequest(folder, Confirm: true));
        Assert.Equal(writeStatus, set.StatusCode);
        if (principal == "desktop")
        {
            using var saved = await client.GetAsync(route);
            using JsonDocument body = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
            Assert.Equal(folder, body.RootElement.GetProperty("folder").GetString());
        }
        else Assert.Null(library.GetEmulatorSaveFolder(game.Id).Folder);

        using var clear = await client.DeleteAsync(route);
        Assert.Equal(writeStatus, clear.StatusCode);
        Assert.Null(library.GetEmulatorSaveFolder(game.Id).Folder);
        Assert.True(Directory.Exists(folder));
        Assert.False(Directory.Exists(BackupRoot));
    }
    [Theory]
    [InlineData("desktop")]
    [InlineData("browser")]
    [InlineData("paired")]
    public async Task Backup_requires_owner_and_current_exact_folder_then_creates_a_digest_verified_local_archive(string principal)
    {
        var library = new ManualGameLibrary(LibraryFile);
        var game = AddImportedGame(library);
        var other = AddImportedGame(library, "Other inert title");
        var backup = Backup();
        string previous = DirectoryFixture("Old saves");
        string path = FileFixture("New saves été", "progress.dat", "inert save");
        string folder = Path.GetDirectoryName(path)!;
        Assert.True(library.SetEmulatorSaveFolder(game.Id, previous, backup));
        Assert.True(library.SetEmulatorSaveFolder(game.Id, folder, backup));

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton(backup);
        // Only the thread-safe GameRunning snapshot is used here. No polling, native provider or launch.
        builder.Services.AddSingleton(new PaRuX.Server.Orchestration.Gaming.Playnite.PlayniteSessionService(null!, null!, null!, null!, null!));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = principal;
            await next(context);
        });
        GameSaveBackupEndpoints.MapEmulatorSaveFolders(app);
        await app.StartAsync();

        using var client = app.GetTestClient();
        string For(string id) => "/api/v1/gaming/emulators/library/" + id + "/save-folder/backup";
        string route = For(game.Id);
        if (principal != "desktop")
        {
            using var refused = await client.PostAsJsonAsync(route, new BackupEmulatorSaveFolderRequest(folder, true));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            using var refusedList = await client.GetAsync(route + "s");
            Assert.Equal(HttpStatusCode.Forbidden, refusedList.StatusCode);
            using var refusedPreview = await client.PostAsJsonAsync(route + "s/" + new string('a', 32) + "/restore-plan",
                new PreviewEmulatorSaveRestoreDto(folder, new string('a', 64)));
            Assert.Equal(HttpStatusCode.Forbidden, refusedPreview.StatusCode);
            Assert.False(Directory.Exists(BackupRoot));
            return;
        }

        using var noConsent = await client.PostAsJsonAsync(route, new BackupEmulatorSaveFolderRequest(folder));
        Assert.Equal(HttpStatusCode.BadRequest, noConsent.StatusCode);
        using var stale = await client.PostAsJsonAsync(route, new BackupEmulatorSaveFolderRequest(previous, true));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var noSelection = await client.PostAsJsonAsync(For(other.Id), new BackupEmulatorSaveFolderRequest(folder, true));
        Assert.Equal(HttpStatusCode.Conflict, noSelection.StatusCode);
        using var unknown = await client.PostAsJsonAsync(For("unknown"), new BackupEmulatorSaveFolderRequest(folder, true));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        _gaming = true;
        using var gaming = await client.PostAsJsonAsync(route, new BackupEmulatorSaveFolderRequest(folder, true));
        Assert.Equal(HttpStatusCode.Conflict, gaming.StatusCode);
        Assert.False(Directory.Exists(BackupRoot));

        _gaming = false;
        using var ok = await client.PostAsJsonAsync(route, new BackupEmulatorSaveFolderRequest(folder, true));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var archive = Assert.IsType<GameSaveBackupDto>(await ok.Content.ReadFromJsonAsync<GameSaveBackupDto>());
        Assert.Equal(game.Name, archive.Label);
        Assert.Equal(1, archive.Files);
        Assert.Equal(64, archive.ArchiveSha256.Length);
        Assert.True((await backup.VerifyAsync(archive.Id, CancellationToken.None)).Valid);
        Assert.Equal("inert save", File.ReadAllText(path));
        Assert.Equal(archive.Id, Assert.Single(backup.List()).Id);
        using var scoped = await client.GetAsync(route + "s");
        Assert.Equal(HttpStatusCode.OK, scoped.StatusCode);
        using JsonDocument page = JsonDocument.Parse(await scoped.Content.ReadAsStringAsync());
        Assert.Equal(archive.Id, Assert.Single(page.RootElement.GetProperty("backups").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, page.RootElement.GetProperty("nextAfter").ValueKind);
        Assert.Equal(0, page.RootElement.GetProperty("excludedCount").GetInt32());
        using var invalidCursor = await client.GetAsync(route + "s?after=invalid");
        Assert.Equal(HttpStatusCode.BadRequest, invalidCursor.StatusCode);

        File.WriteAllText(path, "changed inert destination bytes");
        string PlanFor(string gameId, string archiveId) => For(gameId) + "s/" + archiveId + "/restore-plan";
        var exact = new PreviewEmulatorSaveRestoreDto(folder, archive.ArchiveSha256);
        using var proposal = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact);
        Assert.Equal(HttpStatusCode.OK, proposal.StatusCode);
        var plan = Assert.IsType<GameSaveRestorePlanDto>(await proposal.Content.ReadFromJsonAsync<GameSaveRestorePlanDto>());
        Assert.True(plan.Ok);
        Assert.Equal("overwrite", Assert.Single(plan.Items).Action);
        Assert.Equal(64, plan.ReviewedFingerprint?.Length);
        File.WriteAllText(path, "changed inert destination bytez"); // exact same byte length
        using var observedAgain = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact);
        Assert.Equal(HttpStatusCode.OK, observedAgain.StatusCode);
        var changedPlan = Assert.IsType<GameSaveRestorePlanDto>(await observedAgain.Content.ReadFromJsonAsync<GameSaveRestorePlanDto>());
        Assert.Equal(plan.Items, changedPlan.Items);
        Assert.Equal(64, changedPlan.ReviewedFingerprint?.Length);
        Assert.NotEqual(plan.ReviewedFingerprint, changedPlan.ReviewedFingerprint);
        string receiptPath = Path.Combine(BackupRoot, "save-" + archive.Id + ".json");
        byte[] acceptedReceipt = File.ReadAllBytes(receiptPath);
        using (var extended = File.OpenWrite(receiptPath)) extended.SetLength(256 * 1024 + 1);
        using var oversizedReceipt = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact);
        Assert.Equal(HttpStatusCode.NotFound, oversizedReceipt.StatusCode);
        File.WriteAllBytes(receiptPath, acceptedReceipt);
        using (var large = File.OpenWrite(path)) large.SetLength(GameSaveBackupService.ScopedReviewBytes + 1);
        using var bounded = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact);
        Assert.Equal(HttpStatusCode.Conflict, bounded.StatusCode);
        using JsonDocument blockedBody = JsonDocument.Parse(await bounded.Content.ReadAsStringAsync());
        Assert.False(blockedBody.RootElement.TryGetProperty("reviewedFingerprint", out _));
        if (OperatingSystem.IsLinux())
        {
            File.Delete(path);
            Assert.Equal(0, MakeFixturePipe(path, 0x180)); // 0600, inert disposable pipe
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var special = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact, deadline.Token);
            Assert.Equal(HttpStatusCode.Conflict, special.StatusCode);
            Assert.DoesNotContain("reviewedFingerprint", await special.Content.ReadAsStringAsync(deadline.Token), StringComparison.Ordinal);
            File.Delete(path);
        }
        File.WriteAllText(path, "changed inert destination bytes");
        var legacyPlan = await backup.PlanRestoreAsync(archive.Id, folder, default);
        Assert.True(legacyPlan.Ok);
        Assert.True(GameSaveBackupService.IsRestoreReviewFingerprint(legacyPlan.ReviewedFingerprint));
        Assert.NotEqual(plan.ReviewedFingerprint, legacyPlan.ReviewedFingerprint);
        using var staleDestination = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact with { Folder = previous });
        Assert.Equal(HttpStatusCode.Conflict, staleDestination.StatusCode);
        string staleSha = (archive.ArchiveSha256[0] == 'a' ? "b" : "a") + archive.ArchiveSha256[1..];
        using var staleChecksum = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact with { ArchiveSha256 = staleSha });
        Assert.Equal(HttpStatusCode.Conflict, staleChecksum.StatusCode);
        using var invalidSha = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact with { ArchiveSha256 = "bad" });
        Assert.Equal(HttpStatusCode.BadRequest, invalidSha.StatusCode);
        Assert.True(library.SetEmulatorSaveFolder(other.Id, folder, backup));
        using var foreignPlan = await client.PostAsJsonAsync(PlanFor(other.Id, archive.Id), exact);
        Assert.Equal(HttpStatusCode.NotFound, foreignPlan.StatusCode);
        _gaming = true;
        using var active = await client.PostAsJsonAsync(PlanFor(game.Id, archive.Id), exact);
        Assert.Equal(HttpStatusCode.Conflict, active.StatusCode);
        _gaming = false;
        Assert.Equal("changed inert destination bytes", File.ReadAllText(path));
        Assert.Equal(archive.Id, Assert.Single(backup.List()).Id);
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(folder)));

        Assert.True(library.SetEmulatorSaveFolder(game.Id, null, backup));
        using var cleared = await client.PostAsJsonAsync(route, new BackupEmulatorSaveFolderRequest(folder, true));
        Assert.Equal(HttpStatusCode.Conflict, cleared.StatusCode);
        Assert.Equal(archive.Id, Assert.Single(backup.List()).Id);
    }

    [Fact]
    public async Task A_game_start_during_backup_discards_partial_output()
    {
        string file = FileFixture("Saves", "progress.dat", "inert save to preserve");
        int checks = 0;
        var backup = Backup();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup.CreateReviewedEmulatorBackupAsync(
            new string('a', 32), Path.GetDirectoryName(file)!, "Inert fixture", () => ++checks >= 4, CancellationToken.None));
        Assert.Equal("inert save to preserve", File.ReadAllText(file));
        Assert.Empty(backup.List());
        Assert.DoesNotContain(Directory.GetFiles(BackupRoot), p => Path.GetExtension(p) is ".zip" or ".json" or ".partial");
    }

    [Fact]
    public async Task Scoped_list_never_infers_from_labels_and_verifies_the_bound_manifest_snapshot()
    {
        var library = new ManualGameLibrary(LibraryFile);
        var game = AddImportedGame(library);
        var other = AddImportedGame(library, "Other inert title");
        string folder = Path.GetDirectoryName(FileFixture("Saves", "progress.dat", "inert save"))!;
        var backup = Backup();
        var legacy = await backup.CreateAsync(new GameSaveBackupRequest(folder, game.Name), default);
        var first = await backup.CreateReviewedEmulatorBackupAsync(game.Id, folder, game.Name, () => false, default);
        var second = await backup.CreateReviewedEmulatorBackupAsync(game.Id, folder, game.Name, () => false, default);
        var third = await backup.CreateReviewedEmulatorBackupAsync(game.Id, folder, game.Name, () => false, default);
        var foreign = await backup.CreateReviewedEmulatorBackupAsync(other.Id, folder, game.Name, () => false, default);
        Assert.True((await backup.VerifyAsync(legacy.Id, default)).Valid);

        var pageOne = await backup.ListVerifiedEmulatorBackupsAsync(game.Id, null, () => false, default);
        Assert.Equal(2, pageOne.Backups.Count);
        Assert.NotNull(pageOne.NextAfter);
        var pageTwo = await backup.ListVerifiedEmulatorBackupsAsync(game.Id, pageOne.NextAfter, () => false, default);
        Assert.Null(pageTwo.NextAfter);
        Assert.Equal(new[] { first.Id, second.Id, third.Id }.Order(StringComparer.Ordinal),
            pageOne.Backups.Concat(pageTwo.Backups).Select(x => x.Id));
        Assert.Equal(foreign.Id, Assert.Single((await backup.ListVerifiedEmulatorBackupsAsync(other.Id, null, () => false, default)).Backups).Id);
        Assert.Equal(5, backup.List().Count);

        var target = DirectoryFixture("Different saves");
        var preview = await backup.PlanRestoreAsync(first.Id, target, default);
        Assert.True(preview.Ok);
        Assert.Equal("progress.dat", Assert.Single(preview.Items).Name);

        // A stale local receipt with another game's recorded ID is not a
        // match, even though its archive and per-file hashes are unchanged.
        string receipt = Path.Combine(BackupRoot, "save-" + first.Id + ".json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(receipt))!;
        manifest["ImportedGameId"] = other.Id;
        File.WriteAllText(receipt, manifest.ToJsonString());
        Assert.False((await backup.VerifyAsync(first.Id, default)).Valid);
        var afterMismatch = await backup.ListVerifiedEmulatorBackupsAsync(other.Id, null, () => false, default);
        Assert.Equal(1, afterMismatch.ExcludedCount);
        Assert.Equal(foreign.Id, Assert.Single(afterMismatch.Backups).Id);
    }

}
