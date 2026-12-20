using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.Tests;

/// <summary>Compare two independently indexed stores of the exact final synthetic repository.</summary>
internal static class SemanticIndexBenchmarkParity
{
    internal sealed record Counts(int ManifestFiles, int Entities, int Relations, int TopologyInputs);

    // Per-store IDs and timestamps are intentionally not portable between two
    // independent builds. Compare sorted natural rows including metadata and
    // multiplicity instead of trusting counts, sorting by random IDs, or reducing a set.
    private const string Files = """
        SELECT alias, relative_path, length_bytes, last_write_ticks, sha256 FROM semantic_files
        ORDER BY 1 COLLATE BINARY, 2 COLLATE BINARY, 3, 4, 5 COLLATE BINARY;
        """;
    private const string Entities = """
        SELECT source, entity_type, name, metadata_json FROM context_entities
        ORDER BY 1, 2, 3, 4;
        """;
    private const string Relations = """
        SELECT r.source, r.relation_type, f.source, f.entity_type, f.name, f.metadata_json,
            t.source, t.entity_type, t.name, t.metadata_json, r.metadata_json
        FROM context_relations AS r
        LEFT JOIN context_entities AS f ON f.id = r.from_entity_id
        LEFT JOIN context_entities AS t ON t.id = r.to_entity_id
        ORDER BY 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11;
        """;
    private const string TopologyInputs = """
        SELECT p.source, p.imports_json, p.calls_json, f.source, f.entity_type, f.name
        FROM repo_topology_inputs AS p
        LEFT JOIN context_entities AS f ON f.id = p.entity_id
        ORDER BY 1, 2, 3, 4, 5, 6;
        """;

    internal static Counts Verify(string incrementalState, string freshState, int expectedFiles)
    {
        if (expectedFiles < 1 || string.Equals(Path.GetFullPath(incrementalState), Path.GetFullPath(freshState),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Independent final-corpus indexes are required.");
        int files = CompareDatabases(incrementalState, freshState, "semantic-index-v2.db", (before, after) =>
            Compare(before, after, Files, "fingerprint manifest"));
        if (files != expectedFiles)
            throw new InvalidDataException("The final corpus manifest is incomplete.");
        var graph = CompareDatabases(incrementalState, freshState, "context-graph.db", (before, after) =>
        {
            int entities = Compare(before, after, Entities, "file and declaration projection");
            int relations = Compare(before, after, Relations, "containment and dependency graph");
            int topology = Compare(before, after, TopologyInputs, "topology input projection");
            return new Counts(files, entities, relations, topology);
        });
        if (graph.Entities <= files || graph.Relations < 1 || graph.TopologyInputs != files)
            throw new InvalidDataException("The final corpus graph projection is incomplete.");
        return graph;
    }

    private static T CompareDatabases<T>(string before, string after, string file,
        Func<SqliteTransaction, SqliteTransaction, T> compare)
    {
        using SqliteConnection a = Open(Path.Combine(before, file));
        using SqliteConnection b = Open(Path.Combine(after, file));
        using SqliteTransaction first = a.BeginTransaction(deferred: true);
        using SqliteTransaction second = b.BeginTransaction(deferred: true);
        return compare(first, second);
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // The benchmark verifier streams sorted rows; allow SQLite to spill
            // sort temporaries to disk rather than requiring a full managed graph.
            command.CommandText = "PRAGMA temp_store=FILE;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static int Compare(SqliteTransaction first, SqliteTransaction second, string sql, string plane)
    {
        using var a = first.Connection!.CreateCommand();
        using var b = second.Connection!.CreateCommand();
        a.Transaction = first;
        b.Transaction = second;
        a.CommandText = b.CommandText = sql;
        using var left = a.ExecuteReader();
        using var right = b.ExecuteReader();
        int count = 0;
        while (true)
        {
            bool hasLeft = left.Read(), hasRight = right.Read();
            if (hasLeft != hasRight)
                throw new InvalidDataException($"Cold and incremental {plane} differ in row count.");
            if (!hasLeft) return count;
            for (int i = 0; i < left.FieldCount; i++)
                if (!Equals(left.GetValue(i), right.GetValue(i)))
                    throw new InvalidDataException($"Cold and incremental {plane} differ in row content.");
            count = checked(count + 1);
        }
    }

    internal static bool MatchesSearch(SemanticIndexSearchResponse incremental, SemanticIndexSearchResponse fresh) =>
        incremental.EmbeddingCapable == fresh.EmbeddingCapable
        && incremental.RepositoriesSearched.SequenceEqual(fresh.RepositoriesSearched, StringComparer.Ordinal)
        && incremental.RelevantFiles.SequenceEqual(fresh.RelevantFiles, StringComparer.Ordinal)
        && incremental.RelevantSymbols.SequenceEqual(fresh.RelevantSymbols, StringComparer.Ordinal)
        && incremental.SymbolLocations.SequenceEqual(fresh.SymbolLocations);
}
