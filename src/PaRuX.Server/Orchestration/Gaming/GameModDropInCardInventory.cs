using System.Diagnostics.CodeAnalysis;
using System.Security;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

public sealed partial class GameModDropInService
{
    internal static bool ValidCardGameId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 100 && !id.Any(char.IsControl);

    internal GameModDropInCardInventoryDto? ObserveGameCard(
        string gameId, ManualGameLibrary library, CancellationToken ct)
    {
        // All path observations come from the saved library or the existing owned receipt reader.
        // A game ID is opaque: it is not a title, executable, or directory selector.
        ct.ThrowIfCancellationRequested();
        if (_gaming()) return CardInventory("gaming");

        ManualGameDto[] games = library.List().ToArray();
        ManualGameDto[] matches = games.Where(g => string.Equals(g.Id, gameId, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length != 1 || CardExecutable(matches[0], games) is not { } executable)
            return CardInventory("unknown");

        var items = new List<GameModDropInCardReceiptDto>();
        bool incomplete = false;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_gaming()) return CardInventory("gaming");
            if (!IsCardLocalPath(_receiptRoot)) return CardInventory("unknown");
            string receiptParent = Path.GetDirectoryName(_receiptRoot)!;
            if (!ManualGameLibrary.IsSafeDirectory(receiptParent)) return CardInventory("unknown");

            // Observe the trusted directory using attributes so an access error or a broken
            // link is not confused with an empty, never-created receipt directory.
            if (ObserveEntry(_receiptRoot) != EntryObservation.Missing)
            {
                if (!ManualGameLibrary.IsSafeDirectory(_receiptRoot)) return CardInventory("unknown");
                long remaining = OverlayScanBudget, archiveRemaining = OverlayScanBudget;
                foreach (Receipt receipt in ReadReceipts(_ => incomplete = true, () => incomplete = true, ct))
                {
                    if (_gaming()) return CardInventory("gaming");
                    if (!TryCardCanonicalPath(receipt.GameExecutablePath, out string? recordedExe))
                    {
                        // A legacy/unreadable binding cannot be assigned to this or any other card.
                        incomplete = true;
                        continue;
                    }
                    if (!string.Equals(recordedExe, executable, PaRuXPathSafety.PathComparison)) continue;
                    if (!IsCardLocalPath(receipt.ModFolder) ||
                        !TryCardCanonicalPath(receipt.InstalledFile, out string? installed) ||
                        !string.Equals(installed, Path.Combine(receipt.ModFolder, "parux-mod-" + receipt.Id + ".zip"),
                            PaRuXPathSafety.PathComparison))
                    {
                        incomplete = true;
                        items.Add(new(receipt.Id, receipt.CreatedUtc, "unverified", "unverified"));
                        continue;
                    }

                    string archival = ObserveArchiveState(receipt, ref archiveRemaining);
                    var observation = ToDto(receipt, archival, ref remaining);
                    incomplete |= observation.State is "unverified" or "unsafe" || archival == "unverified";
                    items.Add(new(receipt.Id, receipt.CreatedUtc, observation.State, archival));
                }
                if (!ManualGameLibrary.IsSafeDirectory(_receiptRoot)) return CardInventory("unknown");
            }
        }

        ct.ThrowIfCancellationRequested();
        if (_gaming()) return CardInventory("gaming");
        // Re-read the binding so a concurrent library edit or ambiguous alias does not
        // publish observations for the former game card. This is not a durable receipt.
        ManualGameDto[] currentGames = library.List().ToArray();
        ManualGameDto[] current = currentGames.Where(g => string.Equals(g.Id, gameId, StringComparison.Ordinal)).Take(2).ToArray();
        if (_gaming()) return CardInventory("gaming");
        if (current.Length != 1 ||
            !string.Equals(CardExecutable(current[0], currentGames), executable, PaRuXPathSafety.PathComparison))
            return CardInventory("unknown");

        ct.ThrowIfCancellationRequested();
        return _gaming() ? CardInventory("gaming") :
            new GameModDropInCardInventoryDto(incomplete ? "unknown" : items.Count == 0 ? "verified-empty" : "available",
                items.OrderByDescending(item => item.CreatedUtc).ThenBy(item => item.ReceiptId, StringComparer.Ordinal).ToArray());
    }

    private static GameModDropInCardInventoryDto CardInventory(string state) => new(state, []);

    private static string? CardExecutable(ManualGameDto game, IReadOnlyList<ManualGameDto> games)
    {
        if (game.Kind != ManualEntryKinds.Game || !string.IsNullOrWhiteSpace(game.EmulatorId) ||
            !string.IsNullOrWhiteSpace(game.GameFilePath) ||
            !TryCardCanonicalPath(game.ExecutablePath, out string? executable) ||
            !IsCardLocalPath(executable))
            return null;

        // Multiple saved entries (even different names/options) can launch one executable.
        // Existing receipts do not contain a more specific durable binding.
        if (games.Count(other => TryCardCanonicalPath(other.ExecutablePath, out string? alias, requireCanonical: false)
            && string.Equals(alias, executable, PaRuXPathSafety.PathComparison)) != 1)
            return null;

        try { return GameModProcessGuard.ValidateExecutable(executable); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or NotSupportedException or SecurityException)
        { return null; }
    }

    private static bool TryCardCanonicalPath(string? path, [NotNullWhen(true)] out string? canonical,
        bool requireCanonical = true)
    {
        canonical = null;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1200 || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        try
        {
            canonical = Path.GetFullPath(path);
            return !requireCanonical || string.Equals(path, canonical, PaRuXPathSafety.PathComparison);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or SecurityException)
        { return false; }
    }

    private static bool IsCardLocalPath(string? path)
    {
        if (!TryCardCanonicalPath(path, out string? canonical)) return false;
        try
        {
            return new DriveInfo(Path.GetPathRoot(canonical)!).DriveType
                is not (DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or SecurityException)
        { return false; }
    }
}
