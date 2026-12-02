using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EmulatorAlternateUiPolicyTests
{
    [Fact]
    public void Only_registered_same_platform_standalone_options_for_the_actual_game_format_are_shown()
    {
        var game = new ManualGameDto("game", "Inert fixture", "primary.exe",
            EmulatorId: "Primary", GameFilePath: "fixture.NSP");
        var catalog = new EmulatorListDto(
            [Entry("primary", "Switch", ".nsp"), Entry("other", "Switch", ".nsp"),
             Entry("other-platform", "Wii", ".nsp"), Entry("wrong-format", "Switch", ".iso"),
             Entry("external-core", "Switch", ".nsp", requiresCore: true)],
            [new("primary", "PRIMARY.EXE"), new("primary", "second-install.exe"), new("other", "other.exe"),
             new("other", "Other.EXE"), new("other", " "), new("other-platform", "cross.exe"),
             new("wrong-format", "wrong.exe"), new("external-core", "external.exe"), new("unregistered", "unknown.exe")]);

        Assert.Equal(new[] { new EmulatorAlternateChoiceDto("primary", "second-install.exe"),
            new EmulatorAlternateChoiceDto("other", "other.exe") }, EmulatorAlternateUiPolicy.DetectedCandidates(game, catalog));
        Assert.Empty(EmulatorAlternateUiPolicy.DetectedCandidates(game with { GameFilePath = "fixture" }, catalog));
        Assert.Empty(EmulatorAlternateUiPolicy.DetectedCandidates(game with { EmulatorId = "" }, catalog));
    }

    [Fact]
    public void Exactly_reviewed_provider_executable_and_display_survive_web_json_contract()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var saved = JsonSerializer.Deserialize<EmulatorAlternateSelectionDto>(
            """{"alternate":{"emulatorId":"other","executablePath":"C:/Games/other.exe"}}""", options);
        Assert.NotNull(saved?.Alternate);
        using var sent = JsonDocument.Parse(JsonSerializer.Serialize(
            new EmulatorAlternateLaunchDto(saved.Alternate.EmulatorId, saved.Alternate.ExecutablePath, "tv"), options));
        Assert.Equal("other", sent.RootElement.GetProperty("emulatorId").GetString());
        Assert.Equal("C:/Games/other.exe", sent.RootElement.GetProperty("executablePath").GetString());
        Assert.Equal("tv", sent.RootElement.GetProperty("displayId").GetString());
    }

    private static EmulatorDescriptorDto Entry(string id, string platform, string extension, bool requiresCore = false) =>
        new(id, id, platform, [extension], requiresCore, "unverified", FullscreenSupported: false);
}
