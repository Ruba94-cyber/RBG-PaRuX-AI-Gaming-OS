using System.Diagnostics;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;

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

    internal sealed record ImportProbe(SymbolProbe Source, FileMembershipProbe Before, FileMembershipProbe After)
    {
        internal string Line(bool edited)
        {
            var target = edited ? After : Before;
            string stem = Path.GetFileNameWithoutExtension(target.RelativePath);
            return Path.GetExtension(Source.RelativePath) switch
            {
                ".py" => $"from .{stem} import {target.Name}",
                ".ts" or ".js" => $"import {{ {target.Name} }} from './{stem}';",
                _ => throw new InvalidDataException("This benchmark language has no relative-import probe.")
            };
        }
    }

    // Repoint within existing timed edit slots; targets are already in the corpus
    // and stay untouched. Keep the 50k inventory and measured churn size stable.
    internal static IReadOnlyDictionary<int, ImportProbe> ImportProbes(
        IReadOnlyList<SymbolProbe> symbols, int inventoryCount, int edits, int sameDirectoryStride,
        Func<int, string> relativePath)
    {
        var probes = new Dictionary<int, ImportProbe>();
        if (sameDirectoryStride <= 0) throw new InvalidDataException("Invalid benchmark directory stride.");
        foreach (var source in symbols)
        {
            string extension = Path.GetExtension(source.RelativePath);
            if (extension is not (".py" or ".ts" or ".js")) continue;
            int first = checked(source.Index + sameDirectoryStride * 5);
            int second = checked(first + sameDirectoryStride);
            if (first >= inventoryCount || second >= inventoryCount || Includes(first, edits) || Includes(second, edits))
                throw new InvalidDataException("The import probe targets must be stable existing benchmark files.");
            var before = MembershipProbe(first, relativePath(first));
            var after = MembershipProbe(second, relativePath(second));
            string? directory = Path.GetDirectoryName(source.RelativePath);
            if (Path.GetDirectoryName(before.RelativePath) != directory || Path.GetDirectoryName(after.RelativePath) != directory
                || Path.GetExtension(before.RelativePath) != extension || Path.GetExtension(after.RelativePath) != extension
                || before.RelativePath == after.RelativePath || before.RelativePath == source.RelativePath
                || after.RelativePath == source.RelativePath)
                throw new InvalidDataException("The import probe requires distinct exact local files of the same language.");
            probes.Add(source.Index, new(source, before, after));
        }
        return probes;
    }

    internal static bool MatchesImportProbe(ImportProbe probe, ContextGraphStore graph, string root, string database,
        bool edited)
    {
        string scope = RepoIndexService.RepoScope(root);
        var source = graph.ListEntitiesBySource("file", scope + probe.Source.RelativePath);
        var before = graph.ListEntitiesBySource("file", scope + probe.Before.RelativePath);
        var after = graph.ListEntitiesBySource("file", scope + probe.After.RelativePath);
        if (source is not [var importer] || before is not [var original] || after is not [var replacement]
            || importer.Name != probe.Source.RelativePath || original.Name != probe.Before.RelativePath
            || replacement.Name != probe.After.RelativePath || original.Id == replacement.Id)
            return false;

        // Both candidate files must remain present. A missing old target cannot
        // masquerade as an incremental rebind, and no stale/extra edge may survive.
        var edges = graph.GetNeighborhood(importer.Id)?.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON" && item.Source == scope).ToArray();
        if (edges is not [var edge] || edge.FromEntityId != importer.Id
            || edge.ToEntityId != (edited ? replacement.Id : original.Id)) return false;

        string? key = SavedRepoSymbolSearchPolicy.RepositoryKey(root);
        if (key is null) return false;
        string scopeTag = SavedRepoSymbolSearchPolicy.ScopeTag(key);
        return new[] { probe.Before, probe.After }.All(target =>
            MatchesFileMembership(target, scopeTag, indexed: true, SavedRepoSymbolReader.Read(database, key,
                target.Name, CancellationToken.None, target.RelativePath, filterFile: true)));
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

    internal sealed record StableIdentity(string Source, string FileId, string SymbolId,
        long Length, long WriteTicks, string Digest);

    // Independent read-only spot witness in one exact synthetic registration.
    // The full warm/fresh parity pass still proves natural rows for every file;
    // these warm-store identities cannot be compared to separately allocated IDs.
    internal static StableIdentity CaptureStableIdentity(string state, ContextGraphStore graph,
        string root, FileMembershipProbe probe, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string key = SavedRepoSymbolSearchPolicy.RepositoryKey(root)
            ?? throw new InvalidDataException("The benchmark workspace has no repository key.");
        string source = RepoIndexService.RepoScope(root) + probe.RelativePath;
        var saved = SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"), key, probe.Name,
            token, probe.RelativePath, filterFile: true);
        if (!MatchesFileMembership(probe, SavedRepoSymbolSearchPolicy.ScopeTag(key), true, saved))
            throw new InvalidDataException("The exact stable declaration is unavailable.");
        var files = graph.ListEntitiesBySource("file", source);
        var declarations = graph.ListEntitiesBySource("symbol", source)
            .Where(item => item.Name == probe.Name).ToArray();
        if (files is not [var file] || declarations is not [var declaration] ||
            file.Name != probe.RelativePath || file.Source != source || declaration.Source != source ||
            string.IsNullOrWhiteSpace(file.Id) || string.IsNullOrWhiteSpace(declaration.Id) || file.Id == declaration.Id)
            throw new InvalidDataException("The exact stable graph identities are unavailable.");

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(state, "semantic-index-v2.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.length_bytes, f.last_write_ticks, f.sha256
            FROM semantic_files AS f JOIN semantic_repositories AS r ON f.alias = r.alias
            WHERE r.repository_root = $root AND f.alias COLLATE BINARY = 'bench'
                AND f.relative_path COLLATE BINARY = $file;
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$file", probe.RelativePath);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetValue(0) is not long length || length <= 0 ||
            reader.GetValue(1) is not long ticks || ticks <= 0 || ticks > DateTime.MaxValue.Ticks ||
            reader.GetValue(2) is not string digest || digest.Length != 64 ||
            !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || reader.Read())
            throw new InvalidDataException("The exact stable file manifest is unavailable.");
        token.ThrowIfCancellationRequested();
        return new(source, file.Id, declaration.Id, length, ticks, digest);
    }

    internal static TimeSpan MeasureSingleEdit(SymbolProbe probe, string scope, string root,
        Func<string, SavedRepoSymbolSearchResult> exactFileSearch, Action rewrite,
        Func<SemanticRepositorySyncResult> sync, int totalFiles, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!MatchesSymbolProbe(probe, scope, false, exactFileSearch))
            throw new InvalidDataException("The single-file benchmark did not start at the expected declaration.");
        token.ThrowIfCancellationRequested();
        RewritePreservingLength(Path.Combine(root, probe.RelativePath), rewrite);
        token.ThrowIfCancellationRequested();
        long started = Stopwatch.GetTimestamp();
        var result = sync();
        var elapsed = Stopwatch.GetElapsedTime(started);
        token.ThrowIfCancellationRequested();
        if (result.Alias != "bench" || result.RepositoryRoot != root || result.FullRebuild ||
            result.ChangedFiles != 1 || result.AddedFiles != 0 ||
            result.RemovedFiles != 0 || result.IndexedFiles != totalFiles || result.UnchangedFiles != totalFiles - 1 ||
            !MatchesSymbolProbe(probe, scope, true, exactFileSearch))
            throw new InvalidDataException("The one-file incremental edit did not converge exactly.");
        return elapsed;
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
