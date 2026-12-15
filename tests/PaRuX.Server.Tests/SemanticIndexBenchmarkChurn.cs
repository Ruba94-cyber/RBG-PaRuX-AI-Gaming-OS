using PaRuX.Contracts;

namespace PaRuX.Server.Tests;

/// <summary>Deterministic metadata for the exact same-length churn in the opt-in benchmark.
/// Epochs are past UTC whole minutes so coarse supported filesystems can represent both.</summary>
internal static class SemanticIndexBenchmarkChurn
{
    private const int Stride = 7;

    internal static readonly DateTime InitialWriteUtc = new(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime EditedWriteUtc = InitialWriteUtc.AddMinutes(2);

    internal static int CorpusIndex(int editOrdinal) => checked(editOrdinal * Stride);

    internal static bool Includes(int corpusIndex, int editCount) =>
        corpusIndex > 0 && corpusIndex % Stride == 0 && corpusIndex / Stride <= editCount;

    internal sealed record SymbolProbe(int Index, string RelativePath, string Before, string After, int Line);

    // One changed declaration per language, selected from the existing 500
    // timestamp-controlled edits. Names are unique and the replacement has the
    // same UTF-8 byte length, so the benchmark still measures the same churn.
    internal static IReadOnlyList<SymbolProbe> SymbolProbes(int edits, int languageCount,
        Func<int, string> relativePath)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var probes = new List<SymbolProbe>();
        for (int ordinal = 1; ordinal <= edits && probes.Count < languageCount; ordinal++)
        {
            int index = CorpusIndex(ordinal);
            string file = relativePath(index).Replace('\\', '/');
            string extension = Path.GetExtension(file);
            if (!seen.Add(extension)) continue;
            FileMembershipProbe declaration = MembershipProbe(index, file);
            probes.Add(new(index, file, declaration.Name, "Alt" + declaration.Name[3..], declaration.Line));
        }
        if (probes.Count != languageCount)
            throw new InvalidDataException("The prepared churn does not cover every benchmark language.");
        return probes;
    }

    internal static bool MatchesSymbolProbe(SymbolProbe probe, string scopeTag, bool edited,
        Func<string, SavedRepoSymbolSearchResult> exactFileSearch)
    {
        string present = edited ? probe.After : probe.Before;
        string absent = edited ? probe.Before : probe.After;
        bool Exact(SavedRepoSymbolSearchResult result, string query) =>
            result.Status == "indexed" && result.ScopeTag == scopeTag && !result.Truncated
            && result.FileScope == probe.RelativePath && result.FileQuery == query;
        var found = exactFileSearch(present);
        var retired = exactFileSearch(absent);
        return Exact(found, present) && Exact(retired, absent)
            && HasOneExactDeclaration(found, present, probe.RelativePath, probe.Line)
            && retired.Symbols.Count == 0; // Old qualified aliases must retire too.
    }

    internal sealed record FileMembershipProbe(int Index, string RelativePath, string Name, int Line);

    internal static FileMembershipProbe MembershipProbe(int index, string file)
    {
        string normalized = file.Replace('\\', '/');
        int line = Path.GetExtension(normalized) switch
        {
            ".cs" or ".java" => 2,
            ".go" => 3,
            ".py" or ".ts" or ".js" => 1,
            _ => throw new InvalidDataException("A benchmark churn language has no exact declaration probe.")
        };
        return new(index, normalized,
            "Mod" + index.ToString("D6", System.Globalization.CultureInfo.InvariantCulture), line);
    }

    internal static bool MatchesFileMembership(FileMembershipProbe probe, string scopeTag, bool indexed,
        SavedRepoSymbolSearchResult result)
    {
        if (result.ScopeTag != scopeTag || result.Truncated || result.FileScope != probe.RelativePath
            || result.FileQuery != probe.Name) return false;
        return indexed
            ? result.Status == "indexed" && HasOneExactDeclaration(result, probe.Name, probe.RelativePath, probe.Line)
            : result.Status == "not_indexed" && result.Symbols.Count == 0;
    }

    private static bool HasOneExactDeclaration(SavedRepoSymbolSearchResult result, string name, string path, int line)
    {
        // A typed saved-symbol lookup also returns substring matches (e.g. the
        // Go receiver alias Mod000007.Version). Those aren't duplicate type
        // declarations and cannot replace the one exact name and position.
        if (result.Symbols.Any(row => row.RelativePath != path)) return false;
        var exact = result.Symbols.Where(row => string.Equals(row.Name, name, StringComparison.Ordinal)).ToArray();
        return exact is [var declaration] && declaration == new SavedRepoSymbol(name, path, line);
    }

    internal static void RecordInitialEpoch(string path) => ApplyEpoch(path, InitialWriteUtc);

    internal static void RewritePreservingLength(string path, Action rewrite)
    {
        var before = new FileInfo(path);
        if (!before.Exists || before.Length <= 0 || before.LastWriteTimeUtc != InitialWriteUtc)
            throw new InvalidDataException("A benchmark edit did not start from the prepared source epoch.");
        long originalLength = before.Length;
        rewrite();
        FileInfo edited = ApplyEpoch(path, EditedWriteUtc);
        if (edited.Length != originalLength)
            throw new InvalidDataException("A benchmark edit changed the source length.");
    }

    private static FileInfo ApplyEpoch(string path, DateTime timestamp)
    {
        File.SetLastWriteTimeUtc(path, timestamp);
        var observed = new FileInfo(path);
        if (!observed.Exists || observed.LastWriteTimeUtc != timestamp)
            throw new InvalidDataException("The benchmark workspace cannot represent its required source epochs.");
        return observed;
    }
}
