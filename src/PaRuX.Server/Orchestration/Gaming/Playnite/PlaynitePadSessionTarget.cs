using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Playnite;

internal interface IPlaynitePadSessionTarget
{
    ManualGamePadSessionReceipt? Register(long version, string executablePath);
    void Finish(ManualGamePadSessionIdentity identity, bool confirmed);
}

/// <summary>Bind only to one already saved native game. The process name, Playnite metadata or a
/// title match cannot confer a different game's mapping. This never launches or changes a game.</summary>
internal sealed class PlaynitePadSessionTarget(ManualGameLibrary library, ManualGameSessionService manual)
    : IPlaynitePadSessionTarget
{
    public ManualGamePadSessionReceipt? Register(long version, string executablePath)
    {
        if (!ManualGameSessionService.IsSafeLocalExecutable(executablePath)) return null;
        try
        {
            ManualGameDto? game = Resolve(executablePath, library.List());
            return game is null ? null : manual.PadSessions.TryRegisterPlaynite(version, game.Id,
                ManualGameSessionService.SessionTitleKey(game));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    public void Finish(ManualGamePadSessionIdentity identity, bool confirmed) =>
        manual.PadSessions.Finish(identity, confirmed);

    internal static ManualGameDto? Resolve(string executablePath, IEnumerable<ManualGameDto> games)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Count all saved uses of the same executable before filtering. Another game,
        // tool or launcher using arguments to change its role makes identity ambiguous.
        var matches = games.Where(game => string.Equals(game.ExecutablePath, executablePath, comparison)).Take(2).ToArray();
        return matches is [var match] && match.Kind == ManualEntryKinds.Game &&
            string.IsNullOrEmpty(match.EmulatorId) && string.IsNullOrEmpty(match.GameFilePath) &&
            string.IsNullOrWhiteSpace(match.Arguments) ? match : null;
    }
}
