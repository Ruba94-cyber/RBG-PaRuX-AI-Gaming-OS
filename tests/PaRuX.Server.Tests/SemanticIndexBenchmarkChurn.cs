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
            int line = extension switch
            {
                ".cs" or ".java" => 2,
                ".go" => 3,
                ".py" or ".ts" or ".js" => 1,
                _ => throw new InvalidDataException("A benchmark churn language has no exact declaration probe.")
            };
            string number = index.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            probes.Add(new(index, file, "Mod" + number, "Alt" + number, line));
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
            && found.Symbols.Count == 1
            && found.Symbols[0] == new SavedRepoSymbol(present, probe.RelativePath, probe.Line)
            && retired.Symbols.Count == 0;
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
