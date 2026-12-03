using System.Globalization;
using System.Text;

namespace PaRuX.Contracts;

/// <summary>
/// Pure identity, duplicate and filter rules for the unified Steam / Epic / GOG list. Identity is a UI
/// grouping hint only: every source keeps its own official launch action and nothing is merged or
/// launched on the basis of a name match.
/// </summary>
public static class GameLibraryQuery
{
    public const string AllStores = "";
    public const string AllStates = "";

    /// <summary>Lower-case letters and digits only, so "The Witcher® 3: Wild Hunt" equals "the witcher 3 wild hunt".</summary>
    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var sb = new StringBuilder(name.Length);
        name = name.Replace("™", string.Empty).Replace("℠", string.Empty);
        // Compatibility decomposition turns the trademark sign into the letters "TM": drop marks first.
        foreach (char c in name.Normalize(NormalizationForm.FormKD))
            if (c is not ('™' or '℠' or '®' or '©') && char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static string NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            // Imported Windows locations are metadata, not Unix paths relative to this process.
            // Keep their comparison keys separate from native Unix paths.
            if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
                return path.Length > 2 && IsSeparator(path[2])
                    ? NormalizeForeignWindowsDirectory(path[..2], path[3..], 1)
                    : string.Empty; // Drive-relative paths need the original Windows working directory.
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return NormalizeForeignWindowsDirectory("UNC", path[2..], 2);
            if (path[0] == '\\') return string.Empty; // Root of an unknown Windows drive.
        }
        try
        {
            string native = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return OperatingSystem.IsWindows() ? native.ToUpperInvariant() : native;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return string.Empty; }
    }

    private static bool IsSeparator(char value) => value is '/' or '\\';

    private static string NormalizeForeignWindowsDirectory(string root, string tail, int minimumSegments)
    {
        string[] segments = tail.Replace('\\', '/').TrimEnd('/').Split('/');
        if (segments.Length < minimumSegments
            || segments.Any(segment => segment.Length == 0 || segment[^1] is '.' or ' '
                || segment.Any(c => char.IsControl(c) || c is ':' or '"' or '<' or '>' or '|' or '?' or '*')))
            return string.Empty; // Includes UNC device namespaces and ambiguous dot/parent segments.
        return ("windows:" + root + "/" + string.Join('/', segments)).ToUpperInvariant();
    }

    /// <summary>True when both entries describe the same title from two different stores.</summary>
    public static bool IsSameTitleInAnotherStore(DiscoveredGameDto a, DiscoveredGameDto b)
    {
        if (string.Equals(a.ProviderId, b.ProviderId, StringComparison.OrdinalIgnoreCase)) return false;
        string dirA = NormalizeDirectory(a.InstallDirectory), dirB = NormalizeDirectory(b.InstallDirectory);
        if (dirA.Length > 0 && dirA == dirB) return true;
        string nameA = NormalizeName(a.Name);
        return nameA.Length >= 3 && nameA == NormalizeName(b.Name);
    }

    /// <summary>Other stores that also list the same title (distinct, upper-case, sorted).</summary>
    public static IReadOnlyList<string> OtherStores(DiscoveredGameDto game, IEnumerable<DiscoveredGameDto> all) =>
        all.Where(other => IsSameTitleInAnotherStore(game, other))
           .Select(other => other.ProviderId.ToUpperInvariant())
           .Distinct(StringComparer.Ordinal)
           .OrderBy(id => id, StringComparer.Ordinal)
           .ToArray();

    public static IReadOnlyList<DiscoveredGameDto> Filter(
        IEnumerable<DiscoveredGameDto> games, string? text, string? store, string? state)
    {
        string needle = (text ?? string.Empty).Trim();
        return games
            .Where(g => needle.Length == 0 || g.Name.Contains(needle, StringComparison.CurrentCultureIgnoreCase))
            .Where(g => string.IsNullOrEmpty(store) || string.Equals(g.ProviderId, store, StringComparison.OrdinalIgnoreCase))
            .Where(g => string.IsNullOrEmpty(state) || string.Equals(g.InstallState, state, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
