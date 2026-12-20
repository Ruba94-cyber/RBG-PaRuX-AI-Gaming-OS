namespace PaRuX.Server.Knowledge;

/// <summary>A literal indexed path relative to one already admitted registration, never a path the assistant may open.</summary>
internal sealed class DocumentRelativeFileSelector
{
    private readonly string[] _segments;

    private DocumentRelativeFileSelector(string[] segments) => _segments = segments;

    internal string Canonical => string.Join('/', _segments);
    internal string FileName => _segments[^1];

    internal static DocumentRelativeFileSelector? Parse(string value)
    {
        if (value.Length is < 3 or > 240) return null;
        string[] parts = value.Split(['/', '\\']);
        if (parts.Length is < 2 or > 24) return null;
        foreach (string part in parts)
        {
            if (part.Length is < 1 or > 120 || part is "." or ".." || part != part.Trim()
                || part.EndsWith('.') || !PaRuXPathSafety.IsSimpleFileName(part)
                || part.Any(c => char.IsControl(c) || c is ':' or '<' or '>' or '"' or '|' or '?' or '*'))
                return null;
        }
        return new(parts);
    }

    internal string? Project(string folder)
    {
        if (!Path.IsPathFullyQualified(folder)) return null;
        string full = Path.GetFullPath(Path.Combine(folder, Path.Combine(_segments)));
        if (!RagStore.IsDocumentProjectionInside(folder, full)) return null;
        string relative = Path.GetRelativePath(folder, full).Replace(Path.DirectorySeparatorChar, '/');
        return string.Equals(relative, Canonical, StringComparison.Ordinal) ? full : null;
    }
}
