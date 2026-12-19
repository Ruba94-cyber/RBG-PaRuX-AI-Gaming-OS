using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Playnite;

internal readonly record struct PlaynitePadRegistration(ManualGamePadSessionReceipt? Receipt, bool TransientLibraryRead);

internal interface IPlaynitePadSessionTarget
{
    PlaynitePadRegistration Register(long version, string executablePath);
    void Finish(ManualGamePadSessionIdentity identity, bool confirmed);
}

/// <summary>Bind only to one already saved native game. The process name, Playnite metadata or a
/// title match cannot confer a different game's mapping. This never launches or changes a game.</summary>
internal sealed class PlaynitePadSessionTarget(ManualGameLibrary library, ManualGameSessionService manual)
    : IPlaynitePadSessionTarget
{
    public PlaynitePadRegistration Register(long version, string executablePath)
    {
        if (!ManualGameSessionService.IsSafeLocalExecutable(executablePath) || !library.IsOrdinaryControllerLibrary())
            return default;
        IReadOnlyList<ManualGameDto> games;
        try { games = library.List(); }
        catch (IOException ex) when (IsTransientLibraryRead(ex))
        {
            return new(null, library.IsOrdinaryControllerLibrary());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return default;
        }
        if (!library.IsOrdinaryControllerLibrary()) return default;
        ManualGameDto? game = Resolve(executablePath, games);
        return new(game is null ? null : manual.PadSessions.TryRegisterPlaynite(version, game.Id,
            ManualGameSessionService.SessionTitleKey(game)), false);
    }

    // Only positive Win32 sharing/lock failures from reading the saved library
    // are retryable. A missing file, malformed catalog or failed ledger write is not.
    internal static bool IsTransientLibraryRead(IOException error) =>
        error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    public void Finish(ManualGamePadSessionIdentity identity, bool confirmed) =>
        manual.PadSessions.Finish(identity, confirmed);

    internal static ManualGameDto? Resolve(string executablePath, IEnumerable<ManualGameDto> games)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Count all saved uses of the same executable before filtering. Another game,
        // tool or launcher using arguments to change its role makes identity ambiguous.
        string? fullPath = ComparableFullPath(executablePath);
        var matches = games.Where(game => string.Equals(game.ExecutablePath, executablePath, comparison)
            || (fullPath is not null && string.Equals(ComparableFullPath(game.ExecutablePath), fullPath, comparison)))
            .Take(2).ToArray();
        return matches is [var match] && string.Equals(match.ExecutablePath, executablePath, comparison)
            && match.Kind == ManualEntryKinds.Game &&
            string.IsNullOrEmpty(match.EmulatorId) && string.IsNullOrEmpty(match.GameFilePath) &&
            string.IsNullOrWhiteSpace(match.Arguments) ? match : null;
    }

    // A legacy or externally edited spelling may veto a match, but only
    // the exact saved spelling can grant a controller profile.
    private static string? ComparableFullPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }
}
