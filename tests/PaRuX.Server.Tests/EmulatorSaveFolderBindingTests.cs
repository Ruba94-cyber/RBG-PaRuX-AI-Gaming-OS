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
}
