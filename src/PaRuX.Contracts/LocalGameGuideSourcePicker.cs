using System;
using System.Collections.Generic;
using System.Linq;

namespace PaRuX.Contracts;

/// <summary>A visible indexed document folder in the existing local-game Chat handoff.</summary>
public sealed record LocalGameGuideSourceOption(string Id, string FolderPath);

public sealed record LocalGameGuideSourcePage(
    IReadOnlyList<LocalGameGuideSourceOption> Visible, int TotalMatches);

/// <summary>
/// Search a potentially large set of enabled RAG folders without silently discarding
/// everything after the first 64. Selection lives independently of the visible page.
/// Server-side membership, indexed content and Gaming admission remain authoritative.
/// </summary>
public static class LocalGameGuideSourcePicker
{
    public const int MaximumSelected = 64;
    public const int MaximumVisible = 64;

    /// <summary>
    /// Keep a stable consent snapshot of the displayed folder identities. Identical repeats
    /// collapse; an ID associated with two different paths cannot name either selectable folder.
    /// </summary>
    public static IReadOnlyList<LocalGameGuideSourceOption> Capture(
        IEnumerable<LocalGameGuideSourceOption>? available)
    {
        var ordered = new List<LocalGameGuideSourceOption>();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in available ?? Enumerable.Empty<LocalGameGuideSourceOption>())
        {
            if (option is null || !SelectableId(option.Id) || string.IsNullOrWhiteSpace(option.FolderPath))
                continue;
            if (paths.TryAdd(option.Id, option.FolderPath))
                ordered.Add(option);
            else if (!string.Equals(paths[option.Id], option.FolderPath, StringComparison.Ordinal))
                ambiguous.Add(option.Id);
        }
        return ordered.Where(option => !ambiguous.Contains(option.Id)).ToArray();
    }

    /// <summary>Show a window into the captured list without narrowing the owner's selection.</summary>
    public static LocalGameGuideSourcePage Filter(
        IEnumerable<LocalGameGuideSourceOption>? available, string? search)
    {
        string query = (search ?? string.Empty).Trim();
        var visible = new List<LocalGameGuideSourceOption>(MaximumVisible);
        int total = 0;
        foreach (LocalGameGuideSourceOption option in available
                     ?? Enumerable.Empty<LocalGameGuideSourceOption>())
        {
            if (option is null || !SelectableId(option.Id) ||
                string.IsNullOrWhiteSpace(option.FolderPath))
                continue;
            if (query.Length > 0 &&
                !option.FolderPath.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !option.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            total++;
            if (visible.Count < MaximumVisible)
                visible.Add(option);
        }
        return new(visible, total);
    }

    /// <summary>
    /// Update a selection even if the item is currently filtered out.
    /// Invalid IDs and selection beyond the request limit are refused, not truncated.
    /// </summary>
    public static bool TrySetSelected(ISet<string> selected, string? id, bool checkedState)
    {
        ArgumentNullException.ThrowIfNull(selected);
        if (!SelectableId(id)) return false;
        if (!checkedState)
        {
            selected.Remove(id!);
            return true;
        }
        return selected.Contains(id!) || selected.Count < MaximumSelected && selected.Add(id!);
    }

    /// <summary>Never prefill Chat with more, fewer or different folders than the exact explicit selection.</summary>
    public static bool MatchesApprovedScope(IReadOnlyCollection<string>? approved, ChatDocumentScope? returned)
    {
        if (approved is not { Count: > 0 and <= MaximumSelected } ||
            returned is not { Enabled: true, SourceIds: { } sourceIds } ||
            sourceIds.Count != approved.Count)
            return false;

        var remaining = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in approved)
            if (!SelectableId(id) || !remaining.Add(id))
                return false;

        foreach (string id in sourceIds)
            if (!SelectableId(id) || !remaining.Remove(id))
                return false;
        return remaining.Count == 0;
    }

    private static bool SelectableId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 200 &&
        string.Equals(id, id.Trim(), StringComparison.Ordinal) && !id.Any(char.IsControl);
}
