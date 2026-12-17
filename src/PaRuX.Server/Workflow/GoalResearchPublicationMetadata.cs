using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

/// <summary>Reads explicit publisher metadata, not visible page prose, article modifications, or fetch times.
/// Deliberately conservative: unsupported, ambiguous and incomplete heads have no declared publication.
/// No external resources are accessed and markup is never executed.</summary>
internal static partial class GoalResearchPublicationMetadata
{
    private const int MaximumHeadCharacters = 96 * 1024;
    private const int MaximumTagCharacters = 4096;

    [GeneratedRegex(@"^(?:\d{4}-\d{2}-\d{2})T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ZonedTimestamp();

    internal static GoalResearchDeclaredPublication? Read(string html, DateTimeOffset retrieved, CancellationToken ct)
    {
        if (html.Length == 0) return null;
        ReadOnlySpan<char> prefix = html.AsSpan(0, Math.Min(html.Length, MaximumHeadCharacters));
        int position = 0;
        bool insideHead = false;
        GoalResearchDeclaredPublication? day = null, instant = null;
        while (position < prefix.Length)
        {
            ct.ThrowIfCancellationRequested();
            var tail = prefix[position..];
            int i = tail.IndexOf('<');
            if (i < 0 || !tail[..i].Trim().IsEmpty && !tail[..i].Trim().SequenceEqual("\uFEFF")) return null;
            position += i;
            tail = prefix[position..];
            if (tail.StartsWith("<!--", StringComparison.Ordinal))
            {
                int end = tail[4..].IndexOf("-->", StringComparison.Ordinal);
                if (end < 0) return null;
                position += end + 7;
                continue;
            }

            var token = TakeTag(tail, out int consumed);
            if (consumed == 0) return null;
            position += consumed;
            if (token.Equals("/head", StringComparison.OrdinalIgnoreCase))
            {
                if (!insideHead) return null;
                if (day is not null && instant is not null
                    && !instant.Value.StartsWith(day.Value + "T", StringComparison.Ordinal)) return null;
                // An explicit day and timestamp can agree at day precision.
                // Keep the conservative day; do not make a boundary source newer.
                return day ?? instant;
            }
            if (token.StartsWith("!doctype ", StringComparison.OrdinalIgnoreCase))
            {
                if (insideHead) return null;
                continue;
            }
            int length = 0;
            while (length < token.Length && (char.IsAsciiLetterOrDigit(token[length]) || token[length] == '-')) length++;
            var name = token[..length];
            var attributes = token[length..];
            if (name.IsEmpty || !attributes.IsEmpty && !char.IsWhiteSpace(attributes[0]) && attributes[0] != '/') return null;
            if (!insideHead)
            {
                if (name.Equals("html", StringComparison.OrdinalIgnoreCase)) continue;
                if (!name.Equals("head", StringComparison.OrdinalIgnoreCase)) return null;
                insideHead = true;
                continue;
            }
            if (name.Equals("meta", StringComparison.OrdinalIgnoreCase))
            {
                if (!ReadMeta(attributes, retrieved, out var publication)) return null;
                if (publication is null) continue;
                // Compare equal-precision declarations separately so a day-only
                // declaration cannot conceal two different exact timestamps.
                if (publication.Precision == "date")
                {
                    if (day is not null && day != publication) return null;
                    day = publication;
                }
                else
                {
                    if (instant is not null && instant != publication) return null;
                    instant = publication;
                }
            }
            else if (IsRaw(name))
            {
                if (!SkipRaw(prefix, name, ref position)) return null;
            }
            else if (!name.Equals("base", StringComparison.OrdinalIgnoreCase) && !name.Equals("link", StringComparison.OrdinalIgnoreCase))
            {
                // In particular, never gather from body, template, noscript or a second head.
                return null;
            }
        }
        return null; // Missed explicit close: do not infer whether the declaration was valid.
    }

    private static bool IsRaw(ReadOnlySpan<char> name) => name.Equals("script", StringComparison.OrdinalIgnoreCase)
        || name.Equals("style", StringComparison.OrdinalIgnoreCase) || name.Equals("title", StringComparison.OrdinalIgnoreCase);

    private static bool SkipRaw(ReadOnlySpan<char> prefix, ReadOnlySpan<char> name, ref int position)
    {
        string marker = "</" + name.ToString();
        while (position < prefix.Length)
        {
            int index = prefix[position..].IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            position += index;
            var close = TakeTag(prefix[position..], out int consumed);
            if (consumed > 0 && close.TrimEnd().Equals(marker.AsSpan(1), StringComparison.OrdinalIgnoreCase))
            {
                position += consumed;
                return true;
            }
            position += marker.Length;
        }
        return false;
    }

    private static ReadOnlySpan<char> TakeTag(ReadOnlySpan<char> tail, out int consumed)
    {
        char quote = '\0';
        for (int i = 1; i < tail.Length && i < MaximumTagCharacters; i++)
        {
            char c = tail[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
            }
            else if (c is '\'' or '"') quote = c;
            else if (c == '<') break;
            else if (c == '>')
            {
                consumed = i + 1;
                return tail[1..i].TrimEnd();
            }
        }
        consumed = 0;
        return default;
    }

    private static bool ReadMeta(ReadOnlySpan<char> attributes, DateTimeOffset retrieved,
        out GoalResearchDeclaredPublication? publication)
    {
        publication = null;
        string? property = null, itemprop = null, content = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while ((attributes = attributes.TrimStart()).Length > 0)
        {
            if (attributes.SequenceEqual("/")) break;
            int k = 0;
            while (k < attributes.Length && !char.IsWhiteSpace(attributes[k]) &&
                attributes[k] is not ('=' or '\'' or '"' or '<' or '>' or '/')) k++;
            if (k == 0) return false;
            string key = attributes[..k].ToString();
            if (!seen.Add(key)) return false;
            attributes = attributes[k..].TrimStart();
            if (attributes.IsEmpty || attributes[0] != '=') continue;
            attributes = attributes[1..].TrimStart();
            if (attributes.IsEmpty) return false;

            ReadOnlySpan<char> value;
            if (attributes[0] is '\'' or '"')
            {
                int end = attributes[1..].IndexOf(attributes[0]);
                if (end < 0) return false;
                value = attributes.Slice(1, end);
                attributes = attributes[(end + 2)..];
                if (!attributes.IsEmpty && !char.IsWhiteSpace(attributes[0]) && !attributes.SequenceEqual("/")) return false;
            }
            else
            {
                int end = 0;
                while (end < attributes.Length && !char.IsWhiteSpace(attributes[end])) end++;
                value = attributes[..end];
                attributes = attributes[end..];
            }

            if (key.Equals("property", StringComparison.OrdinalIgnoreCase)) property = Decode(value);
            else if (key.Equals("itemprop", StringComparison.OrdinalIgnoreCase)) itemprop = Decode(value);
            else if (key.Equals("content", StringComparison.OrdinalIgnoreCase)) content = Decode(value);
        }

        if (!string.Equals(property, "article:published_time", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(itemprop, "datePublished", StringComparison.OrdinalIgnoreCase)) return true;
        publication = Parse(content, retrieved);
        return publication is not null;
    }

    private static string? Decode(ReadOnlySpan<char> value) =>
        value.Length <= 80 ? WebUtility.HtmlDecode(value.ToString()) : null;

    /// <summary>The legacy date-ordering value: a UTC midnight sort key, not a bound for unzoned dates.</summary>
    internal static DateTimeOffset? LowerBoundUtc(GoalResearchPage page)
    {
        if (page.DeclaredPublication is not { } publication || page.RetrievedUtc < DateTimeOffset.UnixEpoch
            || Parse(publication.Value, page.RetrievedUtc) != publication)
            return null;
        if (publication.Precision == "date")
            return DateOnly.TryParseExact(publication.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day)
                ? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)) : null;
        return publication.Precision == "instant" && DateTimeOffset.TryParse(
            publication.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)
            ? instant : null;
    }

    // A date without a time zone cannot be interpreted as a midnight UTC
    // publication. Use the full offset range accepted by the zoned parser:
    // its local day can begin 14 hours earlier or end 14 hours later in UTC.
    private static readonly TimeSpan DateOnlyOffsetRange = TimeSpan.FromHours(14);
    private static readonly TimeSpan LatestDateOnlyEnd = TimeSpan.FromDays(1) + DateOnlyOffsetRange;

    internal static bool IsCertainlyAtOrAfter(GoalResearchPage page, DateTimeOffset cutoff) =>
        LowerBoundUtc(page) is { } known && (page.DeclaredPublication!.Precision == "date"
            ? known - cutoff >= DateOnlyOffsetRange
            : known >= cutoff);

    internal static bool IsCertainlyBefore(GoalResearchPage page, DateTimeOffset cutoff) =>
        LowerBoundUtc(page) is { } known && (page.DeclaredPublication!.Precision == "date"
            ? cutoff - known >= LatestDateOnlyEnd // The end of the date is exclusive.
            : known < cutoff);

    internal static GoalResearchDeclaredPublication? Parse(string? raw, DateTimeOffset retrieved)
    {
        if (raw is not { Length: > 0 and <= 40 }) return null;
        if (raw.Length == 10 && DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day) && day.Year >= 1900 && day <= DateOnly.FromDateTime(retrieved.UtcDateTime))
            return new(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "date");
        if (!raw.EndsWith("-00:00", StringComparison.Ordinal) && ZonedTimestamp().IsMatch(raw) && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var stamp) && stamp.Year >= 1900 && stamp <= retrieved)
            return new(stamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), "instant");
        return null;
    }
}
