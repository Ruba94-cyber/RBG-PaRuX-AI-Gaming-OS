using System.Globalization;

namespace PaRuX.Contracts;

public sealed record ReviewedDocumentIssues(long Total, IReadOnlyList<ReviewedDocumentIssue> Sample);

public sealed record ReviewedDocumentIssue(string Label, string Kind)
{
    public const int MaximumRows = 24;

    public static bool IsKnownKind(string kind) => kind is "access" or "changed" or "failed"
        or "folder" or "io" or "metadata-only" or "partial" or "skipped" or "skipped(policy)" or "truncated";

    public static string? SafeLabel(string path, string kind)
    {
        if (kind == "skipped(policy)") return ".";
        if (path == ".") return path;
        if (path.Length is 0 or > 512 || path.Any(c => char.IsControl(c) || char.IsSurrogate(c)
            || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator || c is ':' or '<' or '>' or '"' or '|' or '?' or '*'))
            return null;
        string normalized = path.Replace('\\', '/');
        return normalized.Split('/').All(part => part.Length > 0 && part != "." && part != ".."
            && part[0] != ' ' && part[^1] != ' ' && part[^1] != '.') ? normalized : null;
    }
}
