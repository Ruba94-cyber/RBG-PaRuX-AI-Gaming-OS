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

        var observations = new List<(Receipt Record, GameModDropInCardReceiptDto Row)>();
        bool scanIncomplete = false, incomplete = false;
        GameModDropInCardReceiptDto[] items;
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
                foreach (Receipt receipt in ReadReceipts(_ => scanIncomplete = true, () => scanIncomplete = true, ct))
                {
                    if (_gaming()) return CardInventory("gaming");
                    if (!TryCardCanonicalPath(receipt.GameExecutablePath, out string? recordedExe))
                    {
                        // A legacy/unreadable binding cannot be assigned to this or any other card.
                        scanIncomplete = true;
                        continue;
                    }
                    if (!string.Equals(recordedExe, executable, PaRuXPathSafety.PathComparison)) continue;
                    if (!IsCardLocalPath(receipt.ModFolder) ||
                        !TryCardCanonicalPath(receipt.InstalledFile, out string? installed) ||
                        !string.Equals(installed, Path.Combine(receipt.ModFolder, "parux-mod-" + receipt.Id + ".zip"),
                            PaRuXPathSafety.PathComparison))
                    {
                        incomplete = true;
                        observations.Add((receipt, new(receipt.Id, receipt.CreatedUtc, "unverified", "unverified")));
                        continue;
                    }

                    string archival = ObserveArchiveState(receipt, ref archiveRemaining);
                    var observation = ToDto(receipt, archival, ref remaining);
                    incomplete |= observation.State is "unverified" or "unsafe" || archival == "unverified";
                    observations.Add((receipt, new(receipt.Id, receipt.CreatedUtc, observation.State, archival)));
                }
                if (!ManualGameLibrary.IsSafeDirectory(_receiptRoot)) return CardInventory("unknown");
            }

            // Reuse only the validated observations for this game: no additional filesystem
            // paths, restore checks, hash reads, or receipt scans for dependency edges.
            var byId = observations.ToLookup(item => item.Record.Id, StringComparer.OrdinalIgnoreCase);
            items = new GameModDropInCardReceiptDto[observations.Count];
            for (int i = 0; i < observations.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (_gaming()) return CardInventory("gaming");
                var observed = observations[i];
                items[i] = observed.Row with
                {
                    DependencyState = CardDependencyState(observed.Record, observed.Row, byId, scanIncomplete)
                };
            }
            if (!TryFillTransitiveCardDependencyState(observations, items, byId, incomplete || scanIncomplete, ct))
                return CardInventory("gaming");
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
            new GameModDropInCardInventoryDto(incomplete || scanIncomplete ? "unknown" : items.Length == 0 ? "verified-empty" : "available",
                items.OrderByDescending(item => item.CreatedUtc).ThenBy(item => item.ReceiptId, StringComparer.Ordinal).ToArray());
    }

    private static string CardDependencyState(Receipt dependent, GameModDropInCardReceiptDto dependentRow,
        ILookup<string, (Receipt Record, GameModDropInCardReceiptDto Row)> sameGame, bool scanIncomplete)
    {
        if (dependent.RequiredMods is not { Length: > 0 }) return "none";
        if (scanIncomplete || dependentRow.State is "unsafe" or "unverified" ||
            sameGame[dependent.Id].Take(2).Count() != 1 ||
            !TryCardCanonicalPath(dependent.ModFolder, out _))
            return "unknown";

        bool notSatisfied = false;
        foreach (var edge in dependent.RequiredMods)
        {
            if (string.Equals(edge.ReceiptId, dependent.Id, StringComparison.OrdinalIgnoreCase)) return "unknown";
            var matches = sameGame[edge.ReceiptId].Take(2).ToArray();
            if (matches.Length > 1) return "unknown";
            if (matches.Length == 0)
            {
                notSatisfied = true;
                continue;
            }

            var (prerequisite, row) = matches[0];
            if (row.State is "unsafe" or "unverified" || row.ArchiveState is not ("none" or "staged") ||
                !TryCardCanonicalPath(prerequisite.ModFolder, out _))
                return "unknown";
            notSatisfied |= !SameDependencyPath(prerequisite.ModFolder, dependent.ModFolder) ||
                !string.Equals(prerequisite.InstalledSha256, edge.InstalledSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(prerequisite.InstalledSha256, prerequisite.BundleSha256, StringComparison.OrdinalIgnoreCase) ||
                row.State != "installed";
        }

        return notSatisfied ? "not-satisfied" : "verified";
    }

    private bool TryFillTransitiveCardDependencyState(
        IReadOnlyList<(Receipt Record, GameModDropInCardReceiptDto Row)> observations,
        GameModDropInCardReceiptDto[] items,
        ILookup<string, (Receipt Record, GameModDropInCardReceiptDto Row)> sameGame,
        bool incomplete, CancellationToken ct)
    {
        // Resolve leaves before dependents. The existing receipt scan admits
        // at most MaxReceipts x MaxRequiredMods edges; no recursive lookup,
        // additional reads, or repeated hashing occurs. A cycle or any
        // unsupported edge therefore leaves the affected nodes unresolved.
        var remaining = new int[items.Length];
        var ready = new Queue<int>();
        var parents = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < items.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (_gaming()) return false;
            items[i] = items[i] with { TransitiveDependencyState = "unknown" };
            if (incomplete || sameGame[observations[i].Record.Id].Take(2).Count() != 1) continue;

            if (items[i].DependencyState == "none")
            {
                ready.Enqueue(i);
                continue;
            }
            if (items[i].DependencyState != "verified" ||
                observations[i].Record.RequiredMods is not { Length: > 0 } prerequisites) continue;

            // The direct check established every exact edge, or this node
            // would not be eligible. Require the whole graph in addition.
            remaining[i] = prerequisites.Length;
            foreach (var edge in prerequisites)
            {
                if (!parents.TryGetValue(edge.ReceiptId, out var dependents))
                {
                    dependents = new List<int>();
                    parents.Add(edge.ReceiptId, dependents);
                }
                dependents.Add(i);
            }
        }
        while (ready.TryDequeue(out int i))
        {
            ct.ThrowIfCancellationRequested();
            if (_gaming()) return false;
            items[i] = items[i] with
            {
                TransitiveDependencyState = items[i].DependencyState == "none" ? "none" : "verified"
            };
            if (!parents.TryGetValue(observations[i].Record.Id, out var dependents)) continue;
            foreach (int parent in dependents)
                if (--remaining[parent] == 0) ready.Enqueue(parent);
        }
        return true;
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
