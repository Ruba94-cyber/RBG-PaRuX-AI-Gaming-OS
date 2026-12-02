using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Emulators;

/// <summary>One local, explicitly selected alternate for an imported emulator game.
/// The game file and launch arguments are never accepted from this request.</summary>
public sealed record EmulatorAlternateChoice(string EmulatorId, string ExecutablePath);

internal static class EmulatorAlternateAdmission
{
    internal static (EmulatorAlternateChoice? Choice, ManualGameDto? Launch, string? Error) Resolve(
        ManualGameDto game, EmulatorAlternateChoice choice)
    {
        if (!string.Equals(game.Kind, ManualEntryKinds.Game, StringComparison.OrdinalIgnoreCase) ||
            EmulatorRegistry.Find(game.EmulatorId) is not { } primary ||
            !ManualGameSessionService.IsSafeEmulatorGameFile(primary.Id, game.GameFilePath))
            return Refuse("Choose a supported imported emulator game, and confirm its original local game file still exists.");

        string alternateId = choice.EmulatorId?.Trim() ?? "";
        if (alternateId.Length is < 1 or > 80 || EmulatorRegistry.Find(alternateId) is not { } definition ||
            string.Equals(primary.Id, definition.Id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(primary.Platform, definition.Platform, StringComparison.OrdinalIgnoreCase))
            return Refuse("Choose a different registered emulator for the same platform.");
        if (definition.RequiresCore)
            return Refuse("This alternate needs a separate executable core and is not supported by this selection.");
        if (!ManualGameSessionService.IsSafeEmulatorGameFile(definition.Id, game.GameFilePath))
            return Refuse("The current game file is not supported by the selected alternate emulator.");

        string executable = choice.ExecutablePath?.Trim() ?? "";
        if (executable.Length is < 1 or > 1024 || executable.Any(char.IsControl) ||
            !definition.ExecutableNames.Contains(Path.GetFileName(executable), StringComparer.OrdinalIgnoreCase) ||
            !ManualGameSessionService.IsSafeLocalExecutable(executable))
            return Refuse("Select an existing, regular local executable named by the alternate emulator definition.");

        executable = Path.GetFullPath(executable);
        if (string.Equals(executable, game.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            return Refuse("The alternate must use a different local executable from the default.");

        EmulatorLaunchPlan plan = EmulatorCommandBuilder.Build(definition, game.GameFilePath,
            fullscreen: false, extraArguments: null, corePath: null);
        if (plan.Error is not null || !ManualGameLibrary.ValidArguments(plan.Arguments))
            return Refuse("The saved game file cannot be represented safely by the alternate emulator's recipe.");

        return (new EmulatorAlternateChoice(definition.Id, executable), game with
        {
            ExecutablePath = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            EmulatorId = definition.Id,
            Arguments = plan.Arguments
        }, null);
    }

    private static (EmulatorAlternateChoice?, ManualGameDto?, string?) Refuse(string reason) =>
        (null, null, reason);
}
