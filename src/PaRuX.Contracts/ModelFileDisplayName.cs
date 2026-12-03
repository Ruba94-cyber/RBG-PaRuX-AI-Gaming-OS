namespace PaRuX.Contracts;

/// <summary>A bounded, platform-independent leaf for display and evidence labels only.
/// Do not use this to resolve, compare, grant access to, or open a model.</summary>
public static class ModelFileDisplayName
{
    /// <summary>Returns a safe leaf or null, never the input's directory path.
    /// The legacy evidence option preserves older attribution rows that used the UNC share
    /// itself as the leaf; user-facing labels should leave it disabled.</summary>
    public static string? GetLeaf(string? modelPath, bool allowBareUncShareName = false)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) return null;

        if (!allowBareUncShareName && modelPath.Length > 2
            && IsSeparator(modelPath[0]) && IsSeparator(modelPath[1]))
        {
            string normalized = modelPath.Replace('\\', '/');
            const string extendedUnc = "//?/UNC/";
            if (normalized.StartsWith(extendedUnc, StringComparison.OrdinalIgnoreCase))
            {
                if (!HasUncFilePath(normalized.AsSpan(extendedUnc.Length))) return null;
            }
            else if (normalized[2] is not ('/' or '?' or '.') && !HasUncFilePath(normalized.AsSpan(2)))
            {
                return null;
            }
        }

        int lastSeparator = modelPath.LastIndexOfAny(['/', '\\']);
        ReadOnlySpan<char> name = modelPath.AsSpan(lastSeparator + 1);
        // Path.GetFileName handles drive-relative paths only with native Windows syntax.
        if (lastSeparator < 0 && name.Length >= 2 && char.IsLetter(name[0]) && name[1] == ':')
            name = name[2..];
        if (name.IsEmpty || name.Length > 255 || name[^1] is '.' or ' ') return null;
        foreach (char c in name)
        {
            if (c is '/' or '\\' or ':' || char.IsControl(c)) return null;
        }

        return name.IsWhiteSpace() ? null : name.ToString();
    }

    private static bool IsSeparator(char value) => value is '/' or '\\';

    private static bool HasUncFilePath(ReadOnlySpan<char> serverAndSharePath)
    {
        int serverEnd = serverAndSharePath.IndexOf('/');
        return serverEnd > 0 && serverAndSharePath[(serverEnd + 1)..].IndexOf('/') > 0;
    }
}
