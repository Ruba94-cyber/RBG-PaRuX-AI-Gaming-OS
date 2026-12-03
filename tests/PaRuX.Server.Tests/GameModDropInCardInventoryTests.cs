using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameModDropInCardInventoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-game-card-mods-").FullName;
    private string Receipts => Path.Combine(_root, "receipts");
    private string LibraryPath => Path.Combine(_root, "library.json");
    private ManualGameLibrary Library => new(LibraryPath);

    [Fact]
    public void Same_label_games_are_resolved_by_exact_library_id_and_saved_executable()
    {
        var first = AddGame("first", "Same name");
        var second = AddGame("second", "Same name");
        string firstId = WriteReceipt(first, withBackup: true);
        string secondId = WriteReceipt(second);
        var service = NewService();
        string[] originalFiles = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

        var firstResult = service.ObserveGameCard(first.Id, Library, default)!;
        Assert.Equal("available", firstResult.State);
        var firstItem = Assert.Single(firstResult.Items);
        Assert.Equal(firstId, firstItem.ReceiptId);
        Assert.Equal("backup-only", firstItem.State);
        Assert.Equal("staged", firstItem.ArchiveState);
        var secondResult = service.ObserveGameCard(second.Id, Library, default)!;
        Assert.Equal("available", secondResult.State);
        var secondItem = Assert.Single(secondResult.Items);
        Assert.Equal(secondId, secondItem.ReceiptId);
        Assert.Equal("installed", secondItem.State);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(firstResult));
        Assert.Equal(new[] { "Items", "State" }, json.RootElement.EnumerateObject()
            .Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "ArchiveState", "CreatedUtc", "ReceiptId", "State" },
            json.RootElement.GetProperty("Items")[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Null(service.ObserveGameCard(first.Name, Library, default));
        Assert.Equal(originalFiles, Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Verified_empty_is_distinct_from_corrupt_unbound_and_capped_inventory()
    {
        var game = AddGame("first", "A game");
        var service = NewService();
        Assert.Equal("verified-empty", service.ObserveGameCard(game.Id, Library, default)!.State);
        Assert.False(Directory.Exists(Receipts)); // A read does not stage receipt directories.
        File.WriteAllText(Receipts, "ordinary unavailable inventory");
        AssertUnknown(service, game);
        File.Delete(Receipts);

        Directory.CreateDirectory(Receipts);
        string corrupt = ReceiptPath(Guid.NewGuid().ToString("N"));
        File.WriteAllText(corrupt, "incomplete ordinary receipt");
        AssertUnknown(service, game);
        File.Delete(corrupt);

        string incompleteName = Path.Combine(Receipts, "parux-mod-unfinished.json");
        File.WriteAllText(incompleteName, "receipt name not finalized");
        AssertUnknown(service, game);
        File.Delete(incompleteName);

        string unboundId = WriteReceipt(game, withoutExecutable: true);
        AssertUnknown(service, game);
        File.Delete(ReceiptPath(unboundId));

        for (int i = 0; i < 801; i++)
            File.WriteAllText(Path.Combine(Receipts, "unrelated-" + i + ".note"), "fixture");
        AssertUnknown(service, game);
    }

    [Fact]
    public void Shares_of_the_exact_same_executable_and_unavailable_executables_are_not_guessed()
    {
        var game = AddGame("first", "A game");
        WriteReceipt(game);
        var alias = Library.Add(new AddManualGameRequest("Other option", game.ExecutablePath, Arguments: "--other"));
        var service = NewService();

        AssertUnknown(service, game);
        AssertUnknown(service, alias);
        Assert.True(Library.Remove(alias.Id));
        File.Delete(game.ExecutablePath);
        AssertUnknown(service, game);
    }

    [Fact]
    public void Gaming_discards_a_scan_and_a_cancelled_request_does_not_publish()
    {
        var game = AddGame("first", "A game");
        WriteReceipt(game);
        int checks = 0;
        var service = NewService(() => Interlocked.Increment(ref checks) >= 4);
        var observed = service.ObserveGameCard(game.Id, Library, default)!;
        Assert.Equal("gaming", observed.State);
        Assert.Empty(observed.Items);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => service.ObserveGameCard(game.Id, Library, cancelled.Token));
    }

    [Fact]
    public async Task Actual_route_denies_non_owner_and_supports_an_exact_opaque_stored_id()
    {
        var game = AddGame("first", "A game");
        const string legacy = "legacy-local-id";
        File.WriteAllText(LibraryPath, JsonSerializer.Serialize(new { Version = 1, Games = new[] { game with { Id = legacy } } }));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Library);
        builder.Services.AddSingleton(NewService());
        builder.Services.AddSingleton<GameAssetModService>(_ => throw new InvalidOperationException("Not a card service."));
        builder.Services.AddSingleton<LocalRuntimeService>(_ => throw new InvalidOperationException("Not a card service."));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            if (context.Request.Headers["X-Fixture-Owner"] == "yes") context.Items["PaRuXOwner"] = "desktop";
            await next(context);
        });
        GameAssetModEndpoints.MapGameAssetModEndpoints(app); // Exercise the actual registration; unrelated handlers stay unused.
        await app.StartAsync();
        using var client = app.GetTestClient();
        const string route = "/api/v1/gaming/library/" + legacy + "/mods/drop-in";
        using var denied = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        client.DefaultRequestHeaders.Add("X-Fixture-Owner", "yes");
        using var owner = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
        Assert.True(owner.Headers.CacheControl?.NoStore == true);
        Assert.Equal("verified-empty", (await owner.Content.ReadFromJsonAsync<GameModDropInCardInventoryDto>())!.State);
        using var missing = await client.GetAsync("/api/v1/gaming/library/unknown-id/mods/drop-in");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private void AssertUnknown(GameModDropInService service, ManualGameDto game)
    {
        var result = service.ObserveGameCard(game.Id, Library, default)!;
        Assert.Equal("unknown", result.State);
        Assert.Empty(result.Items);
    }

    private ManualGameDto AddGame(string folder, string name)
    {
        string gameFolder = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
        string executable = Path.Combine(gameFolder, "FixtureGame.exe");
        File.WriteAllText(executable, "owned inert bytes; never executed");
        return Library.Add(new AddManualGameRequest(name, executable));
    }

    private GameModDropInService NewService(Func<bool>? gaming = null) =>
        new(gaming ?? (() => false), Path.Combine(_root, "exports"), Receipts,
            _ => throw new InvalidOperationException("The inventory must not inspect live processes."));

    private string ReceiptPath(string id) => Path.Combine(Receipts, "parux-mod-" + id + ".json");

    private string WriteReceipt(ManualGameDto game, bool withBackup = false, bool withoutExecutable = false)
    {
        Directory.CreateDirectory(Receipts);
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(game.ExecutablePath)!, "mods")).FullName;
        string id = Guid.NewGuid().ToString("N");
        string installed = Path.Combine(folder, "parux-mod-" + id + ".zip");
        string target = withBackup ? Path.Combine(Receipts, "parux-mod-" + id + ".inactive-backup") : installed;
        using (var zip = ZipFile.Open(target, ZipArchiveMode.Create))
        using (var note = new StreamWriter(zip.CreateEntry("fixture.txt").Open()))
            note.Write("inert fixture bytes");
        string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))).ToLowerInvariant();
        File.WriteAllText(ReceiptPath(id), JsonSerializer.Serialize(new
        {
            Id = id, GameName = game.Name, ModFolder = folder, InstalledFile = installed,
            BundleSha256 = sha, InstalledSha256 = sha, CreatedUtc = DateTime.UnixEpoch,
            GameExecutablePath = withoutExecutable ? null : game.ExecutablePath
        }));
        return id;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
