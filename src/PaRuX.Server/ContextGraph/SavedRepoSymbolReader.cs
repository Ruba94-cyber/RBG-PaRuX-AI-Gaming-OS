using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

/// <summary>Searches only the saved graph. Opening a missing or old store must not create or migrate it.</summary>
internal static class SavedRepoSymbolReader
{
    private const string ExactSource = "source >= $lower AND source < $upper AND substr(source, 1, length($lower)) = $lower";
    private const string Relative = "substr(source, length($lower) + 1)";

    internal static SavedRepoSymbolSearchResult Read(string databasePath, string key, string query, CancellationToken ct,
        string? exactRelativePath = null, bool filterFile = false, int? startLine = null, SavedRepoSymbolLineCursor? cursor = null)
    {
        string prefix = "repo-index:" + key + "::";
        string tag = SavedRepoSymbolSearchPolicy.ScopeTag(key);
        SavedRepoSymbolLineWindow? window = startLine is int first ? SavedRepoSymbolSearchPolicy.WindowForStart(first) : null;
        SavedRepoSymbolSearchResult Empty(string status) => new(tag, status, [], false, exactRelativePath)
            { FileQuery = filterFile ? query : null, LineWindow = window, LineCursor = cursor, SupportsLinePaging = window is not null };
        ct.ThrowIfCancellationRequested();
        bool exactFile = exactRelativePath is not null;
        if ((startLine is not null && (window is null || filterFile || !exactFile))
            || (cursor is not null && (window is null || !SavedRepoSymbolSearchPolicy.IsValidLineCursor(window, cursor))))
            return Empty("unavailable");
        if (filterFile ? !SavedRepoSymbolSearchPolicy.IsExactFileSearch(query, exactRelativePath)
            : exactFile ? !SavedRepoSymbolSearchPolicy.IsExactFileOutline(query, exactRelativePath)
            : SavedRepoSymbolSearchPolicy.NormalizeQuery(query) is not { } normalized || normalized != query)
            return Empty("unavailable");
        bool matchName = !exactFile || filterFile;
        try
        {
            FileAttributes attributes = File.GetAttributes(databasePath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return Empty("unavailable");

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private,
                Pooling = false, DefaultTimeout = 1
            }.ToString());
            connection.Open();
            ct.ThrowIfCancellationRequested();
            // Use one read transaction for both the index-presence check and the result.
            using var transaction = connection.BeginTransaction(deferred: true);
            connection.CreateFunction<string, bool>("parux_saved_path", path =>
            {
                ct.ThrowIfCancellationRequested();
                return SavedRepoSymbolSearchPolicy.IsSafeRelativePath(path);
            }, isDeterministic: true);
            connection.CreateFunction<string, bool>("parux_saved_name", name =>
            {
                ct.ThrowIfCancellationRequested();
                return (!matchName || name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
                    && SavedRepoSymbolSearchPolicy.IsSafeName(name);
            }, isDeterministic: true);
            // Match query semantics for Unicode names; SQLite NOCASE is only the existing
            // deterministic alphabetical tie-breaker, not exact name identity.
            if (matchName)
                connection.CreateFunction<string, bool>("parux_saved_exact_name", name =>
                {
                    ct.ThrowIfCancellationRequested();
                    return string.Equals(name, query, StringComparison.OrdinalIgnoreCase);
                }, isDeterministic: true);
            // Exact-file views use decoded locations before applying their cap.
            // Different records can describe the same navigation destination.
            if (exactFile)
                connection.CreateFunction<string?, string, int?>("parux_saved_line", (metadata, path) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return metadata is null ? null : ExactLine(metadata, path);
                }, isDeterministic: true);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            string scope;
            string relative;
            if (exactFile)
            {
                command.Parameters.AddWithValue("$exact", prefix + exactRelativePath);
                scope = "source COLLATE BINARY = $exact";
                relative = "$requested";
            }
            else
            {
                command.Parameters.AddWithValue("$lower", prefix);
                command.Parameters.AddWithValue("$upper", prefix[..^1] + ";");
                // Validate the suffix: a different repository key can itself contain "::" on Unix.
                scope = ExactSource + " AND parux_saved_path(" + Relative + ")";
                relative = Relative;
            }
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM context_entities WHERE +entity_type IN ('file','symbol') AND "
                + scope + ");";
            if (command.ExecuteScalar() is not long exists || exists != 1) return Empty("not_indexed");
            ct.ThrowIfCancellationRequested();

            if (exactFile) command.Parameters.AddWithValue("$requested", exactRelativePath!);
            command.Parameters.AddWithValue("$limit", SavedRepoSymbolSearchPolicy.MaximumResults + 1);
            const string boundedMetadata = "CASE WHEN length(metadata_json) <= 65536 THEN metadata_json ELSE NULL END";
            // CASE guarantees lazy evaluation regardless of SQLite's choice of predicate order.
            // A nonmatch does not need path decoding, splitting, and Unicode validation.
            // Keep the prefix range separately available to the source index and use the
            // original path-aware scope for the independent index-presence check above.
            string where = " WHERE +entity_type = 'symbol' AND " + (exactFile
                ? scope + " AND parux_saved_name(name)"
                : ExactSource + " AND CASE WHEN parux_saved_name(name) THEN parux_saved_path(" + Relative
                    + ") ELSE 0 END");
            if (window is { } boundedWindow)
            {
                command.Parameters.AddWithValue("$firstLine", boundedWindow.StartLine);
                command.Parameters.AddWithValue("$endLine", boundedWindow.EndLineExclusive);
                // Resolve and validate saved locations once, before filtering or
                // applying the result cap. Unknown or foreign locations cannot match.
                string cursorFilter = string.Empty;
                string direction = " ASC";
                if (cursor is not null)
                {
                    command.Parameters.AddWithValue("$cursorLine", cursor.Line);
                    command.Parameters.AddWithValue("$cursorName", cursor.Name);
                    // Re-observe the exact displayed declaration under the same
                    // read transaction; a retired anchor cannot page another snapshot.
                    command.CommandText = "SELECT EXISTS(SELECT 1 FROM context_entities" + where
                        + " AND name COLLATE BINARY = $cursorName AND parux_saved_line(" + boundedMetadata
                        + ", " + relative + ") = $cursorLine);";
                    if (command.ExecuteScalar() is not long anchor || anchor != 1) return Empty("unavailable");
                    string op = cursor.Before ? " < " : " > ";
                    direction = cursor.Before ? " DESC" : " ASC";
                    cursorFilter = " AND (saved_location" + op + "$cursorLine OR (saved_location = $cursorLine AND ("
                        + "saved_name COLLATE NOCASE" + op + "$cursorName OR (saved_name COLLATE NOCASE = $cursorName "
                        + "AND saved_name COLLATE BINARY" + op + "$cursorName))))";
                }
                command.CommandText = "WITH locations AS MATERIALIZED (SELECT name COLLATE BINARY AS saved_name, "
                    + relative + " AS saved_path, parux_saved_line(" + boundedMetadata + ", " + relative
                    + ") AS saved_location FROM context_entities" + where + ") "
                    + "SELECT DISTINCT saved_name, saved_path, saved_location FROM locations "
                    + "WHERE saved_location >= $firstLine AND saved_location < $endLine" + cursorFilter
                    + " ORDER BY saved_location" + direction + ", saved_name COLLATE NOCASE" + direction
                    + ", saved_name COLLATE BINARY" + direction + " LIMIT $limit;";
            }
            else if (exactFile)
            {
                // Deduplicate display destinations, not stored entities. Distinct
                // lines and case-sensitive spellings remain independent. The
                // repository-wide query keeps its existing indexed scan and rank.
                command.CommandText = "SELECT DISTINCT name COLLATE BINARY AS saved_name, " + relative
                    + ", parux_saved_line(" + boundedMetadata + ", " + relative + ") AS saved_location"
                    + " FROM context_entities" + where + " ORDER BY "
                    + (matchName ? "parux_saved_exact_name(saved_name) DESC, " : "")
                    + "saved_location ASC NULLS LAST, saved_name COLLATE NOCASE, saved_name COLLATE BINARY LIMIT $limit;";
            }
            else
            {
                command.CommandText = "SELECT name, " + relative + ", " + boundedMetadata + " FROM context_entities"
                    + where + " ORDER BY parux_saved_exact_name(name) DESC,"
                    + "name COLLATE NOCASE, source COLLATE BINARY, id COLLATE BINARY LIMIT $limit;";
            }
            using var reader = command.ExecuteReader();
            var results = new List<SavedRepoSymbol>(SavedRepoSymbolSearchPolicy.MaximumResults);
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count == SavedRepoSymbolSearchPolicy.MaximumResults)
                    return Page(truncated: true);
                string path = reader.GetString(1);
                int? line = reader.IsDBNull(2) ? null
                    : exactFile ? reader.GetInt32(2) : ExactLine(reader.GetString(2), path);
                results.Add(new(reader.GetString(0), path, line));
            }
            return Page(truncated: false);

            SavedRepoSymbolSearchResult Page(bool truncated)
            {
                if (cursor?.Before == true) results.Reverse();
                return new(tag, "indexed", results, truncated, exactRelativePath)
                    { FileQuery = filterFile ? query : null, LineWindow = window, LineCursor = cursor, SupportsLinePaging = window is not null };
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return Empty("not_indexed");
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            return Empty("unavailable");
        }
    }

    private static int? ExactLine(string metadata, string relativePath)
    {
        try
        {
            using var document = JsonDocument.Parse(metadata);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            int paths = 0, lines = 0;
            int? observed = null;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                string name = property.Name;
                if (name == "relativePath")
                {
                    if (++paths != 1 || property.Value.ValueKind != JsonValueKind.String ||
                        property.Value.GetString() != relativePath) return null;
                }
                else if (name == "line")
                {
                    if (++lines != 1 || property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out int line) ||
                        line is <= 0 or > SavedRepoSymbolSearchPolicy.MaximumIndexedLine) return null;
                    observed = line;
                }
                else if (string.Equals(name, "relativePath", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "line", StringComparison.OrdinalIgnoreCase))
                {
                    // Only the canonical schema can prove a location. A competing casing is
                    // not independent metadata, even if it happens to contain the same value.
                    return null;
                }
            }
            return paths == 1 ? observed : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // Escaped invalid Unicode may be rejected only when the property or value is read.
            return null;
        }
    }
}
