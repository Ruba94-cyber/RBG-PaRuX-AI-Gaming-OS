using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Emulators;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Inert text fixtures with matching names. Never launches any process or uses real game images.</summary>
public sealed class EmulatorAlternateChoiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-alternate-emulator-" + Guid.NewGuid().ToString("N"));
    private string LibraryPath => Path.Combine(_root, "library.json");

    private string Fixture(string folder, string name)
    {
        string directory = Path.Combine(_root, folder);
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, name);
        File.WriteAllText(file, "inert test file, never executed");
        return file;
    }

    private ManualGameDto AddSwitchFixture(ManualGameLibrary library, string gameName = "Inert title") =>
        library.Add(new(gameName, Fixture("Primary", "eden.exe"), "--primary-fixture-only",
            "", ManualEntryKinds.Game, "Nintendo Switch", "eden", Fixture(gameName, "Dummy game.nro")));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Explicit_alternate_survives_restart_and_does_not_replace_primary_recipe()
    {
        var library = new ManualGameLibrary(LibraryPath);
        var primary = AddSwitchFixture(library);
        var second = library.Add(new("Second inert title", Fixture("Primary 2", "eden.exe"), "",
            "", ManualEntryKinds.Game, "Nintendo Switch", "eden", Fixture("Second", "Dummy other.nro")));
        Assert.Equal((true, (EmulatorAlternateChoice?)null), library.GetAlternateEmulator(primary.Id));
        Assert.DoesNotContain("AlternateEmulators", File.ReadAllText(LibraryPath));
        string alternatePath = Fixture("Alternate", "eden-cli.exe");
        Assert.True(library.SetAlternateEmulator(primary.Id, new(" EDEN-CLI ", alternatePath)));

        var restarted = new ManualGameLibrary(LibraryPath);
        Assert.Equal(new EmulatorAlternateChoice("eden-cli", alternatePath), restarted.GetAlternateEmulator(primary.Id).Choice);
        Assert.Null(restarted.GetAlternateEmulator(second.Id).Choice);
        ManualGameDto unchanged = Assert.Single(restarted.List(), game => game.Id == primary.Id);
        Assert.Equal(primary, unchanged);

        var plan = restarted.ResolveAlternateEmulatorLaunch(primary.Id);
        Assert.Null(plan.Error);
        var launch = Assert.IsType<ManualGameDto>(plan.Game);
        Assert.Equal(primary.Id, launch.Id);
        Assert.Equal(primary.GameFilePath, launch.GameFilePath);
        Assert.Equal("eden-cli", launch.EmulatorId);
        Assert.Equal(alternatePath, launch.ExecutablePath);
        Assert.Equal(Path.GetDirectoryName(alternatePath), launch.WorkingDirectory);
        Assert.Equal("--game " + EmulatorCommandBuilder.Quote(primary.GameFilePath), launch.Arguments);
        Assert.DoesNotContain("primary-fixture-only", launch.Arguments);
        Assert.Equal(primary, Assert.Single(restarted.List(), game => game.Id == primary.Id));
    }

    [Fact]
    public void Invalid_selection_cannot_replace_existing_alternate_and_does_not_fall_back_if_stale()
    {
        var library = new ManualGameLibrary(LibraryPath);
        var primary = AddSwitchFixture(library);
        string alternatePath = Fixture("Alternate", "eden-cli.exe");
        Assert.True(library.SetAlternateEmulator(primary.Id, new("eden-cli", alternatePath)));
        byte[] before = File.ReadAllBytes(LibraryPath);

        var invalid = new[]
        {
            new EmulatorAlternateChoice("eden-cli", Fixture("Wrong", "arbitrary.exe")),
            new EmulatorAlternateChoice("eden", primary.ExecutablePath),
            new EmulatorAlternateChoice("missing-emulator", alternatePath)
        };
        foreach (EmulatorAlternateChoice candidate in invalid)
            Assert.Throws<ArgumentException>(() => library.SetAlternateEmulator(primary.Id, candidate));
        Assert.Equal(before, File.ReadAllBytes(LibraryPath));

        File.Delete(alternatePath); // inert fixture only
        var restart = new ManualGameLibrary(LibraryPath);
        var stale = restart.ResolveAlternateEmulatorLaunch(primary.Id);
        Assert.Null(stale.Game);
        Assert.Contains("existing", stale.Error);
        Assert.Equal(primary, Assert.Single(restart.List()));
        Assert.Equal(alternatePath, restart.GetAlternateEmulator(primary.Id).Choice!.ExecutablePath);
    }

    [Fact]
    public void A_reviewed_alternate_cannot_launch_a_concurrently_replaced_selection()
    {
        var library = new ManualGameLibrary(LibraryPath);
        var primary = AddSwitchFixture(library);
        var old = new EmulatorAlternateChoice("eden-cli", Fixture("First alternate", "eden-cli.exe"));
        var replacement = new EmulatorAlternateChoice("eden-cli", Fixture("Second alternate", "eden-cli.exe"));
        Assert.True(library.SetAlternateEmulator(primary.Id, old));
        var reviewed = Assert.IsType<EmulatorAlternateChoice>(library.GetAlternateEmulator(primary.Id).Choice);
        Assert.Equal(old, reviewed);

        var parallel = new ManualGameLibrary(LibraryPath);
        Assert.True(parallel.SetAlternateEmulator(primary.Id, replacement));
        var refused = library.ResolveAlternateEmulatorLaunch(primary.Id, reviewed);
        Assert.Null(refused.Game);
        Assert.Contains("changed since review", refused.Error);
        var current = library.ResolveAlternateEmulatorLaunch(primary.Id, replacement);
        Assert.Equal(replacement.ExecutablePath, current.Game!.ExecutablePath);
        Assert.Equal(primary, Assert.Single(library.List()));
    }

    [Fact]
    public void A_shared_extension_does_not_make_two_different_platforms_compatible()
    {
        var library = new ManualGameLibrary(LibraryPath);
        string image = Fixture("Shared extension", "Inert image.iso");
        var primary = library.Add(new("Dummy", Fixture("Primary", "Dolphin.exe"), "", "",
            ManualEntryKinds.Game, "PlayStation 2", "dolphin", image)); // editable display label is not policy
        string alternate = Fixture("Unrelated", "pcsx2-qt.exe");

        Assert.True(ManualGameSessionService.IsSafeEmulatorGameFile("dolphin", image));
        Assert.True(ManualGameSessionService.IsSafeEmulatorGameFile("pcsx2", image));
        var error = Assert.Throws<ArgumentException>(() => library.SetAlternateEmulator(primary.Id, new("pcsx2", alternate)));
        Assert.Contains("same platform", error.Message);
        Assert.Null(library.GetAlternateEmulator(primary.Id).Choice);
    }

    [Fact]
    public void Plain_games_and_applications_do_not_acquire_an_alternate()
    {
        var library = new ManualGameLibrary(LibraryPath);
        var game = library.Add(new("Native game", Fixture("Native", "native.exe")));
        var application = library.Add(new("Companion app", Fixture("App", "app.exe"), Kind: ManualEntryKinds.Application));
        var alternate = new EmulatorAlternateChoice("eden-cli", Fixture("Alternate", "eden-cli.exe"));

        Assert.Throws<ArgumentException>(() => library.SetAlternateEmulator(game.Id, alternate));
        Assert.Throws<ArgumentException>(() => library.SetAlternateEmulator(application.Id, alternate));
        Assert.Null(library.GetAlternateEmulator(game.Id).Choice);
        Assert.Null(library.GetAlternateEmulator(application.Id).Choice);
    }

    [Fact]
    public void Keeping_default_edits_and_clearing_alternate_are_independent()
    {
        var library = new ManualGameLibrary(LibraryPath);
        var primary = AddSwitchFixture(library);
        string alternatePath = Fixture("Alternate", "eden-cli.exe");
        var choice = new EmulatorAlternateChoice("eden-cli", alternatePath);
        Assert.True(library.SetAlternateEmulator(primary.Id, choice));
        var edited = library.Update(primary.Id, new UpdateManualGameRequest("Edited default name", primary.ExecutablePath,
            primary.Arguments, primary.WorkingDirectory, primary.EmulatorId, primary.Platform));
        Assert.NotNull(edited);
        Assert.Equal(choice, library.GetAlternateEmulator(primary.Id).Choice);

        int checks = 0;
        Assert.Throws<InvalidOperationException>(() =>
            library.SetAlternateEmulator(primary.Id, null, () => ++checks >= 4));
        Assert.Equal(choice, library.GetAlternateEmulator(primary.Id).Choice); // transition before commit retained it
        Assert.True(library.SetAlternateEmulator(primary.Id, null));
        Assert.Null(library.ResolveAlternateEmulatorLaunch(primary.Id).Game);
        Assert.Contains("default was not launched", library.ResolveAlternateEmulatorLaunch(primary.Id).Error);
        Assert.Equal(edited, Assert.Single(library.List()));
        Assert.True(File.Exists(alternatePath));

        Assert.True(library.SetAlternateEmulator(primary.Id, choice));
        Assert.True(library.Remove(primary.Id));
        Assert.Equal((false, (EmulatorAlternateChoice?)null), library.GetAlternateEmulator(primary.Id));
        Assert.True(File.Exists(alternatePath));
        Assert.True(File.Exists(primary.ExecutablePath));
        Assert.True(File.Exists(primary.GameFilePath));
    }

    [Theory]
    [InlineData("desktop", HttpStatusCode.OK)]
    [InlineData("browser", HttpStatusCode.Forbidden)]
    [InlineData("paired", HttpStatusCode.Forbidden)]
    public async Task Alternate_metadata_route_only_returns_owner_selected_metadata(string principal, HttpStatusCode expected)
    {
        var library = new ManualGameLibrary(LibraryPath);
        var primary = AddSwitchFixture(library);
        string alternatePath = Fixture("Alternate", "eden-cli.exe");
        Assert.True(library.SetAlternateEmulator(primary.Id, new("eden-cli", alternatePath)));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton<LocalRuntimeService>(_ => throw new InvalidOperationException("not part of this fixture"));
        builder.Services.AddSingleton<ManualGameSessionService>(_ => throw new InvalidOperationException("no emulator launch permitted"));
        builder.Services.AddSingleton<GameTitleReadCache>(_ => throw new InvalidOperationException("not part of this fixture"));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = principal;
            await next(context);
        });
        app.MapEmulatorEndpoints();
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/api/v1/gaming/emulators/library/" + primary.Id + "/alternate");
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            JsonElement alternate = body.RootElement.GetProperty("alternate");
            Assert.Equal("eden-cli", alternate.GetProperty("emulatorId").GetString());
            Assert.Equal(alternatePath, alternate.GetProperty("executablePath").GetString());
        }
    }
}
