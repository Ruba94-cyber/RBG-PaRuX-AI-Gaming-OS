using System;
using System.Collections.Generic;

namespace PaRuX.Services;

/// <summary>Result of windowing a long list: what to render now and what stays collapsed.</summary>
public sealed record DiscoveredWindowResult<T>(
    IReadOnlyList<T> Visible, int HiddenCount, int TotalCount, int Limit, bool CanShowMore, bool CanShowFewer, int NextRevealCount)
{
    public string ShowMoreLabel => "Show more (" + HiddenCount + ")";
    public string ShowFewerLabel => "Show fewer";
    public string ShowMoreText(bool italian) => italian ? "Mostra altri (" + HiddenCount + ")" : ShowMoreLabel;
    public string ShowFewerText(bool italian) => italian ? "Mostra meno" : ShowFewerLabel;
}

/// <summary>
/// Pure windowing for the (potentially ~700 entry) discovered-model lists. Pinned items (installed models) are always
/// visible and do not count against the limit; the remaining items keep their given order (best proposed first) and only
/// the first <c>limit</c> of them are returned, so off-screen cards are never built.
/// </summary>
public static class DiscoveredListWindow
{
    public const int DefaultLimit = 6;
    public const int ExpandStep = 12;

    public static DiscoveredWindowResult<T> Compute<T>(IReadOnlyList<T> items, Func<T, bool> isPinned, int limit)
    {
        int cap = Math.Max(0, limit);
        int shown = 0;
        int unpinnedTotal = 0;
        var visible = new List<T>();
        foreach (T item in items)
        {
            if (isPinned(item)) { visible.Add(item); continue; }
            unpinnedTotal++;
            if (shown < cap) { visible.Add(item); shown++; }
        }
        int hidden = unpinnedTotal - shown;
        return new DiscoveredWindowResult<T>(visible, hidden, items.Count, cap, hidden > 0,
            cap > DefaultLimit && unpinnedTotal > DefaultLimit, Math.Min(ExpandStep, hidden));
    }

    public static int Expand(int limit) => Math.Max(DefaultLimit, limit) + ExpandStep;
    public static int Collapse(int limit) => DefaultLimit;
}

/// <summary>Local reveal limits, reset for a changed search. An old card list cannot change a new one.</summary>
internal sealed class DiscoveredBrowseReveal<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, int> _limits = new();
    private object _render = new();
    private string _query = string.Empty;

    internal object Begin(string? query)
    {
        string normalized = (query ?? string.Empty).Trim();
        if (!string.Equals(_query, normalized, StringComparison.OrdinalIgnoreCase)) _limits.Clear();
        _query = normalized;
        return _render = new object();
    }

    internal bool IsCurrent(object render) => ReferenceEquals(_render, render);

    internal DiscoveredWindowResult<T> Window<T>(TKey key, IReadOnlyList<T> items, Func<T, bool> isPinned) =>
        DiscoveredListWindow.Compute(items, isPinned, Limit(key));

    internal bool TryChange<T>(object render, TKey key, DiscoveredWindowResult<T> window, bool more)
    {
        if (!IsCurrent(render) || Limit(key) != window.Limit || !(more ? window.CanShowMore : window.CanShowFewer))
            return false;
        _limits[key] = more ? DiscoveredListWindow.Expand(window.Limit) : DiscoveredListWindow.DefaultLimit;
        return true;
    }

    private int Limit(TKey key) => _limits.TryGetValue(key, out int limit) ? limit : DiscoveredListWindow.DefaultLimit;
}
