using PaRuX.Server.Orchestration.Gaming.Emulators;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Eden 2 builds ship as lichii.exe and use .nup packages (the owner's Mario Kart World setup).</summary>
public sealed class EmulatorEden2Tests
{
    [Fact]
    public void Eden_accepts_the_lichii_executable_and_nup_packages_with_the_same_command_line()
    {
        EmulatorDefinition eden = EmulatorRegistry.Find("eden")!;
        Assert.Contains("lichii.exe", eden.ExecutableNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(".nup", eden.GameExtensions, StringComparer.OrdinalIgnoreCase);
        string fixtureRom = Path.Combine(Path.GetTempPath(), "Synthetic game library", "fixture game.nup");
        Assert.True(EmulatorRegistry.IsGameFile(eden, fixtureRom));

        EmulatorLaunchPlan plan = EmulatorCommandBuilder.Build(eden, fixtureRom, fullscreen: true,
            extraArguments: null, corePath: null, launchMode: null, inputProfile: null, pcsx2BigPicture: false);
        Assert.Null(plan.Error);
        int gameArgument = plan.ArgumentList.ToList().IndexOf("-g");
        Assert.InRange(gameArgument, 0, plan.ArgumentList.Count - 2);
        Assert.Equal(fixtureRom, plan.ArgumentList[gameArgument + 1]);
    }

    [Fact]
    public void Eden_still_refuses_a_relative_game_path()
    {
        EmulatorDefinition eden = EmulatorRegistry.Find("eden")!;
        var plan = EmulatorCommandBuilder.Build(eden, Path.Combine("fixtures", "fixture game.nup"), fullscreen: true,
            extraArguments: null, corePath: null, launchMode: null, inputProfile: null, pcsx2BigPicture: false);
        Assert.Equal("The game path must be an absolute local path.", plan.Error);
        Assert.Empty(plan.ArgumentList);
    }

    [Fact]
    public void Every_registered_recipe_still_passes_the_static_checks()
    {
        string[] problems = EmulatorRegistry.Builtin.SelectMany(EmulatorRecipeValidator.Problems).ToArray();
        Assert.True(problems.Length == 0, string.Join("\n", problems));
    }
}
