using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManualGameHdrPreferenceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-hdr-preference-");
    private string Profiles => Path.Combine(_root.FullName, "launch-profiles.json");
    private string Library => Path.Combine(_root.FullName, "manual-games.json");

    [Fact]
    public async Task Exact_same_label_card_persists_hdr_without_overwriting_a_concurrent_other_field()
    {
        var library = new ManualGameLibrary(Library);
        var first = Add(library, "first.exe");
        var second = Add(library, "second.exe");
        var store = new GameLaunchProfileStore(Profiles);
        Assert.Null(store.Save(first.Id, new() { LaunchArgs = ["--ordinary"], Streaming = new() { Enabled = true } }));
        await using var app = await Host(library, store);
        using var client = app.GetTestClient();
        using var read = await client.GetAsync(Route(first.Id));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.True(read.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(first.ExecutablePath, await read.Content.ReadAsStringAsync());
        var review = (await read.Content.ReadFromJsonAsync<ManualGameHdrPreferenceDto>())!;
        Assert.Equal(first.Id, review.GameId);
        Assert.Equal("system", review.HdrMode);
        Assert.True(ManualGameHdrPreferencePolicy.ValidRevision(review.Revision));

        var otherSettings = store.Get(first.Id)!;
        otherSettings.LaunchArgs.Add("--after-read");
        otherSettings.Streaming.BitrateKbps = 4000;
        Assert.Null(store.Save(first.Id, otherSettings));
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PatchAsJsonAsync(Route(second.Id), Change(review, "require"))).StatusCode);
        using var saved = await client.PatchAsJsonAsync(Route(first.Id), Change(review, "require"));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(review with { HdrMode = "require" },
            await saved.Content.ReadFromJsonAsync<ManualGameHdrPreferenceDto>());

        var reopened = new GameLaunchProfileStore(Profiles).Get(first.Id)!;
        Assert.Equal("require", reopened.HdrMode);
        Assert.Equal(new[] { "--ordinary", "--after-read" }, reopened.LaunchArgs);
        Assert.True(reopened.Streaming.Enabled);
        Assert.Equal(4000, reopened.Streaming.BitrateKbps);
        Assert.Null(store.Get(second.Id));

        // The same model used by ManualGameSessionService before starting a process.
        var display = new GamingDisplayModeDto("screen", true, 0, 0, 1920, 1080, 60)
            { ColorMode = "off", HdrSupported = true, HdrEnabled = false };
        Assert.False(GameHdrReadinessPolicy.Check(reopened.HdrMode, "screen",
            new GamingDisplaySnapshotDto(true, "fixture", [display])).MayLaunch);
    }

    [Fact]
    public async Task Stale_mode_same_id_replacement_and_corrupt_profile_leave_the_saved_bytes_alone()
    {
        var library = new ManualGameLibrary(Library);
        var game = Add(library, "first.exe");
        var store = new GameLaunchProfileStore(Profiles);
        await using var app = await Host(library, store);
        using var client = app.GetTestClient();
        var initial = (await client.GetFromJsonAsync<ManualGameHdrPreferenceDto>(Route(game.Id)))!;
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync(Route(game.Id), Change(initial, "prefer"))).StatusCode);
        string bytes = File.ReadAllText(Profiles);

        Assert.Equal(HttpStatusCode.Conflict, (await client.PatchAsJsonAsync(Route(game.Id), Change(initial, "require"))).StatusCode);
        var latest = (await client.GetFromJsonAsync<ManualGameHdrPreferenceDto>(Route(game.Id)))!;
        var replacement = library.Update(game.Id, new UpdateManualGameRequest(game.Name, InertExecutable("replacement.exe")));
        Assert.Equal(game.Id, replacement!.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PatchAsJsonAsync(Route(game.Id), Change(latest, "require"))).StatusCode);
        Assert.Equal(bytes, File.ReadAllText(Profiles));

        var candidate = (await client.GetFromJsonAsync<ManualGameHdrPreferenceDto>(Route(game.Id)))!;
        const string corrupt = "an interrupted fixture profile";
        File.WriteAllText(Profiles, corrupt);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(Route(game.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PatchAsJsonAsync(Route(game.Id), Change(candidate, "require"))).StatusCode);
        Assert.Equal(corrupt, File.ReadAllText(Profiles));
    }

    [Theory]
    [InlineData("browser")]
    [InlineData("paired")]
    public async Task Non_desktop_roles_cannot_read_or_patch_hdr_preference(string role)
    {
        var library = new ManualGameLibrary(Library);
        var game = Add(library, "game.exe");
        await using var app = await Host(library, new GameLaunchProfileStore(Profiles), role);
        using var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Route(game.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync(Route(game.Id),
            new SetManualGameHdrPreferenceRequest(new string('a', 64), "system", "require"))).StatusCode);
        Assert.False(File.Exists(Profiles));
    }

    [Fact]
    public async Task Applications_and_emulator_entries_are_not_supported()
    {
        var library = new ManualGameLibrary(Library);
        var utility = library.Add(new("Utility", InertExecutable("utility.exe"), Kind: ManualEntryKinds.Application));
        var emulator = library.Add(new("Fixture emulator", InertExecutable("emulator.exe"), EmulatorId: "mgba"));
        await using var app = await Host(library, new GameLaunchProfileStore(Profiles));
        using var client = app.GetTestClient();
        foreach (var id in new[] { utility.Id, emulator.Id, "unlisted" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Route(id))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PatchAsJsonAsync(Route(id),
                new SetManualGameHdrPreferenceRequest(new string('a', 64), "system", "require"))).StatusCode);
        }
        Assert.False(File.Exists(Profiles));
    }

    private static SetManualGameHdrPreferenceRequest Change(ManualGameHdrPreferenceDto review, string mode) =>
        new(review.Revision, review.HdrMode, mode);

    private static string Route(string id) => "/api/v1/gaming/library/" + id + "/hdr-preference";

    private ManualGameDto Add(ManualGameLibrary library, string name) =>
        library.Add(new AddManualGameRequest("Duplicate display title", InertExecutable(name)));

    private string InertExecutable(string name)
    {
        string file = Path.Combine(_root.FullName, name);
        File.WriteAllText(file, "inert data, never executed");
        return file;
    }

    private static async Task<WebApplication> Host(ManualGameLibrary library, GameLaunchProfileStore store, string role = "desktop")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton(store);
        // The same map also registers the per-game controller response routes.
        builder.Services.AddSingleton(new GameControllerProfileStore(
            Path.Combine(Path.GetTempPath(), "parux-hdr-unused-" + Guid.NewGuid().ToString("N") + ".json")));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = role;
            await next(context);
        });
        GameLaunchProfileEndpoints.MapGameLaunchProfileEndpoints(app);
        await app.StartAsync();
        return app;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
