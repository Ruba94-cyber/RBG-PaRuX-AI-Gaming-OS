using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Contracts;

public sealed record SavedRepoSymbolSearchRequest(string RepositoryPath, string Query,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ExactRelativePath = null);
public sealed record SavedRepoSymbolLineWindowRequest(string RepositoryPath, string ExactRelativePath, int StartLine,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    SavedRepoSymbolLineCursor? Cursor = null);
public sealed record SavedRepoSymbolLineCursor(int Line, string Name, bool Before);
public sealed record SavedRepoSymbolLineWindow(int StartLine, int EndLineExclusive);
public sealed record SavedRepoSymbol(string Name, string RelativePath, int? IndexedLine);
public sealed record SavedRepoSymbolSearchResult(string ScopeTag, string Status,
    IReadOnlyList<SavedRepoSymbol> Symbols, bool Truncated,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? FileScope = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FileQuery { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SavedRepoSymbolLineWindow? LineWindow { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SavedRepoSymbolLineCursor? LineCursor { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsLinePaging { get; init; }
}

public static class SavedRepoSymbolSearchPolicy
{
    public const int MaximumQueryLength = 120;
    public const int MaximumResults = 25;
    public const int MaximumPathLength = 1_024;
    public const int MaximumNameLength = 256;
    public const int MaximumIndexedLine = 16 * 1024 * 1024;
    public const int LineWindowSize = 100;

    public static bool TryParseIndexedStartLine(string? text, out int line)
    {
        line = 0;
        return text is { Length: > 0 and <= 8 } && text.All(ch => ch is >= '0' and <= '9')
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out line)
            && line is > 0 and <= MaximumIndexedLine;
    }

    public static SavedRepoSymbolLineWindow? WindowForStart(int startLine) =>
        startLine is > 0 and <= MaximumIndexedLine
            ? new(startLine, Math.Min(startLine + LineWindowSize, MaximumIndexedLine + 1)) : null;


    public static SavedRepoSymbolLineWindow? AdjacentIndexedLineWindow(SavedRepoSymbolSearchResult? displayed,
        SavedRepoSymbolSearchResult captured, string scopeKey, string exactPath, bool forward)
    {
        if (!ReferenceEquals(displayed, captured) || captured.Status != "indexed"
            || captured.LineWindow is not { } current
            || !ConfirmsLineWindow(captured, scopeKey, exactPath, current.StartLine, captured.LineCursor))
            return null;
        int target = forward ? current.EndLineExclusive : Math.Max(1, current.StartLine - LineWindowSize);
        if (forward && captured.Truncated && !captured.SupportsLinePaging)
        {
            // Start at the last shown line, so undisplayed declarations on that
            // line are not skipped. When the very first line saturates the cap,
            // advance one line to avoid a loop; exact-file name search is available.
            int lastShown = captured.Symbols[^1].IndexedLine!.Value;
            target = Math.Max(current.StartLine + 1, lastShown);
        }
        return target == current.StartLine ? null : WindowForStart(target);
    }

    public static bool IsValidLineCursor(SavedRepoSymbolLineWindow window, SavedRepoSymbolLineCursor cursor) =>
        cursor.Line >= window.StartLine && cursor.Line < window.EndLineExclusive && IsSafeName(cursor.Name);

    public static SavedRepoSymbolLineCursor? AdjacentIndexedLinePage(SavedRepoSymbolSearchResult? displayed,
        SavedRepoSymbolSearchResult captured, string scopeKey, string exactPath, bool forward)
    {
        if (!ReferenceEquals(displayed, captured) || !captured.SupportsLinePaging || captured.Status != "indexed"
            || captured.Symbols.Count == 0 || captured.LineWindow is not { } current
            || !ConfirmsLineWindow(captured, scopeKey, exactPath, current.StartLine, captured.LineCursor))
            return null;
        bool more = captured.LineCursor is { } cursor
            ? cursor.Before == forward || captured.Truncated : forward && captured.Truncated;
        var edge = forward ? captured.Symbols[^1] : captured.Symbols[0];
        return more && edge.IndexedLine is int line ? new(line, edge.Name, Before: !forward) : null;
    }

    public static string? NormalizeQuery(string? input)
    {
        if (input is not { Length: > 0 and <= MaximumQueryLength } || !IsSafeText(input)) return null;
        string normalized = input.Trim();
        return normalized.Length == 0 ? null : normalized;
    }

    public static string? RepositoryKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2_048 || !IsSafeText(path)
            || !Path.IsPathFullyQualified(path) || (OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal)))
            return null;
        try
        {
            string key = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (key.Length == 0) return null;
            return OperatingSystem.IsWindows() ? key.ToLowerInvariant() : key;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    public static string ScopeTag(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("repo-index:" + key + "::"))).ToLowerInvariant();

    public static bool IsSafeName(string? name) =>
        name is { Length: > 0 and <= MaximumNameLength } && !string.IsNullOrWhiteSpace(name) && IsSafeText(name);

    public static bool IsSafeRelativePath(string? path)
    {
        if (path is not { Length: > 0 and <= MaximumPathLength }) return false;
        ReadOnlySpan<char> remaining = path.AsSpan();
        if (remaining.IndexOfAny('\\', ':') >= 0) return false;
        while (true)
        {
            int slash = remaining.IndexOf('/');
            ReadOnlySpan<char> component = slash < 0 ? remaining : remaining[..slash];
            if (component.IsWhiteSpace() || component is "." or "..") return false;
            if (slash < 0) break;
            remaining = remaining[(slash + 1)..];
        }
        return IsSafeText(path);
    }

    private static bool IsSafeText(string value)
    {
        ReadOnlySpan<char> remaining = value;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out Rune rune, out int consumed) != System.Buffers.OperationStatus.Done
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            remaining = remaining[consumed..];
        }
        return true;
    }

    /// <summary>Formats one row from the exact still-visible saved result, not a live file position.</summary>
    public static string? IndexedLocationForCopy(SavedRepoSymbolSearchResult? active, SavedRepoSymbolSearchResult captured,
        SavedRepoSymbol row)
    {
        if (!ReferenceEquals(active, captured) || captured.Status != "indexed"
            || captured.Symbols is not { Count: <= MaximumResults }
            || !captured.Symbols.Any(symbol => ReferenceEquals(symbol, row))
            || !IsSafeRelativePath(row.RelativePath)
            || (captured.FileScope is not null && captured.FileScope != row.RelativePath)
            || row.IndexedLine is not (> 0 and <= MaximumIndexedLine)) return null;

        return row.RelativePath + ":" + row.IndexedLine.Value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Resolve an outline only from the exact displayed repository match. A line is not required.</summary>
    public static string? OutlinePathForMatch(SavedRepoSymbolSearchResult? active, SavedRepoSymbolSearchResult captured,
        SavedRepoSymbol row, string key, string query)
    {
        if (!ReferenceEquals(active, captured) || captured.Status != "indexed" || captured.FileScope is not null
            || !ConfirmsResult(captured, key, query)
            || !captured.Symbols.Any(symbol => ReferenceEquals(symbol, row)))
            return null;
        return row.RelativePath;
    }

    /// <summary>Start at the exact saved match line, never a live source position.</summary>
    public static SavedRepoSymbolLineWindow? LineWindowForMatch(SavedRepoSymbolSearchResult? active,
        SavedRepoSymbolSearchResult captured, SavedRepoSymbol row, string key, string query) =>
        OutlinePathForMatch(active, captured, row, key, query) is not null && row.IndexedLine is int line
            ? WindowForStart(line) : null;

    /// <summary>A direct jump must still contain its exact saved anchor, not just the same file and range.</summary>
    public static bool ConfirmsLineWindowAnchor(SavedRepoSymbolSearchResult? result, string key,
        SavedRepoSymbol anchor) => anchor.IndexedLine is int line
        && ConfirmsLineWindow(result, key, anchor.RelativePath, line)
        && result is { Status: "indexed" } && result.Symbols.Contains(anchor);

    /// <summary>Reissue a previously reviewed match list with a new display identity, without contacting Core.</summary>
    public static SavedRepoSymbolSearchResult? RestoreMatchList(SavedRepoSymbolSearchResult? captured,
        string key, string query, string? selectedFile) =>
        captured is { Status: "indexed" } && IsSafeRelativePath(selectedFile) && ConfirmsResult(captured, key, query)
        && captured.Symbols.Any(symbol => symbol.RelativePath == selectedFile) ? captured with { } : null;

    /// <summary>Reissue the verified outline for the current exact file, with a different display identity.</summary>
    public static SavedRepoSymbolSearchResult? RestoreFileOutline(SavedRepoSymbolSearchResult? captured,
        string key, string? exactRelativePath) =>
        captured is { Status: "indexed" } && IsSafeRelativePath(exactRelativePath)
        && ConfirmsResult(captured, key, "", exactRelativePath) ? captured with { } : null;

    /// <summary>Order only the returned declarations of the exact active outline; unknown lines come last.</summary>
    public static IReadOnlyList<SavedRepoSymbol>? OutlineInIndexedLineOrder(SavedRepoSymbolSearchResult? active,
        SavedRepoSymbolSearchResult captured, string key, string? relativePath)
    {
        if (!ReferenceEquals(active, captured) || captured.Status != "indexed"
            || !IsSafeRelativePath(relativePath) || !ConfirmsResult(captured, key, "", relativePath))
            return null;

        // OrderBy is stable: declarations at the same line, including unknown
        // lines, retain their order from the returned outline.
        return captured.Symbols.OrderBy(symbol => symbol.IndexedLine ?? int.MaxValue).ToArray();
    }

    /// <summary>An outline uses exactly an empty query, so older Core rejects it without a repository search.</summary>
    public static bool IsExactFileOutline(string? query, string? relativePath) =>
        query == "" && IsSafeRelativePath(relativePath);

    public static bool IsExactFileSearch(string? query, string? relativePath) =>
        IsSafeRelativePath(relativePath) && NormalizeQuery(query) is { } normalized && normalized == query;

    public static bool ConfirmsLineWindow(SavedRepoSymbolSearchResult? result, string key, string relativePath,
        int startLine, SavedRepoSymbolLineCursor? cursor = null)
    {
        if (WindowForStart(startLine) is not { } expected || result is null || result.LineWindow != expected
            || result.LineCursor != cursor || (cursor is not null && (!result.SupportsLinePaging || !IsValidLineCursor(expected, cursor)))
            || !ConfirmsResult(result with { LineWindow = null, LineCursor = null, SupportsLinePaging = false }, key, "", relativePath))
            return false;
        int previous = startLine;
        string? previousName = null;
        var seen = new HashSet<(string Name, int Line)>();
        foreach (SavedRepoSymbol row in result.Symbols)
        {
            if (row.IndexedLine is not int line || line < previous || line >= expected.EndLineExclusive
                || !seen.Add((row.Name, line))) return false;
            if (result.SupportsLinePaging
                && ((previousName is not null && line == previous && CompareIndexedNames(row.Name, previousName) <= 0)
                    || (cursor is not null && (cursor.Before
                        ? CompareIndexedCoordinate(line, row.Name, cursor) >= 0
                        : CompareIndexedCoordinate(line, row.Name, cursor) <= 0)))) return false;
            previous = line;
            previousName = row.Name;
        }
        return true;
    }

    private static int CompareIndexedCoordinate(int line, string name, SavedRepoSymbolLineCursor cursor) =>
        line == cursor.Line ? CompareIndexedNames(name, cursor.Name) : line.CompareTo(cursor.Line);

    private static int CompareIndexedNames(string left, string right)
    {
        // Match the database's NOCASE (ASCII fold) then BINARY (UTF-8) order.
        byte[] leftBytes = Encoding.UTF8.GetBytes(left), rightBytes = Encoding.UTF8.GetBytes(right);
        for (int i = 0; i < Math.Min(leftBytes.Length, rightBytes.Length); ++i)
        {
            int difference = FoldAscii(leftBytes[i]) - FoldAscii(rightBytes[i]);
            if (difference != 0) return difference;
        }
        return leftBytes.Length != rightBytes.Length ? leftBytes.Length.CompareTo(rightBytes.Length)
            : leftBytes.AsSpan().SequenceCompareTo(rightBytes);
        static byte FoldAscii(byte c) => c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c | 0x20) : c;
    }

    public static bool ConfirmsResult(SavedRepoSymbolSearchResult? result, string key, string query, string? exactRelativePath = null, bool filterFile = false) =>
        result != null && result.LineWindow is null && result.LineCursor is null && !result.SupportsLinePaging && result.ScopeTag == ScopeTag(key) && result.FileScope == exactRelativePath &&
        result.FileQuery == (filterFile ? query : null) &&
        (filterFile ? IsExactFileSearch(query, exactRelativePath) : exactRelativePath is null
            ? NormalizeQuery(query) is { } normalized && normalized == query : IsExactFileOutline(query, exactRelativePath)) &&
        result.Symbols is { Count: <= MaximumResults } &&
        (result.Status switch
        {
            "not_indexed" or "unavailable" => result.Symbols.Count == 0 && !result.Truncated,
            "indexed" => (!result.Truncated || result.Symbols.Count == MaximumResults) &&
                // Core emits distinct display locations for an exact file. Reject duplicates
                // before enabling copy, sorting or restoring this response.
                (exactRelativePath is null || result.Symbols.Distinct().Count() == result.Symbols.Count) &&
                result.Symbols.All(row => row != null && IsSafeName(row.Name) && IsSafeRelativePath(row.RelativePath)
                    && (exactRelativePath is null || row.RelativePath == exactRelativePath)
                    && (query.Length == 0 || row.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    && row.IndexedLine is null or (> 0 and <= MaximumIndexedLine)),
            _ => false
        });
}
